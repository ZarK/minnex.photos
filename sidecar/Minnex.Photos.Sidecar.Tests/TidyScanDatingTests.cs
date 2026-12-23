using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;
using TidyTestLibrary = TidyQueryTests.TidyTestLibrary;

/// <summary>
/// Regression and unit tests for deceased-on-scan surface handling, probabilistic scan dating,
/// empirical age self-calibration, chronological face-embedding k-NN, seasonal/birthday keywords,
/// OCR imprints, social priors, 1D era sub-clustering, and hardened look-alikes/folders/ScanTime/sourceKind.
/// </summary>
internal static class TidyScanDatingTests
{
  private const string Now = "2026-09-29T12:00:00.000Z";

  public static void Run()
  {
    DeceasedRelativeAllowedOnUndatedScanAndPrintScreenButBlockedOnRealDatedPhoto();
    LifespanBracketsIncludeDiedUntaggedPeopleAndNamedPetsAndExcludeHidden();
    MultiplicativeQualityWeightedPosteriorAndHonestSupportingReadings();
    EmpiricalSelfCalibrationCorrectsBwBiasAndExcludesPrintsAndScans();
    ChronologicalFaceEmbeddingKnnWorksWithoutBirthDate();
    KeywordsOcrImprintsAndSocialPriorsRefineEstimates();
    OneDimensionalEraSubClusteringSeparatesMultiEraSessions();
    HardenedSimilarPhotosFolderPathsScanTimeAndManualSourceKind();
    VeiledPhotosAreExcludedFromCalibrationKnnAndCoAppearances();
    StampedKnnCacheIgnoresStaleOlderStampWrite();
    ContinuousV2AgeReadingsSharpenPosteriorsCalibratePerBandAndKeepV1Fallback();
    Tier2DirectGaussianInfantPrecisionCluesFaceNamingGuardrailsAndPhase2Queries();
    OverlayFacesExposeNamedAndUnnamedBoxesWithAgesAndExcludeHiddenOrIgnored();
    EligibleDatedPhotoWhereExcludesNonPhotoContentTypeNonCameraProvenanceAndPostMortem();
    Tier2DirectGaussianIgnoresLibraryDemographicHistogramsAndBabyPrintOutliers();
    Tier2VintageScansSkipDigitalKnnAndCoAppearancesWhileLegacyGatingWorks();
    Tier2SupportingReadingsNeverEmitContradictingClues();
    Console.WriteLine("Tidy scan dating tests passed.");
  }

  private static void DeceasedRelativeAllowedOnUndatedScanAndPrintScreenButBlockedOnRealDatedPhoto()
  {
    using var library = new TidyTestLibrary();
    // Four items all carrying a 2013 timestamp:
    // 1) undatedScan: hardware scanner photo (undated by user)
    // 2) printPhoto: camera photo whose image_readings.surface_kind = 'print'
    // 3) screenPhoto: camera photo whose image_readings.surface_kind = 'screen'
    // 4) realCamera: ordinary 2013 camera photo (non-scan, non-print, non-screen)
    library.Item("undated_scan", "2013-04-28T10:00:00", "datetime", "exif");
    library.Item("print_photo", "2013-04-28T10:05:00", "datetime", "exif");
    library.Item("screen_photo", "2013-04-28T10:10:00", "datetime", "exif");
    library.Item("real_camera", "2013-04-28T10:15:00", "datetime", "exif");

    ThumbnailTestSupport.Execute(library.Path, $$"""
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'scan', 'Canon Scan', 0, 'Canon MG8200', 'scan', jsonb('{}'), jsonb('{}'), '{{Now}}'
        FROM minnex_items WHERE id = 'minnex_item_undated_scan';

        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, surface_kind, surface_p, sensitive_scores, source_revision_id, stage_version, read_at)
        SELECT id, 'siglip', 'image-vocabulary-1', 'policy-1', 'photo', 0.9, 0.5, 'print', 0.85, '{}', shown_revision_id, 1, '{{Now}}'
        FROM minnex_items WHERE id = 'minnex_item_print_photo';

        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, surface_kind, surface_p, sensitive_scores, source_revision_id, stage_version, read_at)
        SELECT id, 'siglip', 'image-vocabulary-1', 'policy-1', 'photo', 0.9, 0.5, 'screen', 0.80, '{}', shown_revision_id, 1, '{{Now}}'
        FROM minnex_items WHERE id = 'minnex_item_screen_photo';
        """);

    using var connection = PipelineSqlite.OpenRead(library.Path);
    var facts = PeopleInputs.ReadItemFacts(connection, new[]
    {
      "minnex_item_undated_scan",
      "minnex_item_print_photo",
      "minnex_item_screen_photo",
      "minnex_item_real_camera",
    });

    var grandpa = new LearningPerson(true, LifeDate.Parse("1920"), LifeDate.Parse("1995"));

    var scanFact = facts["minnex_item_undated_scan"];
    Require(scanFact.Surface == CaptureSurface.Print && scanFact.CaptureTime is null,
        $"Undated scan must map to Print surface and null CaptureTime; got Surface={scanFact.Surface}, Time={scanFact.CaptureTime}.");
    Require(grandpa.CanAppearAt(scanFact.CaptureTime, scanFact.Surface),
        "Deceased relative must be allowed on an undated scanned print.");

    var printFact = facts["minnex_item_print_photo"];
    Require(printFact.Surface == CaptureSurface.Print && grandpa.CanAppearAt(printFact.CaptureTime, printFact.Surface),
        $"surface_kind='print' must map to CaptureSurface.Print and allow deceased relative; got {printFact.Surface}.");

    var screenFact = facts["minnex_item_screen_photo"];
    Require(screenFact.Surface == CaptureSurface.Screen && grandpa.CanAppearAt(screenFact.CaptureTime, screenFact.Surface),
        $"surface_kind='screen' must map to CaptureSurface.Screen and allow deceased relative; got {screenFact.Surface}.");

    // Negative case: real 2013 camera photo MUST still block grandpa who died in 1995!
    var realFact = facts["minnex_item_real_camera"];
    Require(realFact.Surface == CaptureSurface.None && !grandpa.CanAppearAt(realFact.CaptureTime, realFact.Surface),
        "Deceased relative must stay blocked on a real dated camera photo taken after death.");

    // Verify end-to-end NameCandidates + AutomaticFaceNaming inside FaceLearningSession using the resolved facts.
    var testPeople = new PeopleTestLibrary();
    var grandpaId = testPeople.AddPerson(born: "1920", died: "1995");
    var axis = testPeople.NewAxis();
    var refFaces = new List<int>();
    for (var i = 0; i < AutomaticFaceNaming.MinimumReferenceFaces; i++)
    {
      var refItem = testPeople.AddItem(new DateTime(1985, 6, 1).AddDays(i));
      refFaces.Add(testPeople.AddFace(refItem, testPeople.Toward(axis, Math.Sqrt(0.95))));
    }

    var scanLearningItem = testPeople.AddItem(scanFact.CaptureTime, second: scanFact.CaptureSecond, surface: scanFact.Surface);
    var scanFace = testPeople.AddFace(scanLearningItem, testPeople.Toward(axis, Math.Sqrt(0.92)));
    var printLearningItem = testPeople.AddItem(printFact.CaptureTime, second: printFact.CaptureSecond, surface: printFact.Surface);
    var printFace = testPeople.AddFace(printLearningItem, testPeople.Toward(axis, Math.Sqrt(0.92)));
    var screenLearningItem = testPeople.AddItem(screenFact.CaptureTime, second: screenFact.CaptureSecond, surface: screenFact.Surface);
    var screenFace = testPeople.AddFace(screenLearningItem, testPeople.Toward(axis, Math.Sqrt(0.92)));
    var realLearningItem = testPeople.AddItem(realFact.CaptureTime, second: realFact.CaptureSecond, surface: realFact.Surface);
    var realFace = testPeople.AddFace(realLearningItem, testPeople.Toward(axis, Math.Sqrt(0.92)));

    var session = testPeople.Build(intents =>
    {
      intents.AutomaticNaming = false;
      foreach (var rf in refFaces)
      {
        intents.SetAnswer(rf, FaceAnswer.Person, grandpaId);
      }
    });
    session.Learn();
    var ctx = new NameCandidateContext(new RelationshipGraph([]), new PeopleTimeIndex(session.Items));
    var scanCandidates = NameCandidates.For(session, [scanFace], ctx);
    var printCandidates = NameCandidates.For(session, [printFace], ctx);
    var screenCandidates = NameCandidates.For(session, [screenFace], ctx);
    var realCandidates = NameCandidates.For(session, [realFace], ctx);
    Require(scanCandidates.Any(c => c.Person == grandpaId), "NameCandidates must offer deceased relative on their undated scanned print.");
    Require(printCandidates.Any(c => c.Person == grandpaId), "NameCandidates must offer deceased relative on a photographed print.");
    Require(screenCandidates.Any(c => c.Person == grandpaId), "NameCandidates must offer deceased relative on a screen photo.");
    Require(realCandidates.All(c => c.Person != grandpaId), "NameCandidates must still exclude deceased relative from a real 2013 camera photo.");

    var autoNames = AutomaticFaceNaming.Run(session, pass: 1);
    Require(autoNames.TryGetValue(scanFace, out var scanAuto) && scanAuto.Person == grandpaId,
        "AutomaticFaceNaming must assign deceased relative on their undated scanned print.");
    Require(autoNames.TryGetValue(printFace, out var printAuto) && printAuto.Person == grandpaId,
        "AutomaticFaceNaming must assign deceased relative on a photographed print (surface_kind='print').");
    Require(autoNames.TryGetValue(screenFace, out var screenAuto) && screenAuto.Person == grandpaId,
        "AutomaticFaceNaming must assign deceased relative on a screen photo (surface_kind='screen').");
    Require(!autoNames.ContainsKey(realFace),
        "AutomaticFaceNaming must still block deceased relative on a real 2013 camera photo taken after death.");
  }

  private static void LifespanBracketsIncludeDiedUntaggedPeopleAndNamedPetsAndExcludeHidden()
  {
    using var library = new TidyTestLibrary();
    AddScan(library, "s1", "2013-04-28T10:00:00", "Canon", "Canon MG8200");
    AddScan(library, "s2", "2013-04-28T10:05:00", "Canon", "Canon MG8200");
    AddScan(library, "s_hidden", "2013-04-28T10:10:00", "Canon", "Canon MG8200");

    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, died, hidden, kind, state, created_by, created_at, updated_at)
        VALUES
          ('p_child', 'Nora', '1978-03-14', NULL, 0, NULL, 'active', 'user', '{Now}', '{Now}'),
          ('p_grandpa', 'Olav', '1918', '1991-09-02', 0, NULL, 'active', 'user', '{Now}', '{Now}'),
          ('p_dog', 'Bamse', '1981', '1988', 0, 'pet', 'active', 'user', '{Now}', '{Now}'),
          ('p_hidden', 'Secret', '2005', '2006', 1, NULL, 'active', 'user', '{Now}', '{Now}'),
          ('p_impossible', 'Future', '1999', NULL, 0, NULL, 'active', 'user', '{Now}', '{Now}');

        -- Untagged-box item_people for child + grandpa, plus pet_photos for dog on s1.
        INSERT INTO item_people (minnex_item_id, person_id, faced, unmatched_region)
        VALUES ('minnex_item_s1', 'p_child', 0, 0),
               ('minnex_item_s1', 'p_grandpa', 0, 0),
               ('minnex_item_s_hidden', 'p_hidden', 0, 0);
        INSERT INTO pet_photos (pet_id, minnex_item_id, change_id, added_at) VALUES ('p_dog', 'minnex_item_s1', 'chg_pet', '{Now}');

        -- Contradictory lifespan on s2 (born 1999 + died 1991) must not crash or emit NaN.
        INSERT INTO item_people (minnex_item_id, person_id, faced, unmatched_region)
        VALUES ('minnex_item_s2', 'p_grandpa', 0, 0), ('minnex_item_s2', 'p_impossible', 0, 0);
        """);

    var page = library.Scans.Sessions("undated", 0, 20);
    var sessionPhotos = page["sessions"]![0]!["photos"]!.AsArray();
    Require(sessionPhotos.All(p => p!["minnexItemId"]!.GetValue<string>() != "minnex_item_s_hidden"),
        "A scan showing a hidden person must be kept completely out of the Scans room.");
    var s1People = sessionPhotos.Single(p => p!["minnexItemId"]!.GetValue<string>() == "minnex_item_s1")!["people"]!.AsArray()
        .Select(p => p!["personId"]!.GetValue<string>())
        .ToHashSet(StringComparer.Ordinal);
    Require(s1People.Contains("p_child") && s1People.Contains("p_grandpa") && s1People.Contains("p_dog") && !s1People.Contains("p_hidden"),
        $"Untagged item_people and named pets must appear while hidden people stay excluded; got {string.Join(", ", s1People)}.");

    var hints = library.Scans.Hints("minnex_item_s1")!;
    var clues = hints["photoClues"]!.AsArray().ToDictionary(c => c!["minnexItemId"]!.GetValue<string>());
    var s1Clue = clues["minnex_item_s1"]!;
    Require(s1Clue["notBeforeYear"]!.GetValue<int>() == 1981 && s1Clue["notAfterYear"]!.GetValue<int>() == 1988,
        $"Pet (1981–1988) + child (1978) + grandpa (died 1991) must tighten s1 bracket to [1981, 1988]; got {s1Clue.ToJsonString()}.");

    // Ensure no hollow 'not_before' hint row is emitted.
    Require(hints["hints"]!.AsArray().All(h => h!["kind"]!.GetValue<string>() != "not_before"),
        "Hollow not_before hint rows must not be emitted; session earliestPossibleYear/latestPossibleYear carry bracket metadata.");

    // Contradictory lifespan on s2 degrades gracefully to scanYear upper bound.
    var s2Clue = clues["minnex_item_s2"]!;
    Require(s2Clue["notAfterYear"]!.GetValue<int>() == 2013 && s2Clue["notBeforeYear"]!.GetValue<int>() == 1999,
        $"Contradictory bracket on s2 must relax upper bound cleanly; got {s2Clue.ToJsonString()}.");
  }

  private static void MultiplicativeQualityWeightedPosteriorAndHonestSupportingReadings()
  {
    using var library = new TidyTestLibrary();
    AddScan(library, "s1", "2013-04-28T10:00:00", "Canon", "Canon MG8200");

    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at)
        VALUES
          ('p_nora', 'Nora', '1978-03-14', 'active', 'user', '{Now}', '{Now}'),
          ('p_erik', 'Erik', '1975-07-01', 'active', 'user', '{Now}', '{Now}'),
          ('p_hanna', 'Hanna', '1972-10-10', 'active', 'user', '{Now}', '{Now}'),
          ('p_noisy', 'Noisy', '1950-01-01', 'active', 'user', '{Now}', '{Now}');
        """);

    // High-quality faces pointing tightly to ~1983 (Nora ~5 child, Erik ~8 child, Hanna ~11 child)
    // PLUS one terrible-quality occluded sunglassed face falsely read as 'baby' for someone born 1950!
    AddFace(library.Path, "f1", "minnex_item_s1", "p_nora", "child", 0.92, px: 140, sharpness: 180, yaw: 0.10, eyewear: "none", eyewearP: 0.95, exprState: "read");
    AddFace(library.Path, "f2", "minnex_item_s1", "p_erik", "child", 0.90, px: 130, sharpness: 170, yaw: 0.12, eyewear: "none", eyewearP: 0.95, exprState: "read");
    AddFace(library.Path, "f3", "minnex_item_s1", "p_hanna", "child", 0.85, px: 120, sharpness: 160, yaw: 0.15, eyewear: "none", eyewearP: 0.95, exprState: "read");
    AddFace(library.Path, "f4", "minnex_item_s1", "p_noisy", "baby", 0.20, px: 26, sharpness: 25, yaw: 0.85, eyewear: "sunglasses", eyewearP: 0.90, exprState: "not_fitted");

    var hints = library.Scans.Hints("minnex_item_s1")!;
    var clue = hints["photoClues"]![0]!;
    var year = clue["suggestedYear"]!.GetValue<int>();
    Require(year is >= 1982 and <= 1985, $"Joint multiplicative posterior should land in 1982–1985; got {year} ({clue.ToJsonString()}).");

    var faceHint = hints["hints"]!.AsArray().Single(h => h!["kind"]!.GetValue<string>() == "face_ages")!;
    var readingNames = faceHint["detail"]!["readings"]!.AsArray().Select(r => r!["name"]!.GetValue<string>()).ToArray();
    Require(!readingNames.Contains("Noisy"), $"Contradicting low-quality reading must never appear in supporting readings; got {string.Join(", ", readingNames)}.");

    // Verify quality weight monotonicity directly.
    var sharpFrontal = TidyScanDating.FaceQualityWeight(new TidyScanDating.PhotoFaceReading("i", "f", "p", "A", LifeDate.Parse("1978"), null, "child", 0.9, 120, 150, 0.1, "none", 0.9, "read", null));
    var blurrySunglassed = TidyScanDating.FaceQualityWeight(new TidyScanDating.PhotoFaceReading("i", "f", "p", "A", LifeDate.Parse("1978"), null, "child", 0.9, 28, 30, 0.75, "sunglasses", 0.9, "not_fitted", null));
    Require(sharpFrontal > blurrySunglassed * 5.0, $"Sharp frontal face weight ({sharpFrontal:F3}) must vastly outweigh blurry occluded face ({blurrySunglassed:F3}).");
  }

  private static void EmpiricalSelfCalibrationCorrectsBwBiasAndExcludesPrintsAndScans()
  {
    using var library = new TidyTestLibrary();
    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at)
        VALUES ('p_ref', 'Astrid', '1970-01-01', 'active', 'user', '{Now}', '{Now}'),
               ('p_target', 'Bjarne', '1955-01-01', 'active', 'user', '{Now}', '{Now}');
        """);

    // Seed 25 dated B&W camera photos where Astrid is 26 years old (1996) but classifier reads 'middle' (B&W aging bias!).
    for (var i = 0; i < 25; i++)
    {
      var key = $"bw_cal_{i}";
      library.Item(key, $"1996-06-{(i % 20) + 1:D2}T10:00:00", "datetime", "exif");
      AddCameraProfile(library.Path, $"minnex_item_{key}");
      AddColorProfile(library.Path, $"minnex_item_{key}", blackAndWhite: true);
      AddFace(library.Path, $"f_cal_{i}", $"minnex_item_{key}", "p_ref", "middle", 0.85);
    }

    // Seed 25 bogus 'print' surface photos claiming 'middle' = age 80 — MUST be excluded from calibration!
    for (var i = 0; i < 25; i++)
    {
      var key = $"print_cal_{i}";
      library.Item(key, $"2050-06-01T10:00:00", "datetime", "exif");
      AddCameraProfile(library.Path, $"minnex_item_{key}");
      AddColorProfile(library.Path, $"minnex_item_{key}", blackAndWhite: true);
      AddFace(library.Path, $"f_pcal_{i}", $"minnex_item_{key}", "p_ref", "middle", 0.85);
      ThumbnailTestSupport.Execute(library.Path, $$"""
          INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, surface_kind, surface_p, sensitive_scores, source_revision_id, stage_version, read_at)
          SELECT id, 'siglip', 'image-vocabulary-1', 'policy-1', 'photo', 0.9, 0.5, 'print', 0.9, '{}', shown_revision_id, 1, '{{Now}}'
          FROM minnex_items WHERE id = 'minnex_item_{{key}}';
          """);
    }

    // Undated B&W scan showing Bjarne (born 1955) classified as 'middle' — calibrated B&W curve should predict ~1981 (age ~26), not uncalibrated ~2002 (age ~47)!
    AddScan(library, "bw_scan", "2013-04-28T10:00:00", "Canon", "Canon MG8200");
    AddColorProfile(library.Path, "minnex_item_bw_scan", blackAndWhite: true);
    AddFace(library.Path, "f_bw_scan", "minnex_item_bw_scan", "p_target", "middle", 0.85);

    var hints = library.Scans.Hints("minnex_item_bw_scan")!;
    var calibratedYear = hints["photoClues"]![0]!["suggestedYear"]!.GetValue<int>();
    Require(calibratedYear is >= 1979 and <= 1986,
        $"Empirical B&W self-calibration must pull 'middle' estimate toward ~1981 (age ~26); got {calibratedYear}.");
  }

  private static void ChronologicalFaceEmbeddingKnnWorksWithoutBirthDate()
  {
    using var library = new TidyTestLibrary();
    // Person has NO birth date at all (born = NULL)!
    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at)
        VALUES ('p_noborn', 'Hakon', NULL, 'active', 'user', '{Now}', '{Now}');
        """);

    var vec1982 = MakeAxisEmbedding(0);
    var vec2018 = MakeAxisEmbedding(1);

    // Seed 260 undated scans FIRST (exceeding the per-person SQL LIMIT of 240) to prove SQL eligibility filters
    // out undated scans BEFORE applying LIMIT, so later dated camera photos are never truncated!
    using (var conn = PipelineSqlite.OpenReadWrite(library.Path))
    using (var tx = conn.BeginTransaction())
    using (var cmd = conn.CreateCommand())
    {
      cmd.Transaction = tx;
      cmd.CommandText = $"INSERT OR IGNORE INTO source_folders (id, name, root_name, ignores_case, created_at) VALUES ('sf_knn_bulk', 'Bulk', 'Bulk', 1, '{Now}');";
      cmd.ExecuteNonQuery();
      for (var s = 0; s < 260; s++)
      {
        var id = $"minnex_item_aa_scan_{s:000}";
        var copyId = $"fc_aa_scan_{s:000}";
        var rev = $"rev_aa_scan_{s:000}";
        var faceId = $"face_aa_scan_{s:000}";
        cmd.CommandText = $$"""
            INSERT INTO minnex_items (id, state, canonical_file_copy_id, shown_revision_id, captured_at, captured_at_precision, display_name, created_at, updated_at)
            VALUES ('{{id}}', 'active', '{{copyId}}', '{{rev}}', '2020-01-10T10:00:00', 'datetime', 'scan_{{s:000}}.jpg', '{{Now}}', '{{Now}}');
            INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
            VALUES ('{{copyId}}', 'sf_knn_bulk', 'scan_{{s:000}}.jpg', '', 'scan_{{s:000}}.jpg', 'jpg', '{{id}}', 'present', 1000, 1, '{{rev}}', '{{Now}}', '{{Now}}');
            INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
            VALUES ('{{rev}}', '{{copyId}}', 1, 'active', 1000, 1, '{{Now}}');
            INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
            VALUES ('{{rev}}', 1, 1, 'jpg', 'photo', 0, 'scan', 'Epson', 0, 'V600', 'scan', jsonb('{}'), jsonb('{}'), '{{Now}}');
            INSERT INTO faces (id, minnex_item_id, detection_source, state, kind, box_x, box_y, box_w, box_h, px, score, sharpness, yaw, detector_model, created_at, updated_at)
            VALUES ('{{faceId}}', '{{id}}', 'auto', 'current', 'person', 0.5, 0.5, 0.2, 0.2, 160, 0.98, 80, 0.1, 'scrfd', '{{Now}}', '{{Now}}');
            INSERT INTO face_people (face_id, owner_person_id, owner_by, updated_at) VALUES ('{{faceId}}', 'p_noborn', 'user', '{{Now}}');
            INSERT INTO face_embeddings (face_ordinal, model, vector)
            SELECT ordinal, 'auraface-glintr100', $vec FROM faces WHERE id = '{{faceId}}';
            """;
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$vec", vec2018);
        cmd.ExecuteNonQuery();
      }

      tx.Commit();
    }

    for (var i = 0; i < 4; i++)
    {
      library.Item($"ref82_{i}", $"1982-06-0{i + 1}T10:00:00", "datetime", "exif");
      AddCameraProfile(library.Path, $"minnex_item_ref82_{i}");
      AddFace(library.Path, $"f82_{i}", $"minnex_item_ref82_{i}", "p_noborn", null, 0, embedding: vec1982);
      library.Item($"ref18_{i}", $"2018-06-0{i + 1}T10:00:00", "datetime", "exif");
      AddCameraProfile(library.Path, $"minnex_item_ref18_{i}");
      AddFace(library.Path, $"f18_{i}", $"minnex_item_ref18_{i}", "p_noborn", null, 0, embedding: vec2018);
    }

    // Undated scan face closely matches Hakon's 1982 appearance!
    AddScan(library, "scan_knn", "2020-01-10T10:00:00", "Epson", "V600");
    AddFace(library.Path, "f_scan_knn", "minnex_item_scan_knn", "p_noborn", null, 0, embedding: vec1982);

    var hints = library.Scans.Hints("minnex_item_scan_knn")!;
    var clue = hints["photoClues"]![0]!;
    var year = clue["suggestedYear"]!.GetValue<int>();
    Require(year is >= 1981 and <= 1983, $"Face-embedding k-NN must date person without birth date near 1982; got {year} ({clue.ToJsonString()}).");
  }

  private static void KeywordsOcrImprintsAndSocialPriorsRefineEstimates()
  {
    using var library = new TidyTestLibrary();
    AddScan(library, "xmas", "2013-04-28T10:00:00", "Canon", "Canon MG8200");
    AddScan(library, "bday", "2013-04-28T10:01:00", "Canon", "Canon MG8200");
    AddScan(library, "ocr_valid", "2013-04-28T10:02:00", "Canon", "Canon MG8200");
    AddScan(library, "ocr_bogus", "2013-04-28T10:03:00", "Canon", "Canon MG8200");
    AddScan(library, "met_pair", "2013-04-28T10:04:00", "Canon", "Canon MG8200");

    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at)
        VALUES
          ('p_kid', 'Nora', '1978-03-14', 'active', 'user', '{Now}', '{Now}'),
          ('p_a', 'Marte', '1976-01-01', 'active', 'user', '{Now}', '{Now}'),
          ('p_b', 'Lars', '1975-01-01', 'active', 'user', '{Now}', '{Now}');
        INSERT INTO person_dates (id, person_id, kind, date, label, with_person_id, change_id)
        VALUES ('pd_met', 'p_a', 'met', '2001-05-01', 'Met', 'p_b', 'chg_pd');
        """);

    AddFace(library.Path, "fx1", "minnex_item_xmas", "p_kid", "child", 0.90);
    AddKeywords(library.Path, "minnex_item_xmas", ("christmas_tree", 0.85, 3.2));

    AddFace(library.Path, "fb1", "minnex_item_bday", "p_kid", "toddler", 0.90);
    AddKeywords(library.Path, "minnex_item_bday", ("birthday", 0.85, 3.2));

    AddOcr(library.Path, "minnex_item_ocr_valid", "'87 07 14");

    // Negative OCR test: printed year 1940 is impossible for Nora (born 1978) and must be ignored.
    AddFace(library.Path, "fo1", "minnex_item_ocr_bogus", "p_kid", "toddler", 0.90);
    AddOcr(library.Path, "minnex_item_ocr_bogus", "EST. 1940");

    // Social prior: Marte & Lars met in 2001, both read as 'adult' (20-35 -> 1995-2010), 'met' pulls posterior >= 2001.
    AddFace(library.Path, "fm1", "minnex_item_met_pair", "p_a", "adult", 0.85);
    AddFace(library.Path, "fm2", "minnex_item_met_pair", "p_b", "adult", 0.85);

    var hints = library.Scans.Hints("minnex_item_xmas")!;
    var clues = hints["photoClues"]!.AsArray().ToDictionary(c => c!["minnexItemId"]!.GetValue<string>());

    Require(clues["minnex_item_xmas"]!["suggestedMonth"]!.GetValue<int>() == 12,
        $"Christmas keyword must suggest December; got {clues["minnex_item_xmas"]!.ToJsonString()}.");
    Require(clues["minnex_item_bday"]!["suggestedMonth"]!.GetValue<int>() == 3,
        $"Birthday keyword must cross-match Nora's March birth month; got {clues["minnex_item_bday"]!.ToJsonString()}.");
    Require(clues["minnex_item_ocr_valid"]!["suggestedYear"]!.GetValue<int>() == 1987
        && clues["minnex_item_ocr_valid"]!["suggestedMonth"]!.GetValue<int>() == 7,
        $"Quartz OCR imprint '87 07 14 must yield July 1987; got {clues["minnex_item_ocr_valid"]!.ToJsonString()}.");
    Require(clues["minnex_item_ocr_bogus"]!["suggestedYear"]!.GetValue<int>() >= 1978,
        $"Out-of-bracket OCR year 1940 must be ignored; got {clues["minnex_item_ocr_bogus"]!.ToJsonString()}.");
    Require(clues["minnex_item_met_pair"]!["suggestedYear"]!.GetValue<int>() >= 2001,
        $"Social 'met' prior (2001) must pull pair posterior to >= 2001; got {clues["minnex_item_met_pair"]!.ToJsonString()}.");
  }

  private static void OneDimensionalEraSubClusteringSeparatesMultiEraSessions()
  {
    using var library = new TidyTestLibrary();
    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at)
        VALUES ('p_nora', 'Nora', '1978-03-14', 'active', 'user', '{Now}', '{Now}');
        """);

    // 3 early baby B&W square scans (~1979) followed by 3 later child color 3:2 scans (~1985) in one sitting.
    for (var i = 1; i <= 3; i++)
    {
      AddScan(library, $"e1_{i}", $"2013-04-28T10:0{i}:00", "Canon", "Canon MG8200", aspectRatio: 1.0);
      AddColorProfile(library.Path, $"minnex_item_e1_{i}", blackAndWhite: true);
      AddFace(library.Path, $"fe1_{i}", $"minnex_item_e1_{i}", "p_nora", "baby", 0.92);
    }

    for (var i = 1; i <= 3; i++)
    {
      AddScan(library, $"e2_{i}", $"2013-04-28T10:1{i}:00", "Canon", "Canon MG8200", aspectRatio: 1.5);
      AddColorProfile(library.Path, $"minnex_item_e2_{i}", blackAndWhite: false);
      AddFace(library.Path, $"fe2_{i}", $"minnex_item_e2_{i}", "p_nora", "child", 0.92);
    }

    var hints = library.Scans.Hints("minnex_item_e1_1")!;
    Require(hints["multiEra"]!.GetValue<bool>(), $"Multi-era session must set multiEra=true: {hints.ToJsonString()}.");
    var eras = hints["eraGroups"]!.AsArray();
    Require(eras.Count == 2, $"Expected 2 distinct era groups (~1979 and ~1985); got {eras.Count}: {eras.ToJsonString()}.");
    var firstIds = eras[0]!["minnexItemIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    var secondIds = eras[1]!["minnexItemIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    Require(firstIds.SequenceEqual(new[] { "minnex_item_e1_1", "minnex_item_e1_2", "minnex_item_e1_3" })
        && secondIds.SequenceEqual(new[] { "minnex_item_e2_1", "minnex_item_e2_2", "minnex_item_e2_3" }),
        $"Era groups must cleanly separate early and late scans; got {eras.ToJsonString()}.");
  }

  private static void HardenedSimilarPhotosFolderPathsScanTimeAndManualSourceKind()
  {
    using var library = new TidyTestLibrary();
    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at)
        VALUES ('p_nora', 'Nora', '1978-03-14', 'active', 'user', '{Now}', '{Now}');
        """);

    // Two scans in one sitting; scan1 has a folder capture time in file_copy_capture_times that must NOT be used as ScanTime.
    AddScan(library, "sc1", "2013-04-28T10:00:00", "Canon", "Canon MG8200");
    AddScan(library, "sc2", "2013-04-28T10:05:00", "Canon", "Canon MG8200");
    AddFace(library.Path, "fsc1", "minnex_item_sc1", "p_nora", "toddler", 0.92);
    AddFace(library.Path, "fsc2", "minnex_item_sc2", "p_nora", "toddler", 0.92);

    // Add a historical folder path and parent_folder_names containing 1980.
    ThumbnailTestSupport.Execute(library.Path, """
        UPDATE source_folders SET parent_folder_names = '["Family Album 1980"]';
        """);

    // Look-alikes from 2009:
    // - m_print has surface_kind = 'print' -> MUST be excluded!
    // - m_burst1 and m_burst2 share near_duplicate_group = 42 -> MUST collapse into 1 match with collapsedCount = 1!
    // - m_other is a distinct March 2009 iPhone match for sc2 -> conflicts with 1980 toddler ages -> ageConflict = true!
    library.Item("m_print", "2009-03-10T12:00:00", "datetime", "exif");
    library.Item("m_burst1", "2009-03-14T14:00:00", "datetime", "exif");
    library.Item("m_burst2", "2009-03-14T14:00:05", "datetime", "exif");
    library.Item("m_other", "2009-03-14T14:05:00", "datetime", "exif");
    ThumbnailTestSupport.Execute(library.Path, $$"""
        UPDATE minnex_items SET camera_model = 'iPhone' WHERE id IN ('minnex_item_m_burst1', 'minnex_item_m_burst2', 'minnex_item_m_other');
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, surface_kind, surface_p, sensitive_scores, source_revision_id, stage_version, read_at)
        SELECT id, 'siglip', 'image-vocabulary-1', 'policy-1', 'photo', 0.9, 0.5, 'print', 0.85, '{}', shown_revision_id, 1, '{{Now}}'
        FROM minnex_items WHERE id = 'minnex_item_m_print';
        INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, near_duplicate_group, found_at)
        SELECT id, 'siglip', shown_revision_id, X'', 42, '{{Now}}'
        FROM minnex_items WHERE id IN ('minnex_item_m_burst1', 'minnex_item_m_burst2');
        """);

    library.Evidence.Like("sc1", ("m_print", 0.98), ("m_burst1", 0.95), ("m_burst2", 0.93));
    library.Evidence.Like("sc2", ("m_other", 0.92));

    // Also add a manually queued Snapchat photo (item_scan_intent without scanner profile) + a scan with folder-only ScanTime.
    library.Item("snap_manual", "2026-12-20T18:00:00", "datetime", "exif");
    ThumbnailTestSupport.Execute(library.Path, $$"""
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'social', 'Snapchat', 0, 'Snapchat', 'social', jsonb('{}'), jsonb('{}'), '{{Now}}'
        FROM minnex_items WHERE id = 'minnex_item_snap_manual';
        INSERT INTO item_scan_intent (minnex_item_id, change_id) VALUES ('minnex_item_snap_manual', 'chg_snap');
        """);

    AddScan(library, "folder_only_time", "1985-01-01", "date", "Nikon", "LS-5000");
    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO file_copy_capture_times (revision_id, local_time, offset_minutes, is_utc, precision, source, source_key, stand_in, resolved_at)
        SELECT shown_revision_id, '1985-01-01', NULL, 0, 'date', 'folder', NULL, 0, '{Now}'
        FROM minnex_items WHERE id = 'minnex_item_folder_only_time';
        """);

    var hints = library.Scans.Hints("minnex_item_sc1")!;
    var folderHint = hints["hints"]!.AsArray().Single(h => h!["kind"]!.GetValue<string>() == "folder_name")!;
    Require(folderHint["year"]!.GetValue<int>() == 1980, $"parent_folder_names year 1980 must be detected; got {folderHint.ToJsonString()}.");

    var simHint = hints["hints"]!.AsArray().Single(h => h!["kind"]!.GetValue<string>() == "similar_photos")!;
    var detail = simHint["detail"]!;
    Require(detail["ageConflict"]!.GetValue<bool>(), $"2009 look-alikes against 1980 toddler faces must flag ageConflict=true: {simHint.ToJsonString()}.");
    var pairs = detail["pairs"]!.AsArray();
    Require(pairs.Count == 2, $"Burst pair must collapse so 2 scans yield 2 comparison pairs; got {pairs.ToJsonString()}.");
    Require(pairs.All(p => p!["matchItemId"]!.GetValue<string>() != "minnex_item_m_print"), "print surface look-alike must be excluded.");
    var sc1Pair = pairs.Single(p => p!["scanItemId"]!.GetValue<string>() == "minnex_item_sc1")!;
    Require(sc1Pair["collapsedCount"]!.GetValue<int>() == 1 && sc1Pair["matchCamera"]!.GetValue<string>() == "iPhone",
        $"Burst collapse count and match camera must be reported: {sc1Pair.ToJsonString()}.");

    // Verify manual sourceKind + folder-only ScanTime exclusion + show=all.
    var allSessions = library.Scans.Sessions("all", 0, 20)["sessions"]!.AsArray();
    var manualSession = allSessions.Single(s => s!["key"]!.GetValue<string>() == "minnex_item_snap_manual")!;
    Require(manualSession["sourceKind"]!.GetValue<string>() == "manual" && manualSession["scannerKey"]!.GetValue<string>() == "Snapchat",
        $"Manual non-scanner item must report sourceKind='manual' and origin app; got {manualSession.ToJsonString()}.");

    var waitingSessions = library.Scans.Sessions("waiting", 0, 20)["sessions"]!.AsArray();
    Require(waitingSessions.Any(s => s!["key"]!.GetValue<string>() == "minnex_item_snap_manual"),
        "Manually queued non-scanner items must appear in the waiting list immediately.");

    var folderTimeSession = allSessions.Single(s => s!["key"]!.GetValue<string>() == "minnex_item_folder_only_time")!;
    Require(folderTimeSession["scannedAt"] is null,
        $"Folder-derived timestamp must never be used as ScanTime; got {folderTimeSession.ToJsonString()}.");
  }

  private static void AddScan(TidyTestLibrary library, string key, string at, string make, string model, double? aspectRatio = null) =>
      AddScan(library, key, at, "datetime", make, model, aspectRatio);

  private static void AddScan(TidyTestLibrary library, string key, string at, string precision, string make, string model, double? aspectRatio = null)
  {
    library.Item(key, at, precision, "exif");
    var aspectSql = aspectRatio is { } ar ? $", aspect_ratio = {ar.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
    ThumbnailTestSupport.Execute(library.Path, $$"""
        UPDATE minnex_items SET camera_make = '{{make}}', camera_model = '{{model}}'{{aspectSql}} WHERE id = 'minnex_item_{{key}}';
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'scan', '{{make}} Scan', 0, '{{model}}', 'scan', jsonb('{}'), jsonb('{}'), '{{Now}}'
        FROM minnex_items WHERE id = 'minnex_item_{{key}}';
        """);
  }

  private static void AddFace(
      string dbPath,
      string faceId,
      string itemId,
      string personId,
      string? ageClass,
      double ageP,
      int px = 120,
      int sharpness = 150,
      double yaw = 0.1,
      string eyewear = "none",
      double eyewearP = 0.9,
      string? exprState = null,
      byte[]? embedding = null)
  {
    using var connection = PipelineSqlite.OpenReadWrite(dbPath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        INSERT INTO faces (id, minnex_item_id, detection_source, state, kind, box_x, box_y, box_w, box_h, px, score, sharpness, yaw, detector_model, created_at, updated_at)
        VALUES ($fid, $item, 'auto', 'current', 'person', 0.5, 0.5, 0.2, 0.2, $px, 0.98, $sharp, $yaw, 'scrfd', '{Now}', '{Now}');
        INSERT INTO face_people (face_id, owner_person_id, owner_by, updated_at) VALUES ($fid, $pid, 'user', '{Now}');
        """;
    command.Parameters.AddWithValue("$fid", faceId);
    command.Parameters.AddWithValue("$item", itemId);
    command.Parameters.AddWithValue("$px", px);
    command.Parameters.AddWithValue("$sharp", sharpness);
    command.Parameters.AddWithValue("$yaw", yaw);
    command.Parameters.AddWithValue("$pid", personId);
    command.ExecuteNonQuery();

    if (ageClass is not null)
    {
      using var attr = connection.CreateCommand();
      attr.CommandText = $"""
          INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, eyewear, eyewear_p, read_at)
          VALUES ($fid, 'siglip', 'neutral', 0.8, $age, $ageP, $eye, $eyeP, '{Now}');
          """;
      attr.Parameters.AddWithValue("$fid", faceId);
      attr.Parameters.AddWithValue("$age", ageClass);
      attr.Parameters.AddWithValue("$ageP", ageP);
      attr.Parameters.AddWithValue("$eye", eyewear);
      attr.Parameters.AddWithValue("$eyeP", eyewearP);
      attr.ExecuteNonQuery();
    }

    if (exprState is not null)
    {
      using var expr = connection.CreateCommand();
      expr.CommandText = exprState == "read"
          ? $"INSERT INTO face_expressions (face_id, model, state, blink_left, blink_right, smile, sideways, up, turn, tilt, read_at) VALUES ($fid, 'lm', 'read', 0, 0, 50, 0, 0, 5, 0, '{Now}');"
          : $"INSERT INTO face_expressions (face_id, model, state, read_at) VALUES ($fid, 'lm', 'not_fitted', '{Now}');";
      expr.Parameters.AddWithValue("$fid", faceId);
      expr.ExecuteNonQuery();
    }

    if (embedding is not null)
    {
      using var emb = connection.CreateCommand();
      emb.CommandText = """
          INSERT INTO face_embeddings (face_ordinal, model, vector)
          SELECT ordinal, 'auraface-glintr100', $vec FROM faces WHERE id = $fid;
          """;
      emb.Parameters.AddWithValue("$fid", faceId);
      emb.Parameters.AddWithValue("$vec", embedding);
      emb.ExecuteNonQuery();
    }
  }

  private static void AddColorProfile(string dbPath, string itemId, bool blackAndWhite)
  {
    ThumbnailTestSupport.Execute(dbPath, $$"""
        INSERT INTO color_profiles (
            minnex_item_id, algorithm_version, source_revision_id, source_artifact_id, dominant, dominant_l, dominant_a, dominant_b,
            family, category, shade, hue_segment, temperature, saturation, brightness, contrast, dynamic_range, colorfulness,
            variety, black_and_white, tone_key, tile_color, profile, analyzed_at)
        SELECT id, 1, shown_revision_id, 'art_' || id, '#808080', 50, 0, 0, 'neutral', 'neutral', 'gray', 'neutral', 'neutral',
               0, 50, 50, 0.5, 0, 'low', {{(blackAndWhite ? 1 : 0)}}, '{{(blackAndWhite ? "bw" : "warm")}}', '#808080', jsonb('{}'), '{{Now}}'
        FROM minnex_items WHERE id = '{{itemId}}';
        """);
  }

  private static void AddKeywords(string dbPath, string itemId, params (string ConceptId, double P, double Z)[] keywords)
  {
    var vocab = new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);
    var readings = keywords.Select(k => new KeywordReading("activity", k.ConceptId, k.P, k.Z)).ToArray();
    var blob = ImageReadingCodec.EncodeKeywords(readings, vocab);
    using var connection = PipelineSqlite.OpenReadWrite(dbPath);
    using var command = connection.CreateCommand();
    command.CommandText = $$"""
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, statistics_id, keywords, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
        SELECT id, 'siglip', $vid, 'policy-1', 'stats-1', $kw, 'photo', 0.9, 0.5, '{}', shown_revision_id, 1, '{{Now}}'
        FROM minnex_items WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$vid", vocab.Vocabulary.Id);
    command.Parameters.AddWithValue("$kw", blob);
    command.Parameters.AddWithValue("$id", itemId);
    command.ExecuteNonQuery();
  }

  private static void AddOcr(string dbPath, string itemId, string text)
  {
    using var connection = PipelineSqlite.OpenReadWrite(dbPath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        INSERT INTO text_in_photos (minnex_item_id, ocr_text, engine, engine_version, languages, stage_version, source_revision_id, source_tier, read_at)
        SELECT id, $text, 'vision', '1', 'en', 1, shown_revision_id, 'large', '{Now}'
        FROM minnex_items WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$text", text);
    command.Parameters.AddWithValue("$id", itemId);
    command.ExecuteNonQuery();
  }

  private static byte[] MakeAxisEmbedding(int axis)
  {
    var bytes = new byte[FaceEmbeddingMatrix.Dimensions];
    bytes[axis % bytes.Length] = 127;
    return bytes;
  }

  private static void VeiledPhotosAreExcludedFromCalibrationKnnAndCoAppearances()
  {
    using var library = new TidyTestLibrary();
    library.Item("scan_visible", "2013-04-28T10:00:00", "datetime", "exif");
    library.Item("veiled_hidden", "1982-06-10T12:00:00", "datetime", "exif");
    library.Item("veiled_blurred", "1982-06-11T12:00:00", "datetime", "exif");
    library.Item("veiled_person", "1982-06-12T12:00:00", "datetime", "exif");
    library.Item("veiled_leftout", "1982-06-13T12:00:00", "datetime", "exif");
    AddCameraProfile(library.Path, "minnex_item_veiled_hidden");
    AddCameraProfile(library.Path, "minnex_item_veiled_blurred");
    AddCameraProfile(library.Path, "minnex_item_veiled_person");
    AddCameraProfile(library.Path, "minnex_item_veiled_leftout");

    ThumbnailTestSupport.Execute(library.Path, $$"""
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'scan', 'Canon Scan', 0, 'Canon MG8200', 'scan', jsonb('{}'), jsonb('{}'), '{{Now}}'
        FROM minnex_items WHERE id = 'minnex_item_scan_visible';

        INSERT INTO library_settings (key, value, change_id, updated_at)
        VALUES ('sensitive.flagged', '"blur"', 'chg_blur', '{{Now}}');

        INSERT INTO item_sensitivity (minnex_item_id, assessed, policy_id, faces, detector, state, out_of_sight, assessed_at) VALUES
          ('minnex_item_scan_visible', 1, 'policy_test', 'faces', 'read', 'not_sensitive', 0, '{{Now}}'),
          ('minnex_item_veiled_hidden', 1, 'policy_test', 'faces', 'read', 'not_sensitive', 1, '{{Now}}'),
          ('minnex_item_veiled_blurred', 1, 'policy_test', 'faces', 'read', 'blurred', 0, '{{Now}}'),
          ('minnex_item_veiled_person', 1, 'policy_test', 'faces', 'read', 'not_sensitive', 0, '{{Now}}'),
          ('minnex_item_veiled_leftout', 1, 'policy_test', 'faces', 'read', 'not_sensitive', 0, '{{Now}}');

        INSERT INTO left_out_photos (minnex_item_id, reason, left_at)
        VALUES ('minnex_item_veiled_leftout', 'folders', '{{Now}}');

        INSERT INTO persons (id, name, born, state, hidden, created_by, created_at, updated_at) VALUES
          ('person_no_born', 'Olav Lind', NULL, 'active', 0, 'user', '{{Now}}', '{{Now}}'),
          ('person_partner_no_born', 'Maja Lind', NULL, 'active', 0, 'user', '{{Now}}', '{{Now}}'),
          ('person_with_born', 'Siri Lind', '1970-01-01', 'active', 0, 'user', '{{Now}}', '{{Now}}'),
          ('person_hidden_ref', 'Hidden Ref', '1965-01-01', 'active', 1, 'user', '{{Now}}', '{{Now}}');

        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
          ('minnex_item_veiled_person', 'person_hidden_ref', 1),
          ('minnex_item_veiled_hidden', 'person_no_born', 1),
          ('minnex_item_veiled_hidden', 'person_partner_no_born', 1),
          ('minnex_item_veiled_hidden', 'person_with_born', 1),
          ('minnex_item_veiled_blurred', 'person_no_born', 1),
          ('minnex_item_veiled_blurred', 'person_partner_no_born', 1),
          ('minnex_item_veiled_blurred', 'person_with_born', 1),
          ('minnex_item_veiled_person', 'person_no_born', 1),
          ('minnex_item_veiled_person', 'person_partner_no_born', 1),
          ('minnex_item_veiled_person', 'person_with_born', 1),
          ('minnex_item_veiled_leftout', 'person_no_born', 1),
          ('minnex_item_veiled_leftout', 'person_partner_no_born', 1),
          ('minnex_item_veiled_leftout', 'person_with_born', 1);
        """);

    var emb = MakeAxisEmbedding(7);
    var embPartner = MakeAxisEmbedding(9);
    // Put TWO people without birth dates on the visible scan so k-NN AND ReadSocialPriors/ReadCoAppearances BOTH execute.
    AddFace(library.Path, "face_vis_scan", "minnex_item_scan_visible", "person_no_born", ageClass: null, ageP: 0, embedding: emb);
    AddFace(library.Path, "face_vis_scan_p2", "minnex_item_scan_visible", "person_partner_no_born", ageClass: null, ageP: 0, embedding: embPartner);
    AddFace(library.Path, "face_vh", "minnex_item_veiled_hidden", "person_no_born", ageClass: "child", ageP: 0.9, embedding: emb);
    AddFace(library.Path, "face_vb", "minnex_item_veiled_blurred", "person_no_born", ageClass: "child", ageP: 0.9, embedding: emb);
    AddFace(library.Path, "face_vp", "minnex_item_veiled_person", "person_no_born", ageClass: "child", ageP: 0.9, embedding: emb);
    AddFace(library.Path, "face_vl", "minnex_item_veiled_leftout", "person_no_born", ageClass: "child", ageP: 0.9, embedding: emb);
    AddFace(library.Path, "face_vh_siri", "minnex_item_veiled_hidden", "person_with_born", ageClass: "child", ageP: 0.95);
    AddFace(library.Path, "face_vb_siri", "minnex_item_veiled_blurred", "person_with_born", ageClass: "child", ageP: 0.95);

    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var calibration = EmpiricalAgeCalibration.Build(connection);
      Require(calibration.SampleCount == 0, $"Veiled photos must contribute 0 empirical calibration samples (got {calibration.SampleCount}).");

      var refs = FaceChronologicalKnn.ReadDatedReferences(connection, new[] { "person_no_born" });
      Require(!refs.TryGetValue("person_no_born", out var list) || list.Count == 0,
          $"Veiled photos must contribute 0 k-NN dated references (got {list?.Count ?? 0}).");
    }

    var scans = new TidyScans(library.Path, evidence: null);
    // Waiting list / CanHelp must NOT count the scan as waiting when all other photos of its people are veiled!
    var waiting = scans.Sessions("waiting", 0, 20);
    Require(waiting["counts"]!["waitingSessions"]!.GetValue<int>() == 0
        && waiting["counts"]!["waitingScans"]!.GetValue<int>() == 0,
        $"Veiled embeddings must not inflate waitingSessions/waitingScans (got {waiting["counts"]!.ToJsonString()}).");

    // Self-reference regression: a session with one exactly-dated scan D (showing person_solo with embedding, no born/died)
    // and one undated scan U (no named people) must NOT be counted as waiting, since U has no person for k-NN to match.
    using (var selfLib = new TidyTestLibrary())
    {
      AddScan(selfLib, "dated_d", "2014-05-01T10:00:00", "Canon", "Canon MG8200");
      AddScan(selfLib, "undated_u", "2014-05-01T10:01:00", "Canon", "Canon MG8200");
      ThumbnailTestSupport.Execute(selfLib.Path, $$"""
          INSERT INTO persons (id, name, born, state, hidden, created_by, created_at, updated_at)
          VALUES ('person_solo', 'Siri Berg', NULL, 'active', 0, 'user', '{{Now}}', '{{Now}}');
          INSERT INTO item_capture_time_intent (minnex_item_id, kind, date, how, change_id)
          VALUES ('minnex_item_dated_d', 'date', '1992-07-04', 'by_hand', 'chg_dated_d');
          """);
      AddFace(selfLib.Path, "face_solo_d", "minnex_item_dated_d", "person_solo", ageClass: null, ageP: 0, embedding: emb);
      var selfScans = new TidyScans(selfLib.Path, evidence: null);
      var selfWaiting = selfScans.Sessions("waiting", 0, 20);
      Require(selfWaiting["counts"]!["waitingSessions"]!.GetValue<int>() == 0,
          $"Dated photo D in the same session must not self-reference as k-NN help for undated U (got {selfWaiting["counts"]!.ToJsonString()}).");
    }

    var hints = scans.Hints("minnex_item_scan_visible");
    Require(hints is not null, "Visible undated scan session must return hints payload.");
    var clue = hints!["photoClues"]!.AsArray()[0]!.AsObject();
    Require(clue["suggestedYear"] is null, $"Veiled 1982 references must not leak suggestedYear (got {clue["suggestedYear"]}).");
    var summary = clue["clueSummary"]?.GetValue<string>() ?? string.Empty;
    Require(!summary.Contains("1982", StringComparison.Ordinal), $"Veiled 1982 references must not leak in clueSummary (got '{summary}').");

    // Now seed 255 veiled co-appearance items FIRST (exceeding per-person LIMIT 250) followed by 2 visible dated
    // 1998-1999 camera photos of both people: SQL must filter veiled items BEFORE LIMIT 250 so the visible pair still informs dating!
    using (var conn = PipelineSqlite.OpenReadWrite(library.Path))
    using (var tx = conn.BeginTransaction())
    using (var cmd = conn.CreateCommand())
    {
      cmd.Transaction = tx;
      cmd.CommandText = $"INSERT OR IGNORE INTO source_folders (id, name, root_name, ignores_case, created_at) VALUES ('sf_co_bulk', 'CoBulk', 'CoBulk', 1, '{Now}');";
      cmd.ExecuteNonQuery();
      for (var i = 0; i < 255; i++)
      {
        var id = $"minnex_item_aa_veiled_co_{i:000}";
        var copyId = $"fc_vc_{i:000}";
        var rev = $"rev_vc_{i:000}";
        cmd.CommandText = $$"""
            INSERT INTO minnex_items (id, state, canonical_file_copy_id, shown_revision_id, captured_at, captured_at_precision, display_name, created_at, updated_at)
            VALUES ('{{id}}', 'active', '{{copyId}}', '{{rev}}', '1980-06-01T12:00:00', 'datetime', 'vc_{{i:000}}.jpg', '{{Now}}', '{{Now}}');
            INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
            VALUES ('{{copyId}}', 'sf_co_bulk', 'vc_{{i:000}}.jpg', '', 'vc_{{i:000}}.jpg', 'jpg', '{{id}}', 'present', 1000, 1, '{{rev}}', '{{Now}}', '{{Now}}');
            INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
            VALUES ('{{rev}}', '{{copyId}}', 1, 'active', 1000, 1, '{{Now}}');
            INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
            VALUES ('{{rev}}', 1, 1, 'jpg', 'photo', 0, 'camera', NULL, 1, 'Canon EOS', 'camera', jsonb('{}'), jsonb('{}'), '{{Now}}');
            INSERT INTO item_sensitivity (minnex_item_id, assessed, policy_id, faces, detector, state, out_of_sight, assessed_at)
            VALUES ('{{id}}', 1, 'policy_test', 'faces', 'read', 'not_sensitive', 1, '{{Now}}');
            INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
              ('{{id}}', 'person_no_born', 1),
              ('{{id}}', 'person_partner_no_born', 1);
            """;
        cmd.ExecuteNonQuery();
      }

      for (var j = 0; j < 2; j++)
      {
        var id = $"minnex_item_zz_visible_co_{j}";
        var copyId = $"fc_visco_{j}";
        var rev = $"rev_visco_{j}";
        var yr = 1998 + j;
        cmd.CommandText = $$"""
            INSERT INTO minnex_items (id, state, canonical_file_copy_id, shown_revision_id, captured_at, captured_at_precision, display_name, created_at, updated_at)
            VALUES ('{{id}}', 'active', '{{copyId}}', '{{rev}}', '{{yr}}-07-10T12:00:00', 'datetime', 'visco_{{j}}.jpg', '{{Now}}', '{{Now}}');
            INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
            VALUES ('{{copyId}}', 'sf_co_bulk', 'visco_{{j}}.jpg', '', 'visco_{{j}}.jpg', 'jpg', '{{id}}', 'present', 1000, 1, '{{rev}}', '{{Now}}', '{{Now}}');
            INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
            VALUES ('{{rev}}', '{{copyId}}', 1, 'active', 1000, 1, '{{Now}}');
            INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
            VALUES ('{{rev}}', 1, 1, 'jpg', 'photo', 0, 'camera', NULL, 1, 'Canon EOS', 'camera', jsonb('{}'), jsonb('{}'), '{{Now}}');
            INSERT INTO item_sensitivity (minnex_item_id, assessed, policy_id, faces, detector, state, out_of_sight, assessed_at)
            VALUES ('{{id}}', 1, 'policy_test', 'faces', 'read', 'not_sensitive', 0, '{{Now}}');
            INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
              ('{{id}}', 'person_no_born', 1),
              ('{{id}}', 'person_partner_no_born', 1);
            """;
        cmd.ExecuteNonQuery();
      }

      tx.Commit();
    }

    using (var read = PipelineSqlite.OpenRead(library.Path))
    {
      var photo = new TidyScans.Scan("minnex_item_scan_visible", "Canon MG8200", new DateTime(2013, 4, 28, 10, 0, 0), null, null, null);
      var analyzed = TidyScanDating.AnalyzeSession(read, new[] { photo }, 2013, EmpiricalAgeCalibration.Empty, CancellationToken.None);
      var visClue = analyzed.PhotoClues["minnex_item_scan_visible"];
      Require(visClue.SuggestedYear is >= 1998 and <= 1999,
          $"Visible 1998-1999 co-appearances after 255 veiled rows must survive SQL LIMIT and date near 1998-1999 (got {visClue.SuggestedYear}).");
    }
  }

  private static void StampedKnnCacheIgnoresStaleOlderStampWrite()
  {
    var cache = new TidyScans.StampedKnnCache();
    var liveIndex = 1;
    var s1 = new TidyStamp(Index: 1, View: 10, Intent: 1, People: "p#1");
    var s2 = new TidyStamp(Index: 1, View: 10, Intent: 2, People: "p#1");
    var vec = FaceChronologicalKnn.ToSBytes(MakeAxisEmbedding(3));
    var oldRef = new FaceChronologicalKnn.DatedReferenceFace("person_a", "item_old", 1980.0, vec, 1.0);
    var newRef = new FaceChronologicalKnn.DatedReferenceFace("person_a", "item_new", 1995.0, vec, 1.0);

    // Simulate Request A starting at S1 while Request B completes at newer S2 before A finishes.
    var fromA = cache.GetOrLoad(s1, () => liveIndex, new[] { "person_a" }, _ =>
    {
      var fromB = cache.GetOrLoad(s2, () => liveIndex, new[] { "person_a" }, _ => new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal)
      {
        ["person_a"] = new() { newRef },
      });
      Require(fromB["person_a"].Single().MinnexItemId == "item_new", "Request B at S2 must receive S2 references.");
      return new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal)
      {
        ["person_a"] = new() { oldRef },
      };
    });
    Require(fromA["person_a"].Single().MinnexItemId == "item_old", "Request A still returns its own S1 load to its caller.");

    // A subsequent request at S2 must hit the S2 cache with newRef (never overwritten by late S1 load).
    var loaderCalls = 0;
    var after = cache.GetOrLoad(s2, () => liveIndex, new[] { "person_a" }, _ =>
    {
      loaderCalls++;
      return new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal);
    });
    Require(loaderCalls == 0, "S2 cache entry must remain intact without reloading.");
    Require(after["person_a"].Single().MinnexItemId == "item_new",
        $"Stale S1 write must never overwrite S2 cache (got {after["person_a"].Single().MinnexItemId}).");

    // After a People-stamp change (different People string with newer Intent), cache must replace cleanly and serve hits!
    var s3 = new TidyStamp(Index: 1, View: 10, Intent: 3, People: "p#2");
    var s3Ref = new FaceChronologicalKnn.DatedReferenceFace("person_a", "item_s3", 1999.0, vec, 1.0);
    var loadedS3 = cache.GetOrLoad(s3, () => liveIndex, new[] { "person_a" }, _ => new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal)
    {
      ["person_a"] = new() { s3Ref },
    });
    Require(loadedS3["person_a"].Single().MinnexItemId == "item_s3", "S3 load after People change must return S3 references.");

    var s3Reloads = 0;
    var cachedS3 = cache.GetOrLoad(s3, () => liveIndex, new[] { "person_a" }, _ =>
    {
      s3Reloads++;
      return new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal);
    });
    Require(s3Reloads == 0 && cachedS3["person_a"].Single().MinnexItemId == "item_s3",
        $"People-stamp change must populate cache without repeated reloads (reloads={s3Reloads}).");

    // Cross-Index view rebuild race: Request C starts on Index=1, liveIndex switches to Index=2, Request D caches Index=2,
    // then late Request C finishes on superseded Index=1 -> must NOT overwrite the Index=2 cache!
    var s4NewView = new TidyStamp(Index: 2, View: 1, Intent: 3, People: "p#2");
    var s4Ref = new FaceChronologicalKnn.DatedReferenceFace("person_a", "item_view2", 2004.0, vec, 1.0);
    _ = cache.GetOrLoad(new TidyStamp(Index: 1, View: 10, Intent: 3, People: "p#2"), () => liveIndex, new[] { "person_b" }, missingC =>
    {
      liveIndex = 2;
      _ = cache.GetOrLoad(s4NewView, () => liveIndex, new[] { "person_a" }, missingD => new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal)
      {
        ["person_a"] = new() { s4Ref },
      });
      return new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal)
      {
        ["person_b"] = new() { oldRef },
      };
    });

    var view2Reloads = 0;
    var afterView2 = cache.GetOrLoad(s4NewView, () => liveIndex, new[] { "person_a" }, _ =>
    {
      view2Reloads++;
      return new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal);
    });
    Require(view2Reloads == 0 && afterView2["person_a"].Single().MinnexItemId == "item_view2",
        $"Late load from superseded view Index must not displace current view cache (reloads={view2Reloads}).");
  }

  private static void ContinuousV2AgeReadingsSharpenPosteriorsCalibratePerBandAndKeepV1Fallback()
  {
    using var library = new TidyTestLibrary();
    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, died, state, created_by, created_at, updated_at)
        VALUES
          ('p_nora', 'Nora', '1978-03-14', NULL, 'active', 'user', '{Now}', '{Now}'),
          ('p_ref_bw', 'Astrid', '1970-01-01', NULL, 'active', 'user', '{Now}', '{Now}'),
          ('p_target_bw', 'Bjarne', '1955-01-01', '1990-06-01', 'active', 'user', '{Now}', '{Now}');
        """);

    // 1. Compare coarse v1 "child" slab vs v2 continuous 13-band readings for a 4yo (3-5) and a 12yo (10-13).
    AddScan(library, "v1_child", "2013-04-28T10:00:00", "Canon", "Canon MG8200");
    AddScan(library, "v2_small_child", "2013-04-28T10:01:00", "Canon", "Canon MG8200");
    AddScan(library, "v2_preteen", "2013-04-28T10:02:00", "Canon", "Canon MG8200");

    AddFace(library.Path, "f_v1_child", "minnex_item_v1_child", "p_nora", "child", 0.90);

    var probs3to5 = BandProbs(("3-5", 0.85f), ("6-9", 0.10f), ("1-2", 0.05f));
    AddFaceWithContinuousAge(library.Path, "f_v2_small", "minnex_item_v2_small_child", "p_nora", "child", 0.95, 4.7f, 1.4f, probs3to5);

    var probs10to13 = BandProbs(("10-13", 0.85f), ("6-9", 0.10f), ("14-17", 0.05f));
    AddFaceWithContinuousAge(library.Path, "f_v2_preteen", "minnex_item_v2_preteen", "p_nora", "child", 0.95, 11.8f, 1.6f, probs10to13);

    using (var conn = PipelineSqlite.OpenRead(library.Path))
    {
      var photos = new[]
      {
        new TidyScans.Scan("minnex_item_v1_child", "Canon MG8200", new DateTime(2013, 4, 28, 10, 0, 0), null, null, null),
        new TidyScans.Scan("minnex_item_v2_small_child", "Canon MG8200", new DateTime(2013, 4, 28, 10, 1, 0), null, null, null),
        new TidyScans.Scan("minnex_item_v2_preteen", "Canon MG8200", new DateTime(2013, 4, 28, 10, 2, 0), null, null, null),
      };
      var analyzed = TidyScanDating.AnalyzeSession(conn, photos, 2013, EmpiricalAgeCalibration.Empty, CancellationToken.None);
      var v1 = analyzed.PhotoClues["minnex_item_v1_child"];
      var v2Small = analyzed.PhotoClues["minnex_item_v2_small_child"];
      var v2Preteen = analyzed.PhotoClues["minnex_item_v2_preteen"];

      // v1 fallback still works and lands near 1978 + 7.5 = ~1985/1986.
      Require(v1.SuggestedYear is >= 1984 and <= 1987, $"v1 coarse child fallback should still suggest ~1985-1986; got {v1.SuggestedYear}.");
      // v2 separates 4yo (~1982-1983) from 12yo (~1989-1991) with strictly sharper credible intervals than coarse v1!
      Require(v2Small.SuggestedYear is >= 1982 and <= 1983, $"v2 3-5 band for born 1978 must peak at 1982-1983; got {v2Small.SuggestedYear}.");
      Require(v2Preteen.SuggestedYear is >= 1989 and <= 1991, $"v2 10-13 band for born 1978 must peak at 1989-1991; got {v2Preteen.SuggestedYear}.");
      var v1Width = (v1.CredibleTo ?? 0) - (v1.CredibleFrom ?? 0);
      var v2SmallWidth = (v2Small.CredibleTo ?? 0) - (v2Small.CredibleFrom ?? 0);
      Require(v2SmallWidth < v1Width && v2Small.Confidence > v1.Confidence,
          $"v2 3-5 band posterior (width={v2SmallWidth}, conf={v2Small.Confidence:F3}) must be sharper than coarse v1 slab (width={v1Width}, conf={v1.Confidence:F3}).");
    }

    // 2. Per-(age_band, B&W) residual calibration corrects B&W aging bias without bleeding into color photos, and respects died bracket.
    var probs45to54 = BandProbs(("45-54", 0.85f), ("35-44", 0.10f), ("55-64", 0.05f));
    for (var i = 0; i < 25; i++)
    {
      var key = $"v2_bw_cal_{i}";
      library.Item(key, $"1996-06-{(i % 20) + 1:D2}T10:00:00", "datetime", "exif");
      AddCameraProfile(library.Path, $"minnex_item_{key}");
      AddColorProfile(library.Path, $"minnex_item_{key}", blackAndWhite: true);
      AddFaceWithContinuousAge(library.Path, $"fv2_bw_cal_{i}", $"minnex_item_{key}", "p_ref_bw", "middle", 0.95, 49.5f, 3.8f, probs45to54);
    }

    AddScan(library, "v2_bw_scan", "2013-04-28T11:00:00", "Canon", "Canon MG8200");
    AddColorProfile(library.Path, "minnex_item_v2_bw_scan", blackAndWhite: true);
    AddFaceWithContinuousAge(library.Path, "fv2_bw_scan", "minnex_item_v2_bw_scan", "p_target_bw", "middle", 0.95, 49.5f, 3.8f, probs45to54);

    AddScan(library, "v2_color_scan", "2013-04-28T11:05:00", "Canon", "Canon MG8200");
    AddColorProfile(library.Path, "minnex_item_v2_color_scan", blackAndWhite: false);
    AddFaceWithContinuousAge(library.Path, "fv2_color_scan", "minnex_item_v2_color_scan", "p_ref_bw", "middle", 0.95, 49.5f, 3.8f, probs45to54);

    using (var conn = PipelineSqlite.OpenRead(library.Path))
    {
      var calibration = EmpiricalAgeCalibration.Build(conn);
      Require(calibration.ContinuousSampleCount >= 25, $"Expected >= 25 continuous calibration samples; got {calibration.ContinuousSampleCount}.");

      var bwExpected = calibration.ExpectedContinuousAge(49.5f, 3.8f, probs45to54, "middle", 0.95, isBw: true);
      var colorExpected = calibration.ExpectedContinuousAge(49.5f, 3.8f, probs45to54, "middle", 0.95, isBw: false);
      Require(bwExpected < 34.0, $"B&W residual calibration should pull 45-54 band toward age ~26; got {bwExpected:F1}.");
      Require(colorExpected is > 45.0 and < 54.0, $"B&W bias must not bleed into color calibration; got {colorExpected:F1}.");

      var bwScan = new TidyScans.Scan("minnex_item_v2_bw_scan", "Canon MG8200", new DateTime(2013, 4, 28, 11, 0, 0), null, null, null);
      var bwAnalyzed = TidyScanDating.AnalyzeSession(conn, new[] { bwScan }, 2013, calibration, CancellationToken.None);
      var bwClue = bwAnalyzed.PhotoClues["minnex_item_v2_bw_scan"];
      Require(bwClue.NotAfterYear == 1990 && bwClue.SuggestedYear is >= 1979 and <= 1987,
          $"Calibrated B&W v2 scan for Bjarne (born 1955, died 1990) must land in 1979-1987 within died bracket; got year={bwClue.SuggestedYear}, notAfter={bwClue.NotAfterYear}.");
    }
  }

  private static void Tier2DirectGaussianInfantPrecisionCluesFaceNamingGuardrailsAndPhase2Queries()
  {
    // 1. Tier 2 ContinuousLikelihoodCurve bypasses wide 10-yr band prior & lowers infant sigma floor to 0.25y.
    var cal = EmpiricalAgeCalibration.Empty;
    var wideProbs = BandProbs(("0-1", 0.5f), ("1-2", 0.5f));
    var tier2Model = "siglip2-base-patch16-224+minnex-face-age-head-v2/v3";
    var l3mAt3m = cal.ContinuousLikelihood(0.25f, 0.20f, wideProbs, "baby", 0.9, isBw: false, age: 0.25, ageModel: tier2Model);
    var l3mAt6m = cal.ContinuousLikelihood(0.25f, 0.20f, wideProbs, "baby", 0.9, isBw: false, age: 0.50, ageModel: tier2Model);
    var l3mAt18m = cal.ContinuousLikelihood(0.25f, 0.20f, wideProbs, "baby", 0.9, isBw: false, age: 1.50, ageModel: tier2Model);
    Require(l3mAt3m > l3mAt6m && l3mAt6m > l3mAt18m * 10.0,
        $"Tier 2 infant 0.25y sigma floor must sharply separate 3m ({l3mAt3m:F3}) > 6m ({l3mAt6m:F3}) >> 18m ({l3mAt18m:F4}).");

    // 2. Sub-year infant PickDefaultAge + concise BuildClueSummary ("Nora looks ~6 mo (±3 mo) → Aug 2024" and "Tjalve looks ~5 yrs (±1 yr) → Roughly 1990").
    var babyReading = new TidyScanDating.PhotoFaceReading(
        "item_baby", "f_baby", "p_nora", "Nora Holm", LifeDate.Parse("2024-02-10"), null,
        "baby", 0.95, 160, 180, 0.05, "none", 0.95, "read", null,
        AgeEst: 0.50f, AgeSd: 0.25f, AgeProbs: BandProbs(("0-1", 0.95f), ("1-2", 0.05f)), AgeModel: tier2Model);
    var babyInf = TidyScanDating.InferPhoto(
        "item_baby",
        [babyReading],
        [new TidyScanDating.PhotoLifespanPerson("item_baby", "p_nora", "Nora Holm", LifeDate.Parse("2024-02-10"), null, false)],
        new TidyScanDating.PhotoVisualSignals(false, null, 1.5, null, null, Array.Empty<KeywordReading>()),
        2026,
        cal,
        new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(),
        new TidyScanDating.SocialPriors(new(), new()));
    Require(babyInf.SuggestedYear == 2024 && babyInf.SuggestedMonth == 8,
        $"Baby born Feb 2024 looking ~6 mo must suggest Aug 2024; got {babyInf.SuggestedYear}-{babyInf.SuggestedMonth}.");
    Require(babyInf.DefaultAge is { Unit: "months", Value: 6 },
        $"Sub-year PickDefaultAge must seed 6 months from age_est*12; got {babyInf.DefaultAge}.");
    Require(babyInf.ClueSummary == "Nora looks ~6 mo (±3 mo) → Aug 2024",
        $"Unexpected sub-year clueSummary: '{babyInf.ClueSummary}'.");

    // 2b. Fallback SigLIP 2 v3 band-midpoint AgeEst (0.50) must NEVER trigger Tier 2 sub-year month precision or ~6 mo clues.
    var fallbackBabyReading = babyReading with { AgeModel = "siglip2-base-patch16-224/v3" };
    var fallbackBabyInf = TidyScanDating.InferPhoto(
        "item_baby_fb",
        [fallbackBabyReading],
        [new TidyScanDating.PhotoLifespanPerson("item_baby_fb", "p_nora", "Nora Holm", LifeDate.Parse("2024-02-10"), null, false)],
        new TidyScanDating.PhotoVisualSignals(false, null, 1.5, null, null, Array.Empty<KeywordReading>()),
        2026,
        cal,
        new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(),
        new TidyScanDating.SocialPriors(new(), new()));
    Require(fallbackBabyInf.SuggestedMonth is null && fallbackBabyInf.SuggestedPrecision == "about",
        $"Fallback SigLIP 2 v3 must not emit infant month precision; got {fallbackBabyInf.SuggestedPrecision} month={fallbackBabyInf.SuggestedMonth}.");
    Require(fallbackBabyInf.SupportingReadings.All(r => r.AgeEst is null && r.AgeSd is null),
        "Fallback SigLIP 2 v3 supporting readings must not carry continuous Tier 2 AgeEst/AgeSd.");
    Require(fallbackBabyInf.ClueSummary is null || !fallbackBabyInf.ClueSummary.Contains("~6 mo", StringComparison.Ordinal),
        $"Fallback SigLIP 2 v3 clue summary must not claim '~6 mo'; got '{fallbackBabyInf.ClueSummary}'.");

    var childReading = new TidyScanDating.PhotoFaceReading(
        "item_child", "f_child", "p_tjalve", "Tjalve", LifeDate.Parse("1985"), null,
        "child", 0.95, 160, 180, 0.05, "none", 0.95, "read", null,
        AgeEst: 5.0f, AgeSd: 1.0f, AgeProbs: BandProbs(("3-5", 0.85f), ("6-9", 0.15f)), AgeModel: tier2Model);
    var childInf = TidyScanDating.InferPhoto(
        "item_child",
        [childReading],
        [new TidyScanDating.PhotoLifespanPerson("item_child", "p_tjalve", "Tjalve", LifeDate.Parse("1985"), null, false)],
        new TidyScanDating.PhotoVisualSignals(false, null, 1.5, null, null, Array.Empty<KeywordReading>()),
        2026,
        cal,
        new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(),
        new TidyScanDating.SocialPriors(new(), new()));
    Require(childInf.SuggestedYear == 1990 && childInf.ClueSummary == "Tjalve looks ~5 yrs (±1 yr) → Roughly 1990",
        $"Unexpected child clueSummary: year={childInf.SuggestedYear}, summary='{childInf.ClueSummary}'.");

    // 3. NameCandidates soft tie-breaker (+0.03 match / -0.08 mismatch, never hard-excludes) + AutomaticFaceNaming extreme generational veto.
    var testPeople = new PeopleTestLibrary();
    var parentId = testPeople.AddPerson(born: "1955");
    var childId = testPeople.AddPerson(born: "1985");
    var sharedAxis = testPeople.NewAxis();
    var parentRefs = new List<int>();
    var childRefs = new List<int>();
    for (var i = 0; i < AutomaticFaceNaming.MinimumReferenceFaces; i++)
    {
      var pi = testPeople.AddItem(new DateTime(2015, 6, 1).AddDays(i));
      parentRefs.Add(testPeople.AddFace(pi, testPeople.Toward(sharedAxis, Math.Sqrt(0.92))));
      var ci = testPeople.AddItem(new DateTime(2015, 7, 1).AddDays(i));
      childRefs.Add(testPeople.AddFace(ci, testPeople.Toward(sharedAxis, Math.Sqrt(0.92))));
    }

    // Photo taken in 2020: parent is 65, child is 35; face looks ~34 (±2.0) -> matches child, extreme contradiction for parent (|65-34|=31 >= 18, z=15.5 >= 4).
    var camItem = testPeople.AddItem(new DateTime(2020, 6, 15), surface: CaptureSurface.None);
    var camFace = testPeople.AddFace(camItem, testPeople.Toward(sharedAxis, Math.Sqrt(0.94)));
    var printItem = testPeople.AddItem(new DateTime(2020, 6, 15), surface: CaptureSurface.Print);
    var printFace = testPeople.AddFace(printItem, testPeople.Toward(sharedAxis, Math.Sqrt(0.94)));

    var session = testPeople.Build(intents =>
    {
      intents.AutomaticNaming = false;
      foreach (var rf in parentRefs) intents.SetAnswer(rf, FaceAnswer.Person, parentId);
      foreach (var rf in childRefs) intents.SetAnswer(rf, FaceAnswer.Person, childId);
    });
    // Inject Tier 2 ages onto a session built directly with age arrays to test NameCandidates + AutomaticFaceNaming deterministically.
    var faceCount = session.Faces.Count;
    var ageEstArr = new float[faceCount];
    var ageSdArr = new float[faceCount];
    var tier2Arr = new bool[faceCount];
    Array.Fill(ageEstArr, float.NaN);
    Array.Fill(ageSdArr, float.NaN);
    ageEstArr[camFace] = 34.0f; ageSdArr[camFace] = 2.0f; tier2Arr[camFace] = true;
    ageEstArr[printFace] = 34.0f; ageSdArr[printFace] = 2.0f; tier2Arr[printFace] = true;

    var facesWithAge = new FaceLearningFaces(
        session.Faces.Embeddings, session.Faces.Item, session.Faces.Px, session.Faces.Score, session.Faces.Sharpness, session.Faces.Yaw,
        session.Faces.Boxes, session.Faces.Set, ageEstArr, ageSdArr, tier2Arr);
    var ageSession = new FaceLearningSession(facesWithAge, session.Neighbours, session.Items, session.Persons, session.Names, session.Intents, session.Calibration);
    ageSession.Learn();

    var ctx = new NameCandidateContext(new RelationshipGraph([]), new PeopleTimeIndex(ageSession.Items));
    var cands = NameCandidates.For(ageSession, [camFace], ctx);
    var candChild = cands.Single(c => c.Person == childId);
    var candParent = cands.Single(c => c.Person == parentId);
    Require(candChild.Score > candParent.Score + 0.09f,
        $"NameCandidates must boost matching-age candidate (+0.03) and penalize mismatched (-0.08) without hard-excluding; child={candChild.Score:F3}, parent={candParent.Score:F3}.");

    // Unreliable capture time (e.g. filesystem mtime) must NOT shift NameCandidates scores via Tier 2 tie-breaker.
    var unreliableCandItems = ageSession.Items.ToArray();
    unreliableCandItems[camItem] = unreliableCandItems[camItem] with { ReliableCaptureTime = false };
    var unreliableCandSession = new FaceLearningSession(facesWithAge, session.Neighbours, unreliableCandItems, session.Persons, session.Names, session.Intents, session.Calibration);
    unreliableCandSession.Learn();
    var unreliableCands = NameCandidates.For(unreliableCandSession, [camFace], new NameCandidateContext(new RelationshipGraph([]), new PeopleTimeIndex(unreliableCandSession.Items)));
    var uChild = unreliableCands.Single(c => c.Person == childId);
    var uParent = unreliableCands.Single(c => c.Person == parentId);
    Require(Math.Abs(uChild.Score - uParent.Score) < 0.01f,
        $"NameCandidates must skip Tier 2 age tie-breaker when ReliableCaptureTime is false; child={uChild.Score:F3}, parent={uParent.Score:F3}.");

    // Veto test: build single-person session where ONLY parent exists -> AutomaticFaceNaming vetoes camFace (extreme 31y contradiction) but allows printFace!
    var vetoLib = new PeopleTestLibrary();
    var vetoParent = vetoLib.AddPerson(born: "1955");
    var vetoAxis = vetoLib.NewAxis();
    var vetoRefs = new List<int>();
    for (var i = 0; i < AutomaticFaceNaming.MinimumReferenceFaces; i++)
    {
      var ri = vetoLib.AddItem(new DateTime(2015, 6, 1).AddDays(i));
      vetoRefs.Add(vetoLib.AddFace(ri, vetoLib.Toward(vetoAxis, Math.Sqrt(0.95))));
    }

    var vetoCamItem = vetoLib.AddItem(new DateTime(2020, 6, 15), surface: CaptureSurface.None);
    var vetoCamFace = vetoLib.AddFace(vetoCamItem, vetoLib.Toward(vetoAxis, Math.Sqrt(0.95)));
    var vetoPrintItem = vetoLib.AddItem(new DateTime(2020, 6, 15), surface: CaptureSurface.Print);
    var vetoPrintFace = vetoLib.AddFace(vetoPrintItem, vetoLib.Toward(vetoAxis, Math.Sqrt(0.95)));
    var vetoBase = vetoLib.Build(intents =>
    {
      intents.AutomaticNaming = false;
      foreach (var rf in vetoRefs) intents.SetAnswer(rf, FaceAnswer.Person, vetoParent);
    });
    var vEst = new float[vetoBase.Faces.Count];
    var vSd = new float[vetoBase.Faces.Count];
    var vT2 = new bool[vetoBase.Faces.Count];
    Array.Fill(vEst, float.NaN);
    Array.Fill(vSd, float.NaN);
    vEst[vetoCamFace] = 34.0f; vSd[vetoCamFace] = 2.0f; vT2[vetoCamFace] = true;
    vEst[vetoPrintFace] = 34.0f; vSd[vetoPrintFace] = 2.0f; vT2[vetoPrintFace] = true;
    var vetoItems = vetoBase.Items.ToArray();
    var vetoFaces = new FaceLearningFaces(
        vetoBase.Faces.Embeddings, vetoBase.Faces.Item, vetoBase.Faces.Px, vetoBase.Faces.Score, vetoBase.Faces.Sharpness, vetoBase.Faces.Yaw,
        vetoBase.Faces.Boxes, vetoBase.Faces.Set, vEst, vSd, vT2);
    var vetoSession = new FaceLearningSession(vetoFaces, vetoBase.Neighbours, vetoItems, vetoBase.Persons, vetoBase.Names, vetoBase.Intents, vetoBase.Calibration);
    vetoSession.Learn();
    var autoVeto = AutomaticFaceNaming.Run(vetoSession, pass: 1);
    Require(!autoVeto.ContainsKey(vetoCamFace), "AutomaticFaceNaming must veto extreme 31-yr generational contradiction on reliably dated camera photo.");
    Require(autoVeto.ContainsKey(vetoPrintFace), "AutomaticFaceNaming must NOT veto photographed print (CaptureSurface.Print).");

    // Unreliable timestamp (ReliableCaptureTime=false) must also bypass the veto.
    var unreliableItems = vetoItems.ToArray();
    unreliableItems[vetoCamItem] = unreliableItems[vetoCamItem] with { ReliableCaptureTime = false };
    var unreliableSession = new FaceLearningSession(vetoFaces, vetoBase.Neighbours, unreliableItems, vetoBase.Persons, vetoBase.Names, vetoBase.Intents, vetoBase.Calibration);
    unreliableSession.Learn();
    Require(AutomaticFaceNaming.Run(unreliableSession, pass: 1).ContainsKey(vetoCamFace),
        "AutomaticFaceNaming must NOT veto when ReliableCaptureTime is false (e.g. filesystem mtime).");

    // 4. ResolutionQueryService candidate age cross-check (Matches / Disagrees / Before birth / After death).
    var noraCheckPerson = new ResolutionQueryService.ItemNamedAgePerson("p_nora", "Nora Holm", LifeDate.Parse("1978-03-14"), null, 5.0, 1.0);
    var grandpaCheckPerson = new ResolutionQueryService.ItemNamedAgePerson("p_olav", "Olav", LifeDate.Parse("1918"), LifeDate.Parse("1991-09-02"), 65.0, 4.0);
    var matchCheck = ResolutionQueryService.EvaluateCandidateAgeCheck("1983-06-15T12:00:00", [noraCheckPerson]);
    Require(matchCheck is { Status: "matches", Label: "Matches Nora's age (~5 yrs)" }, $"Unexpected match ageCheck: {matchCheck}");
    var wrongAgeCheck = ResolutionQueryService.EvaluateCandidateAgeCheck("2026-06-15T12:00:00", [noraCheckPerson]);
    Require(wrongAgeCheck is { Status: "disagrees" } && wrongAgeCheck.Label.Contains("Disagrees with Nora's age (looks ~5, would be 48)", StringComparison.Ordinal),
        $"Unexpected disagree ageCheck: {wrongAgeCheck}");
    var beforeBirthCheck = ResolutionQueryService.EvaluateCandidateAgeCheck("1970-06-15T12:00:00", [noraCheckPerson]);
    Require(beforeBirthCheck is { Status: "disagrees", Label: "Before Nora was born" }, $"Unexpected before-birth ageCheck: {beforeBirthCheck}");
    var afterDeathCheck = ResolutionQueryService.EvaluateCandidateAgeCheck("2005-06-15T12:00:00", [grandpaCheckPerson]);
    Require(afterDeathCheck is { Status: "disagrees", Label: "After Olav died" }, $"Unexpected after-death ageCheck: {afterDeathCheck}");

    // 5. Robust birth-year estimator (Huber IRLS resists outlier, rejects < 3 samples).
    var robustSamples = new (double ImpliedBorn, double Weight, double Sd)[]
    {
      (1978.1, 1.0 / 2.25, 1.5),
      (1977.8, 1.0 / 2.25, 1.5),
      (1978.3, 1.0 / 2.25, 1.5),
      (1977.9, 1.0 / 2.25, 1.5),
      (1940.0, 1.0 / 4.0, 2.0), // gross outlier
    };
    var estBorn = PeopleQueries.ComputeRobustBirthYear(robustSamples, 2026);
    Require(estBorn is { Year: 1978, SampleCount: 5 } && estBorn.Sd <= 4,
        $"Robust birth-year estimator should resist single outlier and land on 1978; got {estBorn}.");
    Require(PeopleQueries.ComputeRobustBirthYear(robustSamples.Take(2).ToArray(), 2026) is null,
        "Birth-year estimator must require at least 3 dated Tier 2 faces.");

    // 6. Life stages unified rule & multi-person exact person+lifeStage scope query.
    Require(FaceLifeStages.ResolveStage(1983.5, LifeDate.Parse("1978"), 25.0, "adult") == "child",
        "Dated photo + known born must take precedence over face age_est.");
    Require(FaceLifeStages.ResolveStage(null, LifeDate.Parse("1978"), 0.5, "baby") == "baby",
        "Undated photo must fall back to face age_est.");
    Require(FaceLifeStages.ResolveStage(null, null, null, "adult") == "young_adult",
        "Coarse adult age class must map cleanly into young_adult [18, 35).");
    Require(FaceLifeStages.ResolveStage(null, null, null, "middle") == "adult",
        "Coarse middle age class must map cleanly into adult [35, 65).");
    Require(FaceLifeStages.ResolveStage(null, null, null, "senior") == "senior"
        && FaceLifeStages.LabelOf("senior") == "65+",
        "Senior stage key stays 'senior' with display label '65+'.");
  }

  private static void OverlayFacesExposeNamedAndUnnamedBoxesWithAgesAndExcludeHiddenOrIgnored()
  {
    using var library = new TidyTestLibrary();
    AddScan(library, "overlay_1", "2013-06-29T10:00:00", "Epson", "Epson Perfection V600");

    ThumbnailTestSupport.Execute(library.Path, $"""
        UPDATE minnex_items SET aspect_ratio = 1.3333 WHERE id = 'minnex_item_overlay_1';

        INSERT INTO file_copy_intent (file_copy_id, quarter_turns, turn_change_id)
        SELECT r.file_copy_id, 1, 'chg_turn_1'
        FROM minnex_items AS m
        JOIN file_copy_revisions AS r ON r.id = m.shown_revision_id
        WHERE m.id = 'minnex_item_overlay_1';

        INSERT INTO persons (id, name, born, hidden, state, created_by, created_at, updated_at)
        VALUES
          ('p_ingrid', 'Ingrid Solberg', '1953-04-12', 0, 'active', 'user', '{Now}', '{Now}'),
          ('p_henrik', 'Henrik Solberg', '1957-09-18', 0, 'active', 'user', '{Now}', '{Now}'),
          ('p_hidden', 'Hidden Relative', '1940-01-01', 1, 'active', 'user', '{Now}', '{Now}');

        -- Named left face (Ingrid), plus transitive bridging copies (f_ingrid_1 overlaps f_ingrid_bridge, f_ingrid_bridge overlaps f_ingrid_far, f_ingrid_1 does not overlap f_ingrid_far directly).
        INSERT INTO faces (id, minnex_item_id, detection_source, state, kind, box_x, box_y, box_w, box_h, px, score, sharpness, yaw, detector_model, created_at, updated_at)
        VALUES
          ('f_ingrid_1', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.30, 0.48, 0.14, 0.20, 140, 0.99, 170, 0.05, 'scrfd', '{Now}', '{Now}'),
          ('f_ingrid_far', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.37, 0.48, 0.14, 0.20, 115, 0.94, 145, 0.07, 'scrfd', '{Now}', '{Now}'),
          ('f_ingrid_bridge', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.335, 0.48, 0.14, 0.20, 120, 0.96, 150, 0.06, 'scrfd', '{Now}', '{Now}'),
          ('f_henrik', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.61, 0.53, 0.12, 0.19, 110, 0.98, 165, 0.04, 'scrfd', '{Now}', '{Now}'),
          ('f_unknown', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.74, 0.29, 0.14, 0.22, 135, 0.97, 160, 0.08, 'scrfd', '{Now}', '{Now}'),
          ('f_tiny', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.12, 0.15, 0.03, 0.04, 20, 0.80, 90, 0.10, 'scrfd', '{Now}', '{Now}'),
          ('f_notface', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.88, 0.70, 0.10, 0.12, 95, 0.88, 110, 0.10, 'scrfd', '{Now}', '{Now}'),
          ('f_ignored', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.90, 0.25, 0.10, 0.12, 95, 0.88, 110, 0.10, 'scrfd', '{Now}', '{Now}'),
          ('f_hidden', 'minnex_item_overlay_1', 'auto', 'current', 'person', 0.20, 0.20, 0.11, 0.16, 125, 0.95, 140, 0.05, 'scrfd', '{Now}', '{Now}');

        INSERT INTO face_people (face_id, owner_person_id, owner_by, updated_at)
        VALUES
          ('f_ingrid_1', 'p_ingrid', 'user', '{Now}'),
          ('f_henrik', 'p_henrik', 'user', '{Now}'),
          ('f_hidden', 'p_hidden', 'user', '{Now}');

        INSERT INTO face_answers (face_id, answer, change_id)
        VALUES
          ('f_notface', 'not_a_face', 'chg_nf'),
          ('f_ignored', 'set_aside', 'chg_sa');

        INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, age_est, age_sd, eyewear, eyewear_p, read_at)
        VALUES
          ('f_ingrid_1', 'minnex-face-age-head-v2', 'happy', 0.9, 'child', 0.92, 5.1, 1.1, 'none', 0.95, '{Now}'),
          ('f_henrik', 'minnex-face-age-head-v2', 'neutral', 0.9, 'baby', 0.94, 0.75, 0.25, 'none', 0.95, '{Now}'),
          ('f_unknown', 'minnex-face-age-head-v2', 'happy', 0.9, 'young_adult', 0.90, 34.2, 3.1, 'none', 0.95, '{Now}'),
          ('f_hidden', 'minnex-face-age-head-v2', 'neutral', 0.9, 'young_adult', 0.90, 18.0, 2.0, 'none', 0.95, '{Now}');
        """);

    // 1. /api/app/tidy/scans returns aspectRatio and persisted quarterTurns.
    var sessions = library.Scans.Sessions("undated", 0, 20);
    var photo = sessions["sessions"]![0]!["photos"]![0]!.AsObject();
    Require(Math.Abs(photo["aspectRatio"]!.GetValue<double>() - 1.3333) < 0.001,
        $"Expected aspectRatio 1.3333 on /tidy/scans photo; got {photo.ToJsonString()}.");
    Require(photo["quarterTurns"]!.GetValue<int>() == 1,
        $"Expected quarterTurns 1 on /tidy/scans photo; got {photo.ToJsonString()}.");

    // 2. /api/app/tidy/scan-hints returns normalized boxes + ageEst/ageSd for named + unnamed faces, deduplicated and filtered.
    var hints = library.Scans.Hints("minnex_item_overlay_1")!;
    var clue = hints["photoClues"]![0]!.AsObject();
    var faces = clue["faces"]!.AsArray();
    Require(faces.Count == 3,
        $"Expected exactly 3 visible deduplicated faces (Ingrid, Henrik, Unknown); got {faces.Count}: {faces.ToJsonString()}.");

    // Left-to-right order by box X: Ingrid (0.33), Henrik (0.61), Unknown (0.74).
    var ingrid = faces[0]!.AsObject();
    Require(ingrid["faceId"]!.GetValue<string>() == "f_ingrid_1"
        && ingrid["personId"]!.GetValue<string>() == "p_ingrid"
        && ingrid["name"]!.GetValue<string>() == "Ingrid Solberg"
        && ingrid["born"]!.GetValue<string>() == "1953-04-12"
        && Math.Abs(ingrid["ageEst"]!.GetValue<double>() - 5.1) < 0.05
        && Math.Abs(ingrid["ageSd"]!.GetValue<double>() - 1.1) < 0.05
        && ingrid["ageTier2"]!.GetValue<bool>(),
        $"Ingrid overlay face mismatch: {ingrid.ToJsonString()}.");
    var ingridCopies = ingrid["copies"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    Require(ingridCopies.Length == 3 && ingridCopies.Contains("f_ingrid_1") && ingridCopies.Contains("f_ingrid_bridge") && ingridCopies.Contains("f_ingrid_far"),
        $"Transitively overlapping copies must fold into Ingrid copies[]; got {ingrid["copies"]!.ToJsonString()}.");
    var ingridBox = ingrid["box"]!.AsArray().Select(n => n!.GetValue<double>()).ToArray();
    Require(ingridBox.Length == 4 && Math.Abs(ingridBox[0] - 0.30) < 0.001 && Math.Abs(ingridBox[3] - 0.20) < 0.001,
        $"Normalized box mismatch: {ingrid["box"]!.ToJsonString()}.");

    var henrik = faces[1]!.AsObject();
    Require(henrik["personId"]!.GetValue<string>() == "p_henrik"
        && Math.Abs(henrik["ageEst"]!.GetValue<double>() - 0.75) < 0.05
        && Math.Abs(henrik["ageSd"]!.GetValue<double>() - 0.25) < 0.05,
        $"Henrik infant overlay face mismatch: {henrik.ToJsonString()}.");

    var unknown = faces[2]!.AsObject();
    Require(unknown["faceId"]!.GetValue<string>() == "f_unknown"
        && unknown["personId"] is null
        && unknown["name"] is null
        && Math.Abs(unknown["ageEst"]!.GetValue<double>() - 34.2) < 0.05
        && Math.Abs(unknown["ageSd"]!.GetValue<double>() - 3.1) < 0.05
        && unknown["ageTier2"]!.GetValue<bool>(),
        $"Unnamed face must expose box + continuous ageEst/ageSd; got {unknown.ToJsonString()}.");

    // Negative guarantees: hidden person, tiny unnamed (<32px), not_a_face, and set_aside faces must never leak.
    var returnedIds = faces.Select(f => f!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(!returnedIds.Contains("f_hidden") && !returnedIds.Contains("f_tiny") && !returnedIds.Contains("f_notface") && !returnedIds.Contains("f_ignored"),
        $"Hidden, tiny, not_a_face, and set_aside faces must be excluded; got {string.Join(", ", returnedIds)}.");
    Require(clue["supportingReadings"]!.AsArray().Count >= 2,
        $"Supporting readings should be exposed for modal clue banners; got {clue.ToJsonString()}.");
  }

  private static void EligibleDatedPhotoWhereExcludesNonPhotoContentTypeNonCameraProvenanceAndPostMortem()
  {
    using var library = new TidyTestLibrary();
    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, died, state, created_by, created_at, updated_at)
        VALUES
          ('p_bram', 'Bram Lind', '1948-06-10', '2014-05-15', 'active', 'user', '{Now}', '{Now}'),
          ('p_clara', 'Clara Lind', '1972-08-10', NULL, 'active', 'user', '{Now}', '{Now}');
        """);

    var emb = MakeAxisEmbedding(11);

    // 1. Non-photo content_type values with surface_kind = NULL MUST be excluded.
    var nonPhotoTypes = new[] { "print", "slide", "screenshot", "artwork", "document", "meme" };
    for (var i = 0; i < nonPhotoTypes.Length; i++)
    {
      var key = $"nonphoto_{nonPhotoTypes[i]}";
      library.Item(key, "2010-06-15T10:00:00", "datetime", "exif");
      AddCameraProfile(library.Path, $"minnex_item_{key}");
      AddImageReading(library.Path, $"minnex_item_{key}", contentType: nonPhotoTypes[i], surfaceKind: null);
      AddFace(library.Path, $"f_{key}", $"minnex_item_{key}", "p_bram", "middle", 0.90, embedding: emb);
    }

    // 2. EXIF-less non-camera origins ('none', 'screenshot', 'social') and missing capture_profiles MUST be excluded without user time intent.
    foreach (var origin in new[] { "none", "screenshot", "social" })
    {
      var key = $"origin_{origin}";
      library.Item(key, "2010-06-15T10:00:00", "datetime", "exif");
      AddCaptureProfile(library.Path, $"minnex_item_{key}", originKind: origin, sourceKind: origin);
      AddFace(library.Path, $"f_{key}", $"minnex_item_{key}", "p_bram", "middle", 0.90, embedding: emb);
    }

    library.Item("no_profile", "2010-06-15T10:00:00", "datetime", "exif");
    AddFace(library.Path, "f_no_profile", "minnex_item_no_profile", "p_bram", "middle", 0.90, embedding: emb);

    // 3. Post-mortem camera photos of prints (2015-2024 after Bram died in May 2014) & pre-birth photo (Jun 1971 before Clara born Aug 1972) MUST be excluded
    //    BEFORE SQL LIMIT 240/250 so valid pre-death references still survive!
    using (var bulkConn = PipelineSqlite.OpenReadWrite(library.Path))
    using (var tx = bulkConn.BeginTransaction())
    using (var cmd = bulkConn.CreateCommand())
    {
      cmd.Transaction = tx;
      cmd.CommandText = $"INSERT OR IGNORE INTO source_folders (id, name, root_name, ignores_case, created_at) VALUES ('sf_pm_bulk', 'PmBulk', 'PmBulk', 1, '{Now}');";
      cmd.ExecuteNonQuery();
      for (var p = 0; p < 255; p++)
      {
        var id = $"minnex_item_aa_pm_{p:000}";
        var copyId = $"fc_pm_{p:000}";
        var rev = $"rev_pm_{p:000}";
        var faceId = $"face_pm_{p:000}";
        cmd.CommandText = $$"""
            INSERT INTO minnex_items (id, state, canonical_file_copy_id, shown_revision_id, captured_at, captured_at_precision, display_name, created_at, updated_at)
            VALUES ('{{id}}', 'active', '{{copyId}}', '{{rev}}', '2015-12-10T10:00:00', 'datetime', 'pm_{{p:000}}.jpg', '{{Now}}', '{{Now}}');
            INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
            VALUES ('{{copyId}}', 'sf_pm_bulk', 'pm_{{p:000}}.jpg', '', 'pm_{{p:000}}.jpg', 'jpg', '{{id}}', 'present', 1000, 1, '{{rev}}', '{{Now}}', '{{Now}}');
            INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
            VALUES ('{{rev}}', '{{copyId}}', 1, 'active', 1000, 1, '{{Now}}');
            INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
            VALUES ('{{rev}}', 1, 1, 'jpg', 'photo', 0, 'camera', NULL, 1, 'Canon EOS', 'camera', jsonb('{}'), jsonb('{}'), '{{Now}}');
            INSERT INTO faces (id, minnex_item_id, detection_source, state, kind, box_x, box_y, box_w, box_h, px, score, sharpness, yaw, detector_model, created_at, updated_at)
            VALUES ('{{faceId}}', '{{id}}', 'auto', 'current', 'person', 0.5, 0.5, 0.2, 0.2, 160, 0.98, 80, 0.1, 'scrfd', '{{Now}}', '{{Now}}');
            INSERT INTO face_people (face_id, owner_person_id, owner_by, updated_at) VALUES ('{{faceId}}', 'p_bram', 'user', '{{Now}}');
            INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, eyewear, eyewear_p, age_est, age_sd, read_at)
            VALUES ('{{faceId}}', 'minnex-face-age-vision-v2/v3', 'neutral', 0.8, 'middle', 0.90, 'none', 0.9, 62.0, 3.5, '{{Now}}');
            INSERT INTO face_embeddings (face_ordinal, model, vector)
            SELECT ordinal, 'auraface-glintr100', $vec FROM faces WHERE id = '{{faceId}}';
            INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('{{id}}', 'p_bram', 1);
            """;
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$vec", emb);
        cmd.ExecuteNonQuery();
      }

      tx.Commit();
    }

    // Also tag Clara on a few of Bram's post-mortem photos so the pair co-appearance filter is exercised directly
    // without filling living Clara's 250-item window with 255 valid-for-Clara 2015 items.
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT OR IGNORE INTO item_people (minnex_item_id, person_id, faced) VALUES
          ('minnex_item_aa_pm_000', 'p_clara', 1),
          ('minnex_item_aa_pm_001', 'p_clara', 1),
          ('minnex_item_aa_pm_002', 'p_clara', 1);
        """);

    library.Item("pre_birth", "1971-06-10T10:00:00", "datetime", "exif");
    AddCameraProfile(library.Path, "minnex_item_pre_birth");
    AddFace(library.Path, "f_pre_birth", "minnex_item_pre_birth", "p_clara", "baby", 0.90, embedding: emb);

    // Seed item_people on excluded non-photo & non-camera items too so ReadSocialPriors co-appearance filtering is verified directly.
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT OR IGNORE INTO item_people (minnex_item_id, person_id, faced) VALUES
          ('minnex_item_nonphoto_print', 'p_bram', 1), ('minnex_item_nonphoto_print', 'p_clara', 1),
          ('minnex_item_origin_none', 'p_bram', 1), ('minnex_item_origin_none', 'p_clara', 1),
          ('minnex_item_no_profile', 'p_bram', 1), ('minnex_item_no_profile', 'p_clara', 1),
          ('minnex_item_pre_birth', 'p_bram', 1), ('minnex_item_pre_birth', 'p_clara', 1);
        """);

    // 4. Genuine camera photos within lifespan (2008 and 2010) + explicit user-dated non-camera photo within lifespan MUST be included.
    library.Item("valid_camera_2008", "2008-06-15T10:00:00", "datetime", "exif");
    AddCameraProfile(library.Path, "minnex_item_valid_camera_2008");
    AddImageReading(library.Path, "minnex_item_valid_camera_2008", contentType: "photo", surfaceKind: null);
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
          ('minnex_item_valid_camera_2008', 'p_bram', 1), ('minnex_item_valid_camera_2008', 'p_clara', 1);
        """);

    library.Item("valid_camera", "2010-06-15T10:00:00", "datetime", "exif");
    AddCameraProfile(library.Path, "minnex_item_valid_camera");
    AddImageReading(library.Path, "minnex_item_valid_camera", contentType: "photo", surfaceKind: null);
    AddFace(library.Path, "f_valid_camera", "minnex_item_valid_camera", "p_bram", "middle", 0.90, embedding: emb);
    ThumbnailTestSupport.Execute(library.Path, """
        UPDATE face_attributes SET model = 'minnex-face-age-vision-v2/v3', age_est = 62.0, age_sd = 3.5 WHERE face_id = 'f_valid_camera';
        """);
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
          ('minnex_item_valid_camera', 'p_bram', 1), ('minnex_item_valid_camera', 'p_clara', 1);
        """);

    library.Item("valid_user_dated", "2020-01-01T10:00:00", "datetime", "exif");
    AddCaptureProfile(library.Path, "minnex_item_valid_user_dated", originKind: "none", sourceKind: "none");
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO item_capture_time_intent (minnex_item_id, kind, precision, year, how, change_id)
        VALUES ('minnex_item_valid_user_dated', 'rough', 'year', 1985, 'by_hand', 'chg_user_1985');
        """);
    AddFace(library.Path, "f_valid_user_dated", "minnex_item_valid_user_dated", "p_clara", "child", 0.90, embedding: emb);

    using var conn = PipelineSqlite.OpenRead(library.Path);
    var calibration = EmpiricalAgeCalibration.Build(conn);
    Require(calibration.SampleCount == 2,
        $"Only the valid camera photo and user-dated photo within lifespan may enter calibration; got {calibration.SampleCount}.");

    var refs = FaceChronologicalKnn.ReadDatedReferences(conn, new[] { "p_bram", "p_clara" });
    var bramRefs = refs.GetValueOrDefault("p_bram") ?? new List<FaceChronologicalKnn.DatedReferenceFace>();
    var claraRefs = refs.GetValueOrDefault("p_clara") ?? new List<FaceChronologicalKnn.DatedReferenceFace>();
    Require(bramRefs.Count == 1 && bramRefs[0].MinnexItemId == "minnex_item_valid_camera",
        $"Bram must retain only the valid pre-death camera photo even after 255 post-mortem rows (got {string.Join(", ", bramRefs.Select(r => r.MinnexItemId))}).");
    Require(claraRefs.Count == 1 && claraRefs[0].MinnexItemId == "minnex_item_valid_user_dated",
        $"Clara must retain only the valid post-birth user-dated photo (got {string.Join(", ", claraRefs.Select(r => r.MinnexItemId))}).");

    var social = TidyScanDating.ReadSocialPriors(conn, new[] { "p_bram", "p_clara" }, CancellationToken.None);
    Require(social.CoAppearances.TryGetValue(("p_bram", "p_clara"), out var pairSpan)
        && pairSpan.MinYear == 2008 && pairSpan.MaxYear == 2010 && pairSpan.Count == 2,
        $"Co-appearances must exclude prints, EXIF-less items, pre-birth rows, and 255 post-mortem rows before LIMIT, leaving only 2008-2010 (count=2); got {pairSpan}.");

    using (var birthCmd = conn.CreateCommand())
    {
      birthCmd.CommandText = PeopleQueries.EstimateBirthYearSql(hasTimeIntent: true, hasReadings: true, hasProfiles: true, hasScanIntent: true, hasScanRejections: true);
      birthCmd.Parameters.AddWithValue("$personId", "p_bram");
      var birthItems = new List<string>();
      using var birthReader = birthCmd.ExecuteReader();
      while (birthReader.Read())
      {
        birthItems.Add(birthReader.GetString(0));
      }

      Require(birthItems.Count == 1 && birthItems[0] == "minnex_item_valid_camera",
          $"EstimateBirthYearSql must exclude all 255 post-mortem rows before LIMIT, retaining only valid pre-death photo (got {string.Join(", ", birthItems)}).");
    }

    // 5. Exercise end-to-end C# PeopleQueries.Get -> EstimateBirthYear exact ±0.25yr died bound:
    //    3 pre-death 2010 photos (age_est=62 -> born 1948) plus 5 post-mortem Sep 2014 photos (4 months after May 2014 death:
    //    inside SQL's conservative 4-month pre-LIMIT window, but outside C#'s exact died+0.25yr bound!).
    ThumbnailTestSupport.Execute(library.Path, $"""
        INSERT INTO persons (id, name, born, died, state, created_by, created_at, updated_at)
        VALUES ('p_dead_noborn', 'Henrik Sol', NULL, '2014-05-15', 'active', 'user', '{Now}', '{Now}');
        """);
    for (var i = 0; i < 3; i++)
    {
      var key = $"est_valid_{i}";
      library.Item(key, $"2010-06-0{i + 1}T10:00:00", "datetime", "exif");
      AddCameraProfile(library.Path, $"minnex_item_{key}");
      AddFace(library.Path, $"f_{key}", $"minnex_item_{key}", "p_dead_noborn", "middle", 0.90, embedding: emb);
      ThumbnailTestSupport.Execute(library.Path, $"""
          UPDATE face_attributes SET model = 'minnex-face-age-vision-v2/v3', age_est = 62.0, age_sd = 3.0 WHERE face_id = 'f_{key}';
          """);
    }

    for (var i = 0; i < 5; i++)
    {
      var key = $"est_pm4m_{i}";
      library.Item(key, $"2014-09-1{i + 1}T10:00:00", "datetime", "exif");
      AddCameraProfile(library.Path, $"minnex_item_{key}");
      AddFace(library.Path, $"f_{key}", $"minnex_item_{key}", "p_dead_noborn", "adult", 0.90, embedding: emb);
      ThumbnailTestSupport.Execute(library.Path, $"""
          UPDATE face_attributes SET model = 'minnex-face-age-vision-v2/v3', age_est = 25.0, age_sd = 2.0 WHERE face_id = 'f_{key}';
          """);
    }

    using var peopleService = new PeopleService(library.Path, new RecordingChangeSink(), startWorker: false);
    var peopleQueries = new PeopleQueries(library.Path, peopleService);
    var personCard = peopleQueries.Get("p_dead_noborn");
    var estBorn = personCard?["estimatedBorn"]?.AsObject();
    Require(estBorn is not null
        && estBorn["year"]!.GetValue<int>() == 1948
        && estBorn["sampleCount"]!.GetValue<int>() == 3,
        $"PeopleQueries.EstimateBirthYear must reject Sep 2014 post-mortem captures via C# IsWithinLifespan(±0.25yr), keeping only the 3 pre-death 2010 samples (~1948); got {estBorn?.ToJsonString() ?? "null"}.");
  }

  private static void Tier2DirectGaussianIgnoresLibraryDemographicHistogramsAndBabyPrintOutliers()
  {
    var tier2Vision = "minnex-face-age-vision-v2/v3";
    var tier2Head = "siglip2-base-patch16-224+minnex-face-age-head-v2/v3";
    var cal = new EmpiricalAgeCalibration();

    // Seed 55 real color babies (age ~0.7) PLUS 15 gross misdated baby print outliers (trueAge = 48)
    // and 10 medium outliers (trueAge = 15) — enough to warp any raw arithmetic mean by > +5 years!
    var babyProbs = BandProbs(("0-1", 0.95f), ("1-2", 0.05f));
    for (var i = 0; i < 55; i++)
    {
      cal.AddContinuousSample(0.70f, babyProbs, isBw: false, trueAge: 0.70);
    }

    for (var i = 0; i < 15; i++)
    {
      cal.AddContinuousSample(0.70f, babyProbs, isBw: false, trueAge: 48.0);
    }

    for (var i = 0; i < 10; i++)
    {
      cal.AddContinuousSample(0.70f, babyProbs, isBw: false, trueAge: 15.0);
    }

    // Seed a heavily digital-era-skewed demographic histogram for adults (reading 21..36 but true library ages 52..62).
    foreach (var (est, band, skewAge) in new[]
    {
      (21.2f, "18-24", 55.0),
      (26.6f, "25-34", 56.0),
      (31.3f, "25-34", 58.0),
      (35.9f, "35-44", 59.0),
      (60.6f, "55-64", 42.0),
    })
    {
      var probs = BandProbs((band, 0.90f));
      for (var i = 0; i < 60; i++)
      {
        cal.AddContinuousSample(est, probs, isBw: false, trueAge: skewAge);
        cal.AddContinuousSample(est, probs, isBw: true, trueAge: skewAge);
      }
    }

    // 1. Legacy Band 0 infant calibration must stay near ~0.7 yrs (zero shift from baby print outliers).
    var legacyBabyExpected = cal.ExpectedContinuousAge(0.70f, 0.59f, babyProbs, "baby", 0.95, isBw: false, ageModel: "siglip2-base-patch16-224/v2");
    Require(legacyBabyExpected < 1.5,
        $"Misdated baby print outliers must not shift Band 0 calibration away from infant age; got {legacyBabyExpected:F2}.");

    // 2. Tier 2 color & B&W readings across baby + adult ages must be pure Gaussians with zero demographic histogram warping or bias.
    foreach (var (model, isBw, ageEst, ageSd) in new[]
    {
      (tier2Vision, false, 0.70f, 0.59f),
      (tier2Vision, false, 21.2f, 3.5f),
      (tier2Vision, false, 26.6f, 3.5f),
      (tier2Vision, false, 31.3f, 3.5f),
      (tier2Vision, false, 35.9f, 4.0f),
      (tier2Vision, false, 60.6f, 4.5f),
      (tier2Head, true, 26.6f, 3.5f),
    })
    {
      var expected = cal.ExpectedContinuousAge(ageEst, ageSd, null, null, 0.95, isBw, model);
      Require(Math.Abs(expected - ageEst) < 1e-4,
          $"Tier 2 ExpectedContinuousAge must preserve {ageEst:F2} without library bias; got {expected:F2} (isBw={isBw}).");

      var curve = cal.ContinuousLikelihoodCurve(ageEst, ageSd, null, null, 0.95, isBw, model);
      var peakBin = Array.IndexOf(curve, curve.Max());
      var expectedBin = (int)Math.Round(ageEst, MidpointRounding.AwayFromZero);
      Require(Math.Abs(peakBin - expectedBin) <= 1,
          $"Tier 2 ContinuousLikelihoodCurve must peak at ~{expectedBin} without demographic histogram warping; got bin {peakBin} (isBw={isBw}).");
    }

    // 3. Outlier-robust MedianResidual on legacy adult calibration resists 30% gross B&W outliers and 30% medium color outliers
    //    (whereas raw arithmetic mean would shift B&W raw Gaussian to age 46 and color raw Gaussian to age 41.4).
    var outlierCal = new EmpiricalAgeCalibration();
    var probs35 = BandProbs(("35-44", 0.90f));
    for (var i = 0; i < 14; i++)
    {
      outlierCal.AddContinuousSample(38.0f, probs35, isBw: true, trueAge: 38.0);
      outlierCal.AddContinuousSample(38.0f, probs35, isBw: false, trueAge: 38.0);
    }

    for (var i = 0; i < 6; i++)
    {
      outlierCal.AddContinuousSample(38.0f, probs35, isBw: true, trueAge: 78.0);
      outlierCal.AddContinuousSample(38.0f, probs35, isBw: false, trueAge: 55.0); // residual +17 <= 20, passes color outlier filter
    }

    var bwCurve = outlierCal.ContinuousLikelihoodCurve(38.0f, 1.5f, null, "middle", 0.95, isBw: true, ageModel: "siglip2-base-patch16-224/v2");
    Require(bwCurve[38] > bwCurve[46] * 5.0,
        $"Median-calibrated B&W curve must keep peak at age 38 ({bwCurve[38]:F4}) far above mean-shifted age 46 ({bwCurve[46]:F4}).");
    var colorCurve = outlierCal.ContinuousLikelihoodCurve(38.0f, 1.5f, null, "middle", 0.95, isBw: false, ageModel: "siglip2-base-patch16-224/v2");
    Require(colorCurve[38] > colorCurve[41] * 2.0,
        $"Median-calibrated color curve must keep peak at age 38 ({colorCurve[38]:F4}) far above mean-shifted age 41 ({colorCurve[41]:F4}).");
  }

  private static void Tier2VintageScansSkipDigitalKnnAndCoAppearancesWhileLegacyGatingWorks()
  {
    var tier2Model = "minnex-face-age-vision-v2/v3";
    var babyBorn = LifeDate.Parse("1972-08-10");
    var parentABorn = LifeDate.Parse("1948-06-10");
    var parentADied = LifeDate.Parse("2014-05-15");
    var parentBBorn = LifeDate.Parse("1948-03-10");

    // Build skewed calibration + digital-era (2002-2024) matching face embeddings + digital CoAppearances.
    var skewedCal = new EmpiricalAgeCalibration();
    for (var i = 0; i < 80; i++)
    {
      skewedCal.AddContinuousSample(0.70f, BandProbs(("0-1", 0.95f)), isBw: false, trueAge: 48.0);
      skewedCal.AddContinuousSample(26.6f, BandProbs(("25-34", 0.90f)), isBw: false, trueAge: 58.0);
      skewedCal.AddContinuousSample(21.2f, BandProbs(("18-24", 0.90f)), isBw: false, trueAge: 55.0);
      skewedCal.AddContinuousSample(31.3f, BandProbs(("25-34", 0.90f)), isBw: false, trueAge: 60.0);
      skewedCal.AddContinuousSample(35.9f, BandProbs(("35-44", 0.90f)), isBw: false, trueAge: 62.0);
    }

    var scanVec = FaceChronologicalKnn.ToSBytes(MakeAxisEmbedding(2));
    var refVec55 = FaceChronologicalKnn.ToSBytes(MakeTiltedEmbedding(2, 3, cosine: 0.55));
    var refVec85 = FaceChronologicalKnn.ToSBytes(MakeTiltedEmbedding(2, 3, cosine: 0.85));
    var invRef55 = FaceChronologicalKnn.InverseNormOf(refVec55);
    var invRef85 = FaceChronologicalKnn.InverseNormOf(refVec85);

    var digitalRefs = new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal)
    {
      ["p_baby"] = Enumerable.Range(2002, 23).Select(y => new FaceChronologicalKnn.DatedReferenceFace("p_baby", $"dig_b_{y}", y + 0.5, refVec55, invRef55)).ToList(),
      ["p_parent_a"] = Enumerable.Range(2002, 13).Select(y => new FaceChronologicalKnn.DatedReferenceFace("p_parent_a", $"dig_a_{y}", y + 0.5, refVec55, invRef55)).ToList(),
      ["p_parent_b"] = Enumerable.Range(2002, 23).Select(y => new FaceChronologicalKnn.DatedReferenceFace("p_parent_b", $"dig_c_{y}", y + 0.5, refVec55, invRef55)).ToList(),
    };
    var digitalSocial = new TidyScanDating.SocialPriors(
        new Dictionary<(string A, string B), List<(string Kind, int Year, int Month)>>(),
        new Dictionary<(string A, string B), (int MinYear, int MaxYear, int Count)>
        {
          [("p_baby", "p_parent_a")] = (2002, 2014, 120),
          [("p_baby", "p_parent_b")] = (2002, 2024, 180),
          [("p_parent_a", "p_parent_b")] = (2002, 2014, 150),
        });
    var colorVisual = new TidyScanDating.PhotoVisualSignals(false, "warm", 1.5, null, null, Array.Empty<KeywordReading>());

    // 1. Five synthetic 1970s vintage scan cases: baby (0.70±0.59 -> Apr 1973), parent A (26.6 -> 1975),
    //    parent B young (21.2 -> 1969), parent B (31.3 -> 1979), parent B (35.9 -> 1984).
    var babyScan = TidyScanDating.InferPhoto(
        "scan_baby_73",
        [
          new TidyScanDating.PhotoFaceReading("scan_baby_73", "fb", "p_baby", "Clara", babyBorn, null, "baby", 0.95, 140, 160, 0.05, "none", 0.95, "read", scanVec, 0.70f, 0.59f, BandProbs(("0-1", 0.90f), ("1-2", 0.10f)), tier2Model),
          new TidyScanDating.PhotoFaceReading("scan_baby_73", "fa", "p_parent_a", "Bram", parentABorn, parentADied, "adult", 0.90, 140, 160, 0.05, "none", 0.95, "read", scanVec, 25.0f, 4.0f, BandProbs(("25-34", 0.85f)), tier2Model),
          new TidyScanDating.PhotoFaceReading("scan_baby_73", "fc", "p_parent_b", "Ada", parentBBorn, null, "adult", 0.90, 140, 160, 0.05, "none", 0.95, "read", scanVec, 24.8f, 4.0f, BandProbs(("25-34", 0.85f)), tier2Model),
        ],
        [
          new TidyScanDating.PhotoLifespanPerson("scan_baby_73", "p_baby", "Clara", babyBorn, null, false),
          new TidyScanDating.PhotoLifespanPerson("scan_baby_73", "p_parent_a", "Bram", parentABorn, parentADied, false),
          new TidyScanDating.PhotoLifespanPerson("scan_baby_73", "p_parent_b", "Ada", parentBBorn, null, false),
        ],
        colorVisual, 2024, skewedCal, digitalRefs, digitalSocial);
    Require(babyScan.SuggestedYear == 1973 && babyScan.SuggestedMonth == 4,
        $"1973 baby + parents scan must date to April 1973 despite digital-era k-NN/co-appearances/skewed cal; got {babyScan.SuggestedYear}-{babyScan.SuggestedMonth} ({babyScan.ClueSummary}).");

    var parentAScan = TidyScanDating.InferPhoto(
        "scan_parent_a_75",
        [new TidyScanDating.PhotoFaceReading("scan_parent_a_75", "fa2", "p_parent_a", "Bram", parentABorn, parentADied, "adult", 0.92, 140, 160, 0.05, "none", 0.95, "read", scanVec, 26.6f, 3.5f, BandProbs(("25-34", 0.85f)), tier2Model)],
        [new TidyScanDating.PhotoLifespanPerson("scan_parent_a_75", "p_parent_a", "Bram", parentABorn, parentADied, false)],
        colorVisual, 2024, skewedCal, digitalRefs, digitalSocial);
    Require(parentAScan.SuggestedYear == 1975,
        $"Parent A at 26.6 yrs (born Jun 1948) must date to 1975; got {parentAScan.SuggestedYear} ({parentAScan.ClueSummary}).");

    var parentB1969 = TidyScanDating.InferPhoto(
        "scan_parent_b_69",
        [new TidyScanDating.PhotoFaceReading("scan_parent_b_69", "fb69", "p_parent_b", "Ada", parentBBorn, null, "adult", 0.92, 140, 160, 0.05, "none", 0.95, "read", scanVec, 21.2f, 3.5f, BandProbs(("18-24", 0.85f)), tier2Model)],
        [new TidyScanDating.PhotoLifespanPerson("scan_parent_b_69", "p_parent_b", "Ada", parentBBorn, null, false)],
        colorVisual, 2024, skewedCal, digitalRefs, digitalSocial);
    Require(parentB1969.SuggestedYear == 1969,
        $"Parent B at 21.2 yrs (born Mar 1948) must date to 1969; got {parentB1969.SuggestedYear} ({parentB1969.ClueSummary}).");

    var parentB1979 = TidyScanDating.InferPhoto(
        "scan_parent_b_79",
        [new TidyScanDating.PhotoFaceReading("scan_parent_b_79", "fb79", "p_parent_b", "Ada", parentBBorn, null, "adult", 0.92, 140, 160, 0.05, "none", 0.95, "read", scanVec, 31.3f, 3.5f, BandProbs(("25-34", 0.85f)), tier2Model)],
        [new TidyScanDating.PhotoLifespanPerson("scan_parent_b_79", "p_parent_b", "Ada", parentBBorn, null, false)],
        colorVisual, 2024, skewedCal, digitalRefs, digitalSocial);
    Require(parentB1979.SuggestedYear == 1979,
        $"Parent B at 31.3 yrs (born Mar 1948) must date to 1979; got {parentB1979.SuggestedYear} ({parentB1979.ClueSummary}).");

    var parentB1984 = TidyScanDating.InferPhoto(
        "scan_parent_b_84",
        [new TidyScanDating.PhotoFaceReading("scan_parent_b_84", "fb84", "p_parent_b", "Ada", parentBBorn, null, "middle", 0.92, 140, 160, 0.05, "none", 0.95, "read", scanVec, 35.9f, 4.0f, BandProbs(("35-44", 0.85f)), tier2Model)],
        [new TidyScanDating.PhotoLifespanPerson("scan_parent_b_84", "p_parent_b", "Ada", parentBBorn, null, false)],
        colorVisual, 2024, skewedCal, digitalRefs, digitalSocial);
    Require(parentB1984.SuggestedYear == 1984,
        $"Parent B at 35.9 yrs (born Mar 1948) must date to 1984; got {parentB1984.SuggestedYear} ({parentB1984.ClueSummary}).");

    // 2. FaceChronologicalKnn.Estimate must NOT allow +3 slack past maxYear/died and must keep out-of-span years neutral.
    var postMortemOnlyRefs = new List<FaceChronologicalKnn.DatedReferenceFace>
    {
      new("p_parent_a", "pm_2015", 2015.9, refVec85, invRef85),
    };
    Require(FaceChronologicalKnn.Estimate(scanVec, "scan_x", postMortemOnlyRefs, 1948, 2014) is null,
        "FaceChronologicalKnn.Estimate must reject references dated past maxYear/died (no +3 slack).");

    var digitalOnlyEstimate = FaceChronologicalKnn.Estimate(scanVec, "scan_x", digitalRefs["p_parent_b"], 1948, 2024);
    Require(digitalOnlyEstimate is not null, "Digital-only refs should produce a KnnEstimate over their observed span.");
    Require(digitalOnlyEstimate!.ObservedMinYear == 1999 && digitalOnlyEstimate.ObservedMaxYear == 2024,
        $"Expected observed span [1999, 2024]; got [{digitalOnlyEstimate.ObservedMinYear}, {digitalOnlyEstimate.ObservedMaxYear}].");
    Require(Math.Abs(digitalOnlyEstimate.DensityForYear(1973) - digitalOnlyEstimate.NeutralDensity) < 1e-9
        && digitalOnlyEstimate.DensityForYear(1973) > 0.03,
        $"Unobserved pre-digital year 1973 must use NeutralDensity ({digitalOnlyEstimate.NeutralDensity:F4}), not 0; got {digitalOnlyEstimate.DensityForYear(1973):F4}.");

    // 3. Legacy non-Tier-2 face with born + age reading: inconsistent digital k-NN (even cos=0.85!) must be gated out, keeping 1970s year!
    var highCosDigitalRefs = new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal)
    {
      ["p_parent_b"] = Enumerable.Range(2005, 15).Select(y => new FaceChronologicalKnn.DatedReferenceFace("p_parent_b", $"hd_{y}", y + 0.5, refVec85, invRef85)).ToList(),
    };
    var legacyScan = TidyScanDating.InferPhoto(
        "scan_legacy_75",
        [new TidyScanDating.PhotoFaceReading("scan_legacy_75", "fleg", "p_parent_b", "Ada", parentBBorn, null, "adult", 0.92, 140, 160, 0.05, "none", 0.95, "read", scanVec, 27.0f, 3.5f, BandProbs(("25-34", 0.85f)), "siglip2-base-patch16-224/v2")],
        [new TidyScanDating.PhotoLifespanPerson("scan_legacy_75", "p_parent_b", "Ada", parentBBorn, null, false)],
        colorVisual, 2024, EmpiricalAgeCalibration.Empty, highCosDigitalRefs, digitalSocial);
    Require(legacyScan.SuggestedYear is >= 1973 and <= 1979,
        $"Legacy age-dated scan must gate out inconsistent 2005-2019 k-NN and digital co-appearances; got {legacyScan.SuggestedYear}.");

    // 4. Without any face-age readings, digital-era CoAppearances (2002-2024) must NOT penalize an OCR-dated 1973 photo.
    var ocrVisual = new TidyScanDating.PhotoVisualSignals(false, "warm", 1.5, null, "1973-04-12", Array.Empty<KeywordReading>());
    var noAgeOcrScan = TidyScanDating.InferPhoto(
        "scan_ocr_73",
        Array.Empty<TidyScanDating.PhotoFaceReading>(),
        [
          new TidyScanDating.PhotoLifespanPerson("scan_ocr_73", "p_baby", "Clara", babyBorn, null, false),
          new TidyScanDating.PhotoLifespanPerson("scan_ocr_73", "p_parent_b", "Ada", parentBBorn, null, false),
        ],
        ocrVisual, 2024, EmpiricalAgeCalibration.Empty, new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(), digitalSocial);
    Require(noAgeOcrScan.SuggestedYear == 1973,
        $"Digital-era CoAppearances must not penalize pre-digital OCR year 1973; got {noAgeOcrScan.SuggestedYear}.");

    // 5. Explicit user-entered person_dates (met) still refine Tier 2 scans even though digital CoAppearances are skipped.
    var metSocial = new TidyScanDating.SocialPriors(
        new Dictionary<(string A, string B), List<(string Kind, int Year, int Month)>>
        {
          [("p_parent_a", "p_parent_b")] = new() { ("met", 1974, 6) },
        },
        digitalSocial.CoAppearances);
    var metTier2Scan = TidyScanDating.InferPhoto(
        "scan_met_74",
        [
          new TidyScanDating.PhotoFaceReading("scan_met_74", "fm_a", "p_parent_a", "Bram", parentABorn, parentADied, "adult", 0.90, 140, 160, 0.05, "none", 0.95, "read", scanVec, 24.5f, 5.0f, BandProbs(("18-24", 0.50f), ("25-34", 0.50f)), tier2Model),
          new TidyScanDating.PhotoFaceReading("scan_met_74", "fm_b", "p_parent_b", "Ada", parentBBorn, null, "adult", 0.90, 140, 160, 0.05, "none", 0.95, "read", scanVec, 24.5f, 5.0f, BandProbs(("18-24", 0.50f), ("25-34", 0.50f)), tier2Model),
        ],
        [
          new TidyScanDating.PhotoLifespanPerson("scan_met_74", "p_parent_a", "Bram", parentABorn, parentADied, false),
          new TidyScanDating.PhotoLifespanPerson("scan_met_74", "p_parent_b", "Ada", parentBBorn, null, false),
        ],
        colorVisual, 2024, skewedCal, digitalRefs, metSocial);
    Require(metTier2Scan.SuggestedYear is >= 1974 and <= 1977,
        $"Explicit 'met' prior (1974) must still refine Tier 2 pair posterior without digital co-appearances dragging to 2002+; got {metTier2Scan.SuggestedYear}.");
  }

  private static void Tier2SupportingReadingsNeverEmitContradictingClues()
  {
    var tier2Model = "minnex-face-age-vision-v2/v3";
    var parentBorn = LifeDate.Parse("1948-03-10");
    var friendBorn = LifeDate.Parse("1949-01-01");

    // Ada (born 1948) has Tier-2 estimate ~36 yrs (±9 yrs) -> coarse class "middle" (36..60),
    // while an OCR imprint "2003-06-15" + matching friend (~54 ± 3 yrs) pin the photo to 2003 (Ada would be 55!).
    // |55 - 35.9| = 19.1 > 9.0 * 1.6 = 14.4 -> Ada MUST NOT appear in SupportingReadings or ClueSummary!
    var adaFace = new TidyScanDating.PhotoFaceReading(
        "scan_contradict", "f_ada", "p_ada", "Ada Holm", parentBorn, null,
        "middle", 0.88, 120, 140, 0.10, "none", 0.90, "read", null,
        AgeEst: 35.9f, AgeSd: 9.0f, AgeProbs: BandProbs(("35-44", 0.85f)), AgeModel: tier2Model);
    var friendFace = new TidyScanDating.PhotoFaceReading(
        "scan_contradict", "f_friend", "p_friend", "Sven Holm", friendBorn, null,
        "middle", 0.95, 160, 180, 0.05, "none", 0.95, "read", null,
        AgeEst: 54.0f, AgeSd: 3.0f, AgeProbs: BandProbs(("45-54", 0.70f), ("55-64", 0.30f)), AgeModel: tier2Model);

    var visual = new TidyScanDating.PhotoVisualSignals(false, "warm", 1.5, null, "2003-06-15", Array.Empty<KeywordReading>());
    var inference = TidyScanDating.InferPhoto(
        "scan_contradict",
        [adaFace, friendFace],
        [
          new TidyScanDating.PhotoLifespanPerson("scan_contradict", "p_ada", "Ada Holm", parentBorn, null, false),
          new TidyScanDating.PhotoLifespanPerson("scan_contradict", "p_friend", "Sven Holm", friendBorn, null, false),
        ],
        visual,
        2024,
        EmpiricalAgeCalibration.Empty,
        new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(),
        new TidyScanDating.SocialPriors(new(), new()));

    Require(inference.SuggestedYear == 2003, $"Expected OCR + matching face to pin 2003; got {inference.SuggestedYear}.");
    Require(inference.SupportingReadings.All(r => r.PersonId != "p_ada"),
        $"Tier 2 face looking ~36 yrs (±9 yrs) must never be emitted as supporting 2003 (age 55); got {string.Join(", ", inference.SupportingReadings.Select(r => r.Name))}.");
    Require(inference.SupportingReadings.Any(r => r.PersonId == "p_friend"),
        "Matching Tier 2 face (~54 yrs for age 54 in 2003) must still be emitted in SupportingReadings.");
    Require(inference.ClueSummary is null || !inference.ClueSummary.Contains("Ada", StringComparison.Ordinal),
        $"ClueSummary must never include contradicting Tier 2 face; got '{inference.ClueSummary}'.");
  }

  private static void AddCameraProfile(string dbPath, string itemId) =>
      AddCaptureProfile(dbPath, itemId, originKind: "camera", sourceKind: "camera");

  private static void AddCaptureProfile(string dbPath, string itemId, string originKind, string sourceKind)
  {
    ThumbnailTestSupport.Execute(dbPath, $$"""
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, '{{originKind}}', NULL, {{(originKind == "camera" ? 1 : 0)}}, '{{sourceKind}}', '{{sourceKind}}', jsonb('{}'), jsonb('{}'), '{{Now}}'
        FROM minnex_items WHERE id = '{{itemId}}';
        """);
  }

  private static void AddImageReading(string dbPath, string itemId, string contentType, string? surfaceKind)
  {
    var surfaceSql = surfaceKind is null ? "NULL" : $"'{surfaceKind}'";
    var surfaceP = surfaceKind is null ? "NULL" : "0.85";
    ThumbnailTestSupport.Execute(dbPath, $$"""
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, surface_kind, surface_p, sensitive_scores, source_revision_id, stage_version, read_at)
        SELECT id, 'siglip', 'image-vocabulary-1', 'policy-1', '{{contentType}}', 0.9, 0.5, {{surfaceSql}}, {{surfaceP}}, '{}', shown_revision_id, 1, '{{Now}}'
        FROM minnex_items WHERE id = '{{itemId}}';
        """);
  }

  private static byte[] MakeTiltedEmbedding(int axisA, int axisB, double cosine)
  {
    var bytes = new byte[FaceEmbeddingMatrix.Dimensions];
    var a = (sbyte)Math.Clamp((int)Math.Round(127.0 * cosine), -127, 127);
    var b = (sbyte)Math.Clamp((int)Math.Round(127.0 * Math.Sqrt(Math.Max(0.0, 1.0 - (cosine * cosine)))), -127, 127);
    bytes[axisA % bytes.Length] = unchecked((byte)a);
    bytes[axisB % bytes.Length] = unchecked((byte)b);
    return bytes;
  }

  private static float[] BandProbs(params (string Band, float Prob)[] entries)
  {
    var probs = new float[FaceAttributeLabels.AgeBands.Count];
    foreach (var (band, prob) in entries)
    {
      var idx = -1;
      for (var i = 0; i < FaceAttributeLabels.AgeBands.Count; i++)
      {
        if (FaceAttributeLabels.AgeBands[i].Value == band)
        {
          idx = i;
          break;
        }
      }

      Require(idx >= 0, $"Unknown band '{band}'.");
      probs[idx] = prob;
    }

    return probs;
  }

  private static void AddFaceWithContinuousAge(
      string dbPath,
      string faceId,
      string itemId,
      string personId,
      string coarseAge,
      double ageP,
      float ageEst,
      float ageSd,
      float[] ageProbs)
  {
    AddFace(dbPath, faceId, itemId, personId, coarseAge, ageP);
    using var connection = PipelineSqlite.OpenReadWrite(dbPath);
    using var cmd = connection.CreateCommand();
    cmd.CommandText = """
        UPDATE face_attributes
        SET model = 'siglip2-base-patch16-224/v2', age_est = $est, age_sd = $sd, age_probs = $probs
        WHERE face_id = $fid;
        """;
    cmd.Parameters.AddWithValue("$est", (double)ageEst);
    cmd.Parameters.AddWithValue("$sd", (double)ageSd);
    cmd.Parameters.AddWithValue("$probs", FaceAttributeReader.QuantizeAgeProbs(ageProbs));
    cmd.Parameters.AddWithValue("$fid", faceId);
    cmd.ExecuteNonQuery();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
