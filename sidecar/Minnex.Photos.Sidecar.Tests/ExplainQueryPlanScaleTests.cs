using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// Query-plan and behavioral scale tests for all 11 large-library SQL rewrites and their covering/partial indexes.
/// Verifies zero full-table SCANs on scaled tables and exact equivalence across visibility, retry, rule-sweep,
/// folder-count, digest, arrival sampling, and trip-sweep edge cases.
/// </summary>
internal static class ExplainQueryPlanScaleTests
{
  private const string Now = "2026-06-01T12:00:00.000Z";

  private static readonly string[] ScaledTables =
  {
    "minnex_items",
    "file_copies",
    "file_copy_revisions",
    "discovered_files",
    "job_subtask_items",
    "job_arrivals",
    "item_places",
    "item_people",
    "capture_profiles",
    "apple_photos_records",
    "image_readings",
    "file_name_times",
    "path_time_members",
    "file_copy_capture_times",
  };

  public static void Run()
  {
    VerifyAllElevenQueryPlans();
    VerifyMapAreasSkipScanWithVeiledAndNegativeCells();
    VerifyImportProblemsRetriedAndUnretried();
    VerifyReopenWithoutModelBlockedAndNotInstalled();
    VerifyStartupRuleSweepsPersistAndSkip();
    VerifyFolderDistinctItemCountsAcrossCopyStates();
    VerifyImportDigestBytesFoundNeverArrivingAndYearSamples();
    VerifyCaptureFacetSizeNotesCacheAndInvalidation();
    VerifyStoryItemsNotFusedAndFindTripsWholeChunked();
    VerifySchemaReopenAndIndexUpgrade();
    VerifyShownItemsAndVersionStatementsFlatFolderScale();
    VerifyImportTracksProgressO1AndJobProfileAndSummaryRead();
  }

  private static void VerifyAllElevenQueryPlans()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    SeedPopulatedScaleFixture(database);

    using var connection = PipelineSqlite.OpenRead(database.Path);

    var failures = new List<string>();
    void Check(string label, string sql, string[] mustContain, string[] forbidTableScanOn, bool forbidTempBTree = false)
    {
      try
      {
        AssertPlan(connection, label, sql, mustContain, forbidTableScanOn, forbidTempBTree);
      }
      catch (Exception ex)
      {
        failures.Add(ex.Message);
      }
    }

    // 1. ApplePhotosRecords view + AiFacetSource chunked queries (no full-table scans)
    Check(
        "1a. AiFacetSource apple labels via covering file_copies index",
        """
        SELECT c.minnex_item_id, l.label
        FROM json_each('["minnex_item_0","minnex_item_1"]') AS _wanted
        CROSS JOIN file_copies AS c ON c.minnex_item_id = _wanted.value AND c.state <> 'replaced' AND c.active_revision_id IS NOT NULL
        CROSS JOIN apple_photos_records AS a ON a.revision_id = c.active_revision_id
        CROSS JOIN apple_photos_labels AS l ON l.revision_id = a.revision_id;
        """,
        mustContain: new[] { "SEARCH c USING COVERING INDEX idx_file_copies_minnex_item" },
        forbidTableScanOn: ScaledTables);

    Check(
        "1a2. item_apple_records view lookup by minnex_item_id (no file_copy_revisions join)",
        """
        SELECT a.minnex_item_id, a.apple_uuid
        FROM item_apple_records AS a
        WHERE a.minnex_item_id = 'minnex_item_0';
        """,
        mustContain: new[] { "SEARCH c USING COVERING INDEX idx_file_copies_minnex_item", "SEARCH a USING PRIMARY KEY" },
        forbidTableScanOn: ScaledTables);

    // 1b. AiFacetSource image_readings chunked lookup
    Check(
        "1a3. home_stays lookup by home_id and state uses idx_home_stays_home",
        """
        SELECT id, person_id, from_month, to_month
        FROM home_stays
        WHERE home_id = 'home_1' AND state = 'active';
        """,
        mustContain: new[] { "SEARCH home_stays USING INDEX idx_home_stays_home" },
        forbidTableScanOn: new[] { "home_stays", "homes" });

    Check(
        "1a4. home_stays lookup by person_id and state uses idx_home_stays_person",
        """
        SELECT h.latitude, h.longitude, s.from_month, s.to_month
        FROM home_stays AS s
        INNER JOIN homes AS h ON h.id = s.home_id
        WHERE s.person_id = 'person_me' AND s.state = 'active' AND h.state = 'active';
        """,
        mustContain: new[] { "SEARCH s USING INDEX idx_home_stays_person", "SEARCH h USING INDEX sqlite_autoindex_homes_1" },
        forbidTableScanOn: new[] { "home_stays", "homes" });

    Check(
        "1a5. item_at_places home photo count uses idx_item_at_places_target",
        """
        SELECT at.target_id, COUNT(DISTINCT at.minnex_item_id)
        FROM json_each('["home_1"]') AS wanted
        INNER JOIN item_at_places AS at ON at.target_id = wanted.value AND at.target_kind = 'home'
        GROUP BY at.target_id;
        """,
        mustContain: new[] { "SEARCH at USING INDEX idx_item_at_places_target" },
        forbidTableScanOn: new[] { "item_at_places" });

    Check(
        "1b. AiFacetSource image_readings chunked lookup",
        $"""
        WITH _wanted(_id) AS (SELECT value FROM json_each('["minnex_item_0","minnex_item_1"]'))
        {ImageReadingStore.ReadingSelect.Replace(" FROM ", " FROM _wanted CROSS JOIN ", StringComparison.Ordinal)}
        WHERE minnex_item_id = _wanted._id;
        """,
        mustContain: new[] { "SEARCH image_readings USING INDEX" },
        forbidTableScanOn: ScaledTables);

    // 2. CaptureFacetSource ReadSizeNotes covering join (index-only on both tables)
    Check(
        "2a. CaptureFacetSource ReadSizeNotes per-size covering index lookup",
        """
        SELECT max(p.width, p.height), min(p.width, p.height), p.model, p.format_kind, COUNT(*)
        FROM capture_profiles AS p INDEXED BY idx_capture_profiles_pixels
        JOIN minnex_items AS m INDEXED BY idx_minnex_items_shown_revision
          ON m.shown_revision_id = p.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL
        WHERE p.width IS NOT NULL AND p.height IS NOT NULL
          AND max(p.width, p.height) = 4032 AND min(p.width, p.height) = 3024
        GROUP BY p.model, p.format_kind;
        """,
        mustContain: new[] { "COVERING INDEX idx_capture_profiles_pixels", "COVERING INDEX idx_minnex_items_shown_revision" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    Check(
        "2b. CaptureFacetSource ReadSizeNotes global covering index aggregation",
        """
        SELECT max(p.width, p.height), min(p.width, p.height), p.model, p.format_kind, COUNT(*)
        FROM capture_profiles AS p INDEXED BY idx_capture_profiles_pixels
        JOIN minnex_items AS m INDEXED BY idx_minnex_items_shown_revision
          ON m.shown_revision_id = p.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL
        WHERE p.width IS NOT NULL AND p.height IS NOT NULL
        GROUP BY 1, 2, 3, 4;
        """,
        mustContain: new[] { "COVERING INDEX idx_capture_profiles_pixels", "COVERING INDEX idx_minnex_items_shown_revision" },
        forbidTableScanOn: new[] { "minnex_items", "file_copies" },
        forbidTempBTree: true);

    Check(
        "2c. TidyScans.Read indexed scan candidate union (partial scan index + item_scan_intent)",
        TidyScans.ReadSql(hasProfiles: true, hasScanIntent: true, hasScanRejections: true, sensitive: true, hasCaptureTimes: true),
        mustContain: new[] { "idx_capture_profiles_scan", "idx_minnex_items_shown_revision", "SEARCH m USING INDEX sqlite_autoindex_minnex_items_1" },
        forbidTableScanOn: new[] { "minnex_items", "m", "capture_profiles", "cp", "file_copies", "file_copy_capture_times", "ct" });

    Check(
        "2d. TidyScans.ScanIds indexed scan candidate union",
        TidyScans.ScanIdsSql(hasProfiles: true, hasScanIntent: true, hasScanRejections: true),
        mustContain: new[] { "idx_capture_profiles_scan", "idx_minnex_items_shown_revision" },
        forbidTableScanOn: new[] { "minnex_items", "m", "capture_profiles", "cp" });

    Check(
        "2e. EmpiricalAgeCalibration.BuildSql indexed lookup with materialized kept_out CTE (no correlated veil per row)",
        EmpiricalAgeCalibration.BuildSql(hasColor: true, hasReadings: true, hasProfiles: true, hasScanIntent: true, hasScanRejections: true, hasTimeIntent: true, sensitive: true),
        mustContain: new[] { "idx_face_people_owner", "SEARCH f USING INDEX sqlite_autoindex_faces_1", "SEARCH sv USING INDEX sqlite_autoindex_item_sensitivity_1", "MATERIALIZE kept_out" },
        forbidTableScanOn: new[] { "faces", "f", "face_people", "fp", "face_attributes", "a", "minnex_items", "m", "color_profiles", "col", "image_readings", "ir", "capture_profiles", "cp" });

    Check(
        "2f. FaceChronologicalKnn.ReadDatedReferencesSql batched indexed lookup with materialized kept_out CTE and pre-LIMIT eligibility",
        FaceChronologicalKnn.ReadDatedReferencesSql(personCount: 2, hasTimeIntent: true, hasReadings: true, hasProfiles: true, hasScanIntent: true, hasScanRejections: true, sensitive: true),
        mustContain: new[] { "idx_face_people_owner", "SEARCH f USING INDEX sqlite_autoindex_faces_1", "SEARCH sv USING INDEX sqlite_autoindex_item_sensitivity_1", "MATERIALIZE kept_out" },
        forbidTableScanOn: new[] { "faces", "f", "face_people", "fp", "face_embeddings", "fe", "minnex_items", "m", "persons", "p", "image_readings", "ir", "capture_profiles", "cp" });

    Check(
        "2g. TidyScanDating.ReadSessionFacesSql unified dating + overlay query indexed by idx_faces_item",
        TidyScanDating.ReadSessionFacesSql(hasAttr: true, hasExpr: true, hasEmb: true, hasAnswers: true),
        mustContain: new[] { "idx_faces_item" },
        forbidTableScanOn: new[] { "faces", "f", "face_people", "fp", "face_answers", "fa", "persons", "person", "face_attributes", "a", "face_expressions", "e", "face_embeddings", "fe" });

    Check(
        "2g3. TidyScans.ReadQuarterTurnsSql indexed by PKs",
        TidyScans.ReadQuarterTurnsSql,
        mustContain: new[] { "SEARCH m USING INDEX sqlite_autoindex_minnex_items_1" },
        forbidTableScanOn: new[] { "minnex_items", "m", "file_copy_revisions", "r", "file_copy_intent", "i" });

    Check(
        "2h. TidyScanDating.ReadItemPeopleLifespansSql indexed by item_people PK",
        TidyScanDating.ReadItemPeopleLifespansSql,
        mustContain: new[] { "SEARCH ip USING" },
        forbidTableScanOn: new[] { "item_people", "ip", "persons", "p" });

    Check(
        "2i. TidyScanDating.ReadPetPhotosLifespansSql indexed by pet_photos",
        TidyScanDating.ReadPetPhotosLifespansSql,
        mustContain: new[] { "SEARCH pp USING" },
        forbidTableScanOn: new[] { "pet_photos", "pp", "persons", "p" });

    Check(
        "2j. TidyScanDating.ReadSessionVisualSignalsSql indexed by minnex_items PK",
        TidyScanDating.ReadSessionVisualSignalsSql(hasColor: true, hasReadings: true, hasEmbeddings: true, hasText: true),
        mustContain: new[] { "SEARCH m USING INDEX sqlite_autoindex_minnex_items_1" },
        forbidTableScanOn: new[] { "minnex_items", "m", "color_profiles", "col", "image_embeddings", "ie", "text_in_photos", "tp", "image_readings", "ir" });

    Check(
        "2k. TidyScanDating.ReadCoAppearancesSql bounded UNION ALL lookup via idx_item_people_person (zero temp B-tree)",
        TidyScanDating.ReadCoAppearancesSql(personCount: 2, hasTimeIntent: true, hasReadings: true, hasProfiles: true, hasScanIntent: true, hasScanRejections: true, sensitive: false),
        mustContain: new[] { "idx_item_people_person", "SEARCH m USING INDEX idx_mi_active_id" },
        forbidTableScanOn: new[] { "item_people", "ip", "minnex_items", "m", "persons", "p", "image_readings", "ir", "capture_profiles", "cp" },
        forbidTempBTree: true);

    Check(
        "2k2. TidyScanDating.ReadCoAppearancesSql with materialized kept_out CTE and pre-LIMIT eligibility",
        TidyScanDating.ReadCoAppearancesSql(personCount: 2, hasTimeIntent: true, hasReadings: true, hasProfiles: true, hasScanIntent: true, hasScanRejections: true, sensitive: true),
        mustContain: new[] { "idx_item_people_person", "SEARCH m USING INDEX idx_mi_active_id", "SEARCH sv USING INDEX sqlite_autoindex_item_sensitivity_1", "MATERIALIZE kept_out" },
        forbidTableScanOn: new[] { "item_people", "ip", "minnex_items", "m", "persons", "p", "image_readings", "ir", "capture_profiles", "cp" });

    Check(
        "2l. TidyScans.CanHelpFaceOrLifespanSql fast short-circuit lookup via idx_faces_item",
        TidyScans.CanHelpFaceOrLifespanSql,
        mustContain: new[] { "idx_faces_item" },
        forbidTableScanOn: new[] { "faces", "f", "face_people", "fp", "persons", "p" });

    Check(
        "2m. TidyScans.CanHelpKnnPeopleSql batched per-person k-NN check with single materialized kept_out CTE",
        TidyScans.CanHelpKnnPeopleSql(personCount: 2, hasTimeIntent: true, hasReadings: true, hasProfiles: true, hasScanIntent: true, hasScanRejections: true, sensitive: true),
        mustContain: new[] { "idx_face_people_owner", "SEARCH sv USING INDEX sqlite_autoindex_item_sensitivity_1", "MATERIALIZE kept_out" },
        forbidTableScanOn: new[] { "faces", "rf", "face_people", "rfp", "minnex_items", "m", "persons", "p" });

    Check(
        "2n. TidyScans.SessionsWithKnnHelpFacesSql indexed face lookup on unresolved undated session items",
        TidyScans.SessionsWithKnnHelpFacesSql,
        mustContain: new[] { "idx_faces_item" },
        forbidTableScanOn: new[] { "faces", "f", "face_people", "fp", "persons", "p", "face_embeddings", "fe" });

    // 3. AppleHiddenFacetSource & CopiesLibraryEvidence veiled lookup
    Check(
        "3a. AppleHiddenFacetSource driven from idx_apple_photos_records_hidden",
        """
        SELECT DISTINCT m.ordinal
        FROM apple_photos_records AS a INDEXED BY idx_apple_photos_records_hidden
        CROSS JOIN file_copies AS c ON c.active_revision_id = a.revision_id AND c.active_revision_id IS NOT NULL AND c.state <> 'replaced'
        CROSS JOIN minnex_items AS m ON m.id = c.minnex_item_id
        WHERE a.hidden = 1;
        """,
        mustContain: new[] { "idx_apple_photos_records_hidden", "COVERING INDEX idx_file_copies_active_revision" },
        forbidTableScanOn: new[] { "minnex_items", "file_copies", "file_copy_revisions" });

    Check(
        "3a2. ImportedFavorites.MaterializeQuery driven from idx_apple_photos_records_favorite",
        ImportedFavorites.MaterializeQuery,
        mustContain: new[] { "idx_apple_photos_records_favorite", "COVERING INDEX idx_file_copies_active_revision" },
        forbidTableScanOn: new[] { "minnex_items", "file_copies", "file_copy_revisions", "intent_changes" });

    Check(
        "3b. CopiesLibraryEvidence hidden-person lookup via idx_persons_hidden -> idx_item_people_person",
        """
        SELECT ip.minnex_item_id, 'veiled'
        FROM persons AS p INDEXED BY idx_persons_hidden
        CROSS JOIN item_people AS ip ON ip.person_id = p.id
        WHERE p.hidden = 1 AND p.state = 'active' AND p.merged_into_person_id IS NULL;
        """,
        mustContain: new[] { "idx_persons_hidden", "idx_item_people_person" },
        forbidTableScanOn: ScaledTables);

    // 4. DeviceLossRetry.JobsToRetry
    Check(
        "4. DeviceLossRetry.JobsToRetry driven from jobs -> job_subtasks -> partial/claim indexes",
        """
        SELECT j.id, MAX(i.completed_at), 'failed'
        FROM jobs AS j
        CROSS JOIN job_subtasks AS s ON s.job_id = j.id
        CROSS JOIN job_subtask_items AS i ON i.subtask_id = s.id AND i.state = 'failed'
        WHERE j.type IN ('import', 'rerun')
          AND j.state IN ('completed', 'completed_with_errors', 'failed', 'cancelled')
          AND s.failed_items > 0
          AND i.error_message LIKE '%BufferManager::Download%'
        GROUP BY j.id
        UNION ALL
        SELECT j.id, MAX(i.completed_at), 'pending'
        FROM jobs AS j
        CROSS JOIN job_subtasks AS s ON s.job_id = j.id
        CROSS JOIN job_subtask_items AS i INDEXED BY idx_items_blocked_reason
            ON i.subtask_id = s.id AND i.state = 'blocked' AND i.blocked_reason = 'model_runtime_unavailable'
        WHERE j.type IN ('import', 'rerun')
          AND j.state IN ('completed', 'completed_with_errors', 'failed', 'cancelled')
          AND s.blocked_items > 0
        GROUP BY j.id;
        """,
        mustContain: new[] { "idx_subtasks_job", "idx_items_claim", "idx_items_blocked_reason" },
        forbidTableScanOn: ScaledTables);

    // 5. ImportProblems.FailedFiles & StepsFailed (unretried path omits 3-table NOT EXISTS)
    Check(
        "5a. ImportProblems.FailedFiles without rerun",
        """
        WITH failed AS (
            SELECT i.id, s.stage_id, i.error_message, i.completed_at, i.minnex_item_id, i.file_path AS path
            FROM job_subtasks AS s
            CROSS JOIN job_subtask_items AS i ON i.subtask_id = s.id AND i.state = 'failed'
            WHERE s.job_id = 'job_scale'
              AND s.failed_items > 0
              AND s.stage_id IN ('discovery', 'fingerprint', 'metadata_extraction', 'generate_thumbnails'))
        SELECT stage_id, error_message, path, minnex_item_id FROM failed;
        """,
        mustContain: new[] { "idx_subtasks_job", "idx_items_claim" },
        forbidTableScanOn: ScaledTables);

    Check(
        "5b. ImportProblems.StepsFailed without rerun",
        """
        SELECT stage_id, SUM(failed), SUM(waiting)
        FROM (
            SELECT s.stage_id AS stage_id, 1 AS failed, 0 AS waiting
            FROM job_subtasks AS s
            CROSS JOIN job_subtask_items AS i ON i.subtask_id = s.id AND i.state = 'failed'
            WHERE s.job_id = 'job_scale' AND s.stage_id NOT IN ('discovery', 'fingerprint', 'metadata_extraction', 'generate_thumbnails') AND s.failed_items > 0
            UNION ALL
            SELECT s.stage_id AS stage_id, 0 AS failed, 1 AS waiting
            FROM job_subtasks AS s
            CROSS JOIN job_subtask_items AS i INDEXED BY idx_items_blocked_reason
                ON i.subtask_id = s.id AND i.state = 'blocked' AND i.blocked_reason = 'model_runtime_unavailable'
            WHERE s.job_id = 'job_scale' AND s.stage_id NOT IN ('discovery', 'fingerprint', 'metadata_extraction', 'generate_thumbnails') AND s.blocked_items > 0)
        GROUP BY stage_id
        ORDER BY stage_id;
        """,
        mustContain: new[] { "idx_subtasks_job", "idx_items_claim", "COVERING INDEX idx_items_blocked_reason" },
        forbidTableScanOn: ScaledTables);

    // 6. PipelineItemStore.ReopenWithoutModel
    Check(
        "6. PipelineItemStore.ReopenWithoutModel via partial indexes",
        """
        SELECT i.subtask_id, i.item_index
        FROM job_subtasks AS s
        CROSS JOIN job_subtask_items AS i INDEXED BY idx_items_blocked_reason
            ON i.subtask_id = s.id AND i.state = 'blocked' AND i.blocked_reason IN (SELECT value FROM json_each('["image_model_not_installed"]'))
        WHERE s.job_id = 'job_scale'
          AND s.state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped')
          AND s.blocked_items > 0
        UNION
        SELECT i.subtask_id, i.item_index
        FROM job_subtasks AS s
        CROSS JOIN job_subtask_items AS i INDEXED BY idx_items_without_sensitivity_model
            ON i.subtask_id = s.id AND i.state = 'completed' AND i.output_fields LIKE '%not_installed%'
        WHERE s.job_id = 'job_scale'
          AND s.stage_id = 'detect_sensitivity'
          AND s.state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped')
          AND json_extract(i.output_fields, '$.sensitivity_detector_score') = 'not_installed';
        """,
        mustContain: new[] { "idx_items_blocked_reason", "idx_items_without_sensitivity_model" },
        forbidTableScanOn: ScaledTables);

    // 7. Startup Rule-Version Sweeps
    Check(
        "7a. CameraQuirkVersions.StaleProfiles range seek",
        """
        WITH stale(revision_id) AS (
            SELECT revision_id FROM capture_profiles WHERE mapping_version < 99
            UNION ALL
            SELECT revision_id FROM capture_profiles WHERE mapping_version > 99
        )
        SELECT c.minnex_item_id
        FROM stale AS s
        CROSS JOIN file_copies AS c ON c.active_revision_id = s.revision_id AND c.active_revision_id IS NOT NULL AND c.state = 'present'
        UNION
        SELECT m.id
        FROM stale AS s
        CROSS JOIN minnex_items AS m ON m.shown_revision_id = s.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL;
        """,
        mustContain: new[] { "idx_capture_profiles_mapping", "idx_file_copies_active_revision", "idx_minnex_items_shown_revision" },
        forbidTableScanOn: ScaledTables);

    Check(
        "7a2. CameraQuirkVersions.SidecarAffectedItems indexed lookup",
        CameraQuirkVersions.SidecarAffectedItemsSql.Replace("$ids", "'[\"m1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "idx_file_copies_minnex_item" },
        forbidTableScanOn: ScaledTables);

    Check(
        "7a3. ResolutionQueryService.ReadItemActiveRevisions indexed lookup",
        ResolutionQueryService.ItemActiveRevisionsSql
            .Replace("$minnexItemId", "'m1'", StringComparison.Ordinal)
            .Replace("$primaryFileCopyId", "'fc1'", StringComparison.Ordinal),
        mustContain: new[] { "idx_file_copies_minnex_item" },
        forbidTableScanOn: ScaledTables);

    Check(
        "7b. FileNameTimeStore.OfOtherVersions range seek + partial capture_times index",
        """
        WITH stale(revision_id) AS (
            SELECT revision_id FROM file_name_times WHERE quirks_version < 99
            UNION ALL
            SELECT revision_id FROM file_name_times WHERE quirks_version > 99
            UNION ALL
            SELECT k.revision_id
            FROM file_copy_capture_times AS k INDEXED BY idx_capture_times_path_source
            WHERE k.source IN ('file_name', 'folder')
              AND k.source_key LIKE '%+filename_time%'
              AND NOT EXISTS (SELECT 1 FROM file_name_times AS t WHERE t.revision_id = k.revision_id)
        )
        SELECT c.minnex_item_id
        FROM stale AS s
        CROSS JOIN file_copies AS c ON c.active_revision_id = s.revision_id AND c.active_revision_id IS NOT NULL AND c.state = 'present';
        """,
        mustContain: new[] { "idx_file_name_times_version", "idx_capture_times_path_source", "idx_file_copies_active_revision" },
        forbidTableScanOn: new[] { "minnex_items", "file_copies", "file_name_times" });

    Check(
        "7c. PathTimeStore.OfOtherVersions range seek + partial capture_times index",
        """
        WITH stale(revision_id) AS (
            SELECT revision_id FROM path_time_members WHERE catalog_version < 99
            UNION ALL
            SELECT revision_id FROM path_time_members WHERE catalog_version > 99
            UNION ALL
            SELECT k.revision_id
            FROM file_copy_capture_times AS k INDEXED BY idx_capture_times_path_source
            WHERE k.source IN ('file_name', 'folder')
              AND NOT EXISTS (SELECT 1 FROM path_time_members AS p WHERE p.revision_id = k.revision_id)
        )
        SELECT c.minnex_item_id
        FROM stale AS s
        CROSS JOIN file_copies AS c ON c.active_revision_id = s.revision_id AND c.active_revision_id IS NOT NULL AND c.state = 'present';
        """,
        mustContain: new[] { "idx_path_time_members_version", "idx_capture_times_path_source", "idx_file_copies_active_revision" },
        forbidTableScanOn: new[] { "minnex_items", "file_copies", "path_time_members" });

    Check(
        "7d. ReadImageStageExecutor.StaleItems covering range seek",
        "SELECT minnex_item_id FROM image_readings WHERE stage_version < 2;",
        mustContain: new[] { "COVERING INDEX idx_image_readings_stage_version" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    Check(
        "7e. ReadFacesStageExecutor.StaleAttributeItems covering range seek",
        ReadFacesStageExecutor.StaleAttributeItemsSql.Replace("$model", "'siglip2-base-patch16-224/v3'", StringComparison.Ordinal),
        mustContain: new[] { "COVERING INDEX idx_face_readings_attributes_model" },
        forbidTableScanOn: new[] { "face_readings" },
        forbidTempBTree: true);

    Check(
        "7e2. ReadFacesStageExecutor.HasStaleAttributeItems covering EXISTS range seeks",
        ReadFacesStageExecutor.HasStaleAttributeItemsSql.Replace("$model", "'siglip2-base-patch16-224/v3'", StringComparison.Ordinal),
        mustContain: new[] { "COVERING INDEX idx_face_readings_attributes_model" },
        forbidTableScanOn: new[] { "face_readings" },
        forbidTempBTree: true);

    Check(
        "7f. ReadFacesStageExecutor.ReadPlanFacesSql AuraFace LEFT JOIN via PK",
        ReadFacesStageExecutor.ReadPlanFacesSql
            .Replace("$id", "'minnex_item_0'", StringComparison.Ordinal)
            .Replace("$auraModel", "'auraface-glintr100'", StringComparison.Ordinal),
        mustContain: new[] { "idx_faces_item", "INTEGER PRIMARY KEY" },
        forbidTableScanOn: new[] { "faces", "face_embeddings" });

    Check(
        "7g. PeopleQueries.EstimateBirthYearSql indexed by idx_face_people_owner",
        PeopleQueries.EstimateBirthYearSql(hasTimeIntent: true, hasReadings: true, hasProfiles: true, hasScanIntent: true, hasScanRejections: true)
            .Replace("$personId", "'person_0'", StringComparison.Ordinal),
        mustContain: new[] { "idx_face_people_owner" },
        forbidTableScanOn: new[] { "face_people", "faces", "face_attributes", "minnex_items", "persons", "p" },
        forbidTempBTree: true);

    Check(
        "7h. ResolutionQueryService.ReadItemAgeCrossCheckSql indexed by idx_faces_item",
        ResolutionQueryService.ReadItemAgeCrossCheckSql.Replace("$itemId", "'minnex_item_0'", StringComparison.Ordinal),
        mustContain: new[] { "idx_faces_item" },
        forbidTableScanOn: new[] { "faces", "face_people", "persons", "face_attributes" });

    Check(
        "7i. FaceLifeStages.ReadPersonDatedItemsSql indexed by idx_item_people_person without face fan-out",
        FaceLifeStages.ReadPersonDatedItemsSql(hasTimeIntent: true).Replace("$personId", "'person_0'", StringComparison.Ordinal),
        mustContain: new[] { "idx_item_people_person" },
        forbidTableScanOn: new[] { "item_people", "minnex_items", "item_capture_time_intent" },
        forbidTempBTree: true);

    Check(
        "7i2. FaceLifeStages.ReadPersonFaceAttributesSql indexed by idx_face_people_owner",
        FaceLifeStages.ReadPersonFaceAttributesSql.Replace("$personId", "'person_0'", StringComparison.Ordinal),
        mustContain: new[] { "idx_face_people_owner" },
        forbidTableScanOn: new[] { "face_people", "faces", "face_attributes" },
        forbidTempBTree: true);

    Check(
        "7j. FaceAgeFacetSource incremental faces lookup indexed by idx_faces_item",
        FaceAgeFacetSource.ReadFacesForItemsSql(hasTimeIntent: true, hasAttr: true).Replace("$items", "'[\"minnex_item_0\",\"minnex_item_1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "idx_faces_item" },
        forbidTableScanOn: new[] { "faces", "minnex_items", "face_people", "persons", "face_attributes" },
        forbidTempBTree: true);

    Check(
        "7k. FaceAgeFacetSource incremental item_people lookup indexed by PK",
        FaceAgeFacetSource.ReadTaggedPeopleForItemsSql(hasTimeIntent: true).Replace("$items", "'[\"minnex_item_0\",\"minnex_item_1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH ip USING PRIMARY KEY" },
        forbidTableScanOn: new[] { "item_people", "persons", "minnex_items" },
        forbidTempBTree: true);

    // 8. MapAreas.OfPhotos skip-scan probes
    Check(
        "8a. MapAreas.OfPhotos next-longitude skip-scan seek",
        """
        SELECT CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        FROM item_places INDEXED BY idx_item_places_own_cell
        WHERE own_position = 1
          AND CAST(round(latitude * 5) AS INTEGER) = 300
          AND CAST(round(longitude * 5) AS INTEGER) > 50
        ORDER BY CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        LIMIT 1;
        """,
        mustContain: new[] { "SEARCH item_places USING INDEX idx_item_places_own_cell" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    Check(
        "8b. MapAreas.OfPhotos next-latitude skip-scan seek",
        """
        SELECT CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        FROM item_places INDEXED BY idx_item_places_own_cell
        WHERE own_position = 1
          AND CAST(round(latitude * 5) AS INTEGER) > 300
        ORDER BY CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        LIMIT 1;
        """,
        mustContain: new[] { "SEARCH item_places USING INDEX idx_item_places_own_cell" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 9. FolderRules.List & LibraryIdentityQueries.ListSourceFolders covering counts
    Check(
        "9a. FolderRules.List distinct non-replaced items via covering index",
        """
        SELECT COUNT(*) FROM (
            SELECT minnex_item_id FROM file_copies WHERE source_folder_id = 'source_folder_scale' AND state = 'present'
            UNION
            SELECT minnex_item_id FROM file_copies WHERE source_folder_id = 'source_folder_scale' AND state = 'missing');
        """,
        mustContain: new[] { "COVERING INDEX idx_file_copies_folder_state_item" },
        forbidTableScanOn: ScaledTables);

    Check(
        "9b. LibraryIdentityQueries.ListSourceFolders present/missing counts via covering index",
        """
        SELECT
            (SELECT COUNT(*) FROM file_copies WHERE source_folder_id = 'source_folder_scale' AND state = 'present'),
            (SELECT COUNT(*) FROM file_copies WHERE source_folder_id = 'source_folder_scale' AND state = 'missing');
        """,
        mustContain: new[] { "COVERING INDEX idx_file_copies_folder_state_item" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 10. ImportDigest BytesFound covering scan + ImportArrivals newest-first PK chunk scan
    Check(
        "10a. ImportDigest.BytesFound covering index scan",
        "SELECT COALESCE(SUM(file_size), 0) FROM discovered_files WHERE job_id = 'job_scale';",
        mustContain: new[] { "COVERING INDEX idx_discovered_format" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    Check(
        "10b. ImportArrivals newest-first chunked PK seek",
        """
        SELECT seq, minnex_item_id
        FROM job_arrivals
        WHERE job_id = 'job_scale' AND seq < 999999
        ORDER BY seq DESC
        LIMIT 2000;
        """,
        mustContain: new[] { "SEARCH job_arrivals USING PRIMARY KEY" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 11. StoryItems.NotFusedYetRange bounded ordinal batch without EXCEPT temp B-tree
    Check(
        "11. StoryItems.NotFusedYet bounded ordinal range without EXCEPT temp B-tree",
        """
        SELECT m.id AS minnex_item_id
        FROM minnex_items AS m
        WHERE m.ordinal >= 1 AND m.ordinal <= 5000
          AND NOT EXISTS (SELECT 1 FROM effective_values AS e INDEXED BY idx_effective_values_item WHERE e.minnex_item_id = m.id)
          AND EXISTS (
              SELECT 1 FROM file_copies AS c
              JOIN discovered_files AS d ON d.file_copy_id = c.id
              JOIN job_subtasks AS s ON s.job_id = d.job_id AND s.stage_id = 'fuse_metadata' AND s.state <> 'completed'
              WHERE c.minnex_item_id = m.id);
        """,
        mustContain: new[] { "SEARCH m USING INTEGER PRIMARY KEY", "idx_effective_values_item", "idx_file_copies_minnex_item", "idx_discovered_file_copy", "idx_subtasks_job" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 12. ShownItems.AppleHiddenPhotos sparse-to-dense covering index traversal (zero table pages, zero SCAN file_copies)
    Check(
        "12a. ShownItems.AppleHiddenPhotos gated covering index join",
        ShownItems.AppleHiddenPhotos + ";",
        mustContain: new[]
        {
          "COVERING INDEX idx_apple_photos_records_hidden",
          "SEARCH c USING COVERING INDEX idx_file_copies_active_revision",
        },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 12b. ShownItems.UncheckedKeptOutSet gated covering index join on minnex_items
    Check(
        "12b. ShownItems.UncheckedKeptOutSet gated covering index on minnex_items",
        ShownItems.UncheckedKeptOutSet + ";",
        mustContain: new[]
        {
          "COVERING INDEX idx_mi_active_id",
        },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 13. VersionStatements.FindOsxphotos driven from idx_apple_photos_records_uuid -> idx_file_copies_active_revision (zero temp B-tree)
    Check(
        "13. VersionStatements.FindOsxphotos driven from apple_uuid index without folder scan or temp B-tree",
        """
        SELECT c.id, c.active_revision_id
        FROM apple_photos_records AS a INDEXED BY idx_apple_photos_records_uuid
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = a.revision_id AND c.active_revision_id IS NOT NULL
        WHERE a.apple_uuid = 'uuid-0'
          AND json_extract(a.record, '$.exported_variant') = 'original'
          AND c.source_folder_id = 'source_folder_scale'
          AND c.folder_key = ''
          AND c.state = 'present'
          AND c.id <> 'file_copy_1';
        """,
        mustContain: new[]
        {
          "SEARCH a USING INDEX idx_apple_photos_records_uuid",
          "SEARCH c USING INDEX idx_file_copies_active_revision",
        },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 14. VersionStatements.FindXmp same-folder reverse lookup driven from file_derivation_facts (zero folder-wide file_copies scan)
    Check(
        "14a. VersionStatements.FindXmp case-insensitive ASCII reverse lookup",
        """
        SELECT c.id, c.active_revision_id, c.name_key, f.value
        FROM file_derivation_facts AS f INDEXED BY idx_file_derivation_facts_derived_from_upper
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = f.revision_id AND c.active_revision_id IS NOT NULL
        WHERE f.fact = 'derived_from'
          AND upper(f.value) = 'P0.JPG'
          AND f.source IN ('file', 'xmp_sidecar')
          AND c.source_folder_id = 'source_folder_scale'
          AND c.folder_key = ''
          AND c.state = 'present'
          AND c.id <> 'file_copy_0';
        """,
        mustContain: new[]
        {
          "SEARCH f USING COVERING INDEX idx_file_derivation_facts_derived_from_upper",
          "SEARCH c USING INDEX idx_file_copies_active_revision",
        },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    Check(
        "14b. VersionStatements.FindXmp case-sensitive ASCII reverse lookup",
        """
        SELECT c.id, c.active_revision_id, c.name_key, f.value
        FROM file_derivation_facts AS f INDEXED BY idx_file_derivation_facts_value
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = f.revision_id AND c.active_revision_id IS NOT NULL
        WHERE f.fact = 'derived_from'
          AND f.value = 'p0.jpg'
          AND f.source IN ('file', 'xmp_sidecar')
          AND c.source_folder_id = 'source_folder_scale'
          AND c.folder_key = ''
          AND c.state = 'present'
          AND c.id <> 'file_copy_0';
        """,
        mustContain: new[]
        {
          "SEARCH f USING COVERING INDEX idx_file_derivation_facts_value",
          "SEARCH c USING INDEX idx_file_copies_active_revision",
        },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 15. WeatherImportDigestPart.FromCacheCount O(1) counter lookup without touching job_subtask_items
    Check(
        "15. WeatherImportDigestPart.FromCacheCount reads subtask_counts only",
        WeatherImportDigestPart.FromCacheCount,
        mustContain: new[] { "SEARCH s USING INDEX idx_subtasks_job", "SEARCH c USING PRIMARY KEY" },
        forbidTableScanOn: ScaledTables);

    // 16. LibraryScan chunked LoadFolder and SettleUnlistedFolders skip-scan plans
    Check(
        "16a. LibraryScan.LoadFolder present keyset chunk via idx_file_copies_present_path",
        """
        SELECT c.id FROM file_copies AS c
        WHERE c.source_folder_id = 'source_folder_scale' AND c.folder_key = '' AND c.state = 'present' AND c.name_key > 'p0.jpg'
        ORDER BY c.name_key
        LIMIT 2000;
        """,
        mustContain: new[] { "idx_file_copies_present_path" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    Check(
        "16b. LibraryScan.SettleUnlistedFolders skip-scan probe via idx_file_copies_present_path",
        """
        SELECT folder_key, relative_path
        FROM file_copies INDEXED BY idx_file_copies_present_path
        WHERE source_folder_id = 'source_folder_scale' AND state = 'present' AND folder_key > ''
        ORDER BY folder_key
        LIMIT 1;
        """,
        mustContain: new[] { "idx_file_copies_present_path" },
        forbidTableScanOn: ScaledTables,
        forbidTempBTree: true);

    // 17. Place subtree scope, AI pick signals, and face visual quality batch lookups
    Check(
        "17a. LibraryQueries.PlaceSubtreeSql indexed recursive place subtree lookup",
        LibraryQueries.PlaceSubtreeSql.Replace("$placeId", "'place_oslo'", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH p USING COVERING INDEX idx_places_parent", "idx_item_places_place", "SEARCH m USING COVERING INDEX idx_mi_active_id" },
        forbidTableScanOn: new[] { "places", "p", "item_places", "ip", "minnex_items", "m" });

    Check(
        "17b. CopiesAiItemSignals.ReadLightnessSql PK lookup via json_each",
        CopiesAiItemSignals.ReadLightnessSql.Replace("$ids", "'[\"minnex_item_0\",\"minnex_item_1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH cp USING PRIMARY KEY" },
        forbidTableScanOn: new[] { "color_profiles", "cp" },
        forbidTempBTree: true);

    Check(
        "17c. CopiesAiItemSignals.ReadNamedPeopleSql indexed lookup via item_people + persons PK",
        CopiesAiItemSignals.ReadNamedPeopleSql.Replace("$ids", "'[\"minnex_item_0\",\"minnex_item_1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH ip USING", "SEARCH p USING INDEX sqlite_autoindex_persons_1" },
        forbidTableScanOn: new[] { "item_people", "ip", "persons", "p" });

    Check(
        "17d. CopiesAiItemSignals.ReadFavoritesSql PK lookup via json_each",
        CopiesAiItemSignals.ReadFavoritesSql.Replace("$ids", "'[\"minnex_item_0\",\"minnex_item_1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH fav USING" },
        forbidTableScanOn: new[] { "item_favorite_intent", "fav" },
        forbidTempBTree: true);

    Check(
        "17e. CopiesAiItemSignals.ReadFaceExpressionsSql indexed via idx_faces_item + face_expressions PK",
        CopiesAiItemSignals.ReadFaceExpressionsSql.Replace("$ids", "'[\"minnex_item_0\",\"minnex_item_1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH m USING INDEX sqlite_autoindex_minnex_items_1", "idx_faces_item", "SEARCH fe USING PRIMARY KEY" },
        forbidTableScanOn: new[] { "minnex_items", "m", "faces", "f", "face_expressions", "fe" },
        forbidTempBTree: true);

    Check(
        "17f. PeopleInputs.ReadFaceExpressionsQualitySql PK lookup via json_each",
        PeopleInputs.ReadFaceExpressionsQualitySql.Replace("$ids", "'[\"face_0\",\"face_1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH e USING PRIMARY KEY" },
        forbidTableScanOn: new[] { "face_expressions", "e" },
        forbidTempBTree: true);

    Check(
        "17g. PeopleInputs.ReadFaceEyewearQualitySql PK lookup via json_each",
        PeopleInputs.ReadFaceEyewearQualitySql.Replace("$ids", "'[\"face_0\",\"face_1\"]'", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH a USING PRIMARY KEY" },
        forbidTableScanOn: new[] { "face_attributes", "a" },
        forbidTempBTree: true);

    Check(
        "17h. PetQueries.CoverSql bounds newest candidates via pet_photo_members before scoring",
        PetQueries.CoverSql(hasPickScores: true, hasReadings: true, hasColor: true)
            .Replace("$pet", "'pet_scale'", StringComparison.Ordinal)
            .Replace("$chosen", "NULL", StringComparison.Ordinal)
            .Replace("$candidates", "200", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH pet_photos USING PRIMARY KEY", "SEARCH m USING INDEX idx_mi_active_id", "SEARCH ps USING INDEX sqlite_autoindex_pick_scores_1", "SEARCH cp USING PRIMARY KEY" },
        forbidTableScanOn: new[] { "minnex_items", "m", "pick_scores", "ps", "image_readings", "ir", "color_profiles", "cp" });

    Check(
        "17i. PickScoreDerivation.ActiveScoredItemsSql keyset batch uses pick_scores unique index and active item covering index without temp B-tree",
        PickScoreDerivation.ActiveScoredItemsSql
            .Replace("$after", "''", StringComparison.Ordinal)
            .Replace("$limit", "5000", StringComparison.Ordinal),
        mustContain: new[] { "SEARCH p USING COVERING INDEX sqlite_autoindex_pick_scores_1 (minnex_item_id>?)", "SEARCH m USING COVERING INDEX idx_mi_active_id" },
        forbidTableScanOn: new[] { "minnex_items", "m" },
        forbidTempBTree: true);

    if (failures.Count > 0)
    {
      throw new InvalidOperationException($"EXPLAIN QUERY PLAN failures ({failures.Count}):\n" + string.Join("\n", failures));
    }
  }

  private static void VerifyMapAreasSkipScanWithVeiledAndNegativeCells()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var shownA = LibraryTestRecords.AddFile(database.Path, "job_map", Path.Combine(database.Root, "Map"), "a.jpg", key: "map_a");
    var veiledInMixed = LibraryTestRecords.AddFile(database.Path, "job_map", Path.Combine(database.Root, "Map"), "b1.jpg", key: "map_b1");
    var shownInMixed = LibraryTestRecords.AddFile(database.Path, "job_map", Path.Combine(database.Root, "Map"), "b2.jpg", key: "map_b2");
    var allVeiledApple = LibraryTestRecords.AddFile(database.Path, "job_map", Path.Combine(database.Root, "Map"), "c.jpg", key: "map_c");
    var allVeiledPerson = LibraryTestRecords.AddFile(database.Path, "job_map", Path.Combine(database.Root, "Map"), "d.jpg", key: "map_d");
    var deletedItem = LibraryTestRecords.AddFile(database.Path, "job_map", Path.Combine(database.Root, "Map"), "e.jpg", key: "map_e");
    var inferredOnly = LibraryTestRecords.AddFile(database.Path, "job_map", Path.Combine(database.Root, "Map"), "f.jpg", key: "map_f");
    var negativeCoord = LibraryTestRecords.AddFile(database.Path, "job_map", Path.Combine(database.Root, "Map"), "g.jpg", key: "map_g");

    Execute(database.Path, $$"""
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, inputs, stage_version, derived_by, derived_at) VALUES
          ('{{shownA.MinnexItemId}}', 59.91, 10.75, 'gps', 1, 0, 'x', 1, 'name_places', '{{Now}}'),
          ('{{veiledInMixed.MinnexItemId}}', 48.85, 2.35, 'gps', 1, 0, 'x', 1, 'name_places', '{{Now}}'),
          ('{{shownInMixed.MinnexItemId}}', 48.86, 2.36, 'gps', 1, 0, 'x', 1, 'name_places', '{{Now}}'),
          ('{{allVeiledApple.MinnexItemId}}', 35.68, 139.69, 'gps', 1, 0, 'x', 1, 'name_places', '{{Now}}'),
          ('{{allVeiledPerson.MinnexItemId}}', 51.50, -0.12, 'gps', 1, 0, 'x', 1, 'name_places', '{{Now}}'),
          ('{{deletedItem.MinnexItemId}}', 40.71, -74.00, 'gps', 1, 0, 'x', 1, 'name_places', '{{Now}}'),
          ('{{inferredOnly.MinnexItemId}}', 41.90, 12.49, 'nearby', 0, 0, 'x', 1, 'place_in_time', '{{Now}}'),
          ('{{negativeCoord.MinnexItemId}}', -33.86, 151.20, 'gps', 1, 0, 'x', 1, 'name_places', '{{Now}}');

        INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ('{{veiledInMixed.MinnexItemId}}', 'photo', '{{Now}}');
        INSERT INTO apple_photos_records (revision_id, apple_uuid, hidden, burst_picked, burst_default_pick, favorite, record)
        VALUES ('{{allVeiledApple.RevisionId}}', 'uuid-hidden-map', 1, 0, 0, 0, '{}');
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at)
        VALUES ('person_hidden_map', 'Hidden', 1, 'active', 'user', '{{Now}}', '{{Now}}');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('{{allVeiledPerson.MinnexItemId}}', 'person_hidden_map', 1);
        UPDATE minnex_items SET state = 'deleted' WHERE id = '{{deletedItem.MinnexItemId}}';
        """);

    using var connection = PipelineSqlite.OpenRead(database.Path);
    var actual = MapAreas.OfPhotos(connection);
    var expected = new HashSet<MapCell>
    {
      MapCell.Of(59.91, 10.75),
      MapCell.Of(48.86, 2.36),
      MapCell.Of(-33.86, 151.20),
    };
    Require(actual.SetEquals(expected), $"MapAreas.OfPhotos should match exact shown cells. Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");

    // When sensitive.enabled = true and sensitive.flagged = 'hide', unchecked items without a not_sensitive override are also hidden.
    Execute(database.Path, $"""
        INSERT INTO library_settings (key, value, change_id, updated_at)
        VALUES ('{IntentSettings.SensitiveEnabled}', 'true', 'c1', '{Now}'),
               ('{IntentSettings.SensitiveFlagged}', '"hide"', 'c1', '{Now}');
        INSERT INTO sensitive_content_overrides (minnex_item_id, override_state, created_at, updated_at)
        VALUES ('{shownA.MinnexItemId}', 'not_sensitive', '{Now}', '{Now}');
        """);
    var whenHidden = MapAreas.OfPhotos(connection);
    Require(whenHidden.SetEquals(new[] { MapCell.Of(59.91, 10.75) }), $"With flagged=hide only assessed or not_sensitive items should appear; got [{string.Join(", ", whenHidden)}].");
  }

  private static void VerifyImportProblemsRetriedAndUnretried()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var registry = PipelineReferenceStages.CreateRegistry();
    var clock = DateTimeOffset.Parse(Now, CultureInfo.InvariantCulture);
    var folder = Path.Combine(database.Root, "Problems");
    Directory.CreateDirectory(folder);
    var jobParams = JsonSerializer.SerializeToElement(new { sourceFolders = new[] { folder } });
    new PipelineJobCreationService(database.Path, registry, () => clock, () => "job_prob").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Problems import",
        new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.MetadataExtractionStageId },
        JobParams: jobParams));
    var discSubtask = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_prob' AND stage_id = 'discovery';");
    var extSubtask = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_prob' AND stage_id = 'metadata_extraction';");
    Execute(database.Path, $$"""
        INSERT INTO job_subtask_items (id, subtask_id, job_id, item_index, state, file_path, discovered_file_id, error_message, created_at, completed_at) VALUES
          ('{{discSubtask}}:0', '{{discSubtask}}', 'job_prob', 0, 'completed', '/photos/0.jpg', 'prob_0', NULL, '{{Now}}', '{{Now}}'),
          ('{{discSubtask}}:1', '{{discSubtask}}', 'job_prob', 1, 'completed', '/photos/1.jpg', 'prob_1', NULL, '{{Now}}', '{{Now}}'),
          ('{{discSubtask}}:2', '{{discSubtask}}', 'job_prob', 2, 'completed', '/photos/2.jpg', 'prob_2', NULL, '{{Now}}', '{{Now}}'),
          ('{{discSubtask}}:3', '{{discSubtask}}', 'job_prob', 3, 'completed', '/photos/3.jpg', 'prob_3', NULL, '{{Now}}', '{{Now}}'),
          ('{{extSubtask}}:0', '{{extSubtask}}', 'job_prob', 0, 'failed', '/photos/0.jpg', 'prob_0', 'Corrupt file', '{{Now}}', '{{Now}}'),
          ('{{extSubtask}}:1', '{{extSubtask}}', 'job_prob', 1, 'failed', '/photos/1.jpg', 'prob_1', 'Corrupt file', '{{Now}}', '{{Now}}'),
          ('{{extSubtask}}:2', '{{extSubtask}}', 'job_prob', 2, 'completed', '/photos/2.jpg', 'prob_2', NULL, '{{Now}}', '{{Now}}'),
          ('{{extSubtask}}:3', '{{extSubtask}}', 'job_prob', 3, 'completed', '/photos/3.jpg', 'prob_3', NULL, '{{Now}}', '{{Now}}');
        UPDATE job_subtasks SET state = 'completed', total_items = 4, ready_items = 0, completed_items = 4 WHERE id = '{{discSubtask}}';
        UPDATE job_subtasks SET state = 'completed_with_errors', total_items = 4, ready_items = 0, completed_items = 2, failed_items = 2 WHERE id = '{{extSubtask}}';
        UPDATE jobs SET state = 'completed_with_errors', total_items = 4, completed_items = 2, failed_items = 2, error_count = 2 WHERE id = 'job_prob';
        """);

    // Unretried: both failed files reported (fast path omits retry subquery).
    var before = ImportProblems.Read(database.Path, "job_prob")!;
    Require(before["failed"]!["total"]!.GetValue<long>() == 2, "Unretried import should report 2 failed files.");

    // Create a rerun and complete item_index 0: only 1 failed file remains.
    new PipelineRerunService(database.Path, registry, () => clock.AddMinutes(1), jobIdFactory: () => "job_prob_rerun")
        .CreateRerun(new PipelineRerunCreationRequest("job_prob", RerunScope.Failed));
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'completed', error_message = NULL WHERE job_id = 'job_prob_rerun' AND item_index = 0;");

    var after = ImportProblems.Read(database.Path, "job_prob")!;
    Require(after["failed"]!["total"]!.GetValue<long>() == 1, $"Retried file should no longer be counted; got {after["failed"]!["total"]}.");
  }

  private static void VerifyReopenWithoutModelBlockedAndNotInstalled()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var clock = DateTimeOffset.Parse(Now, CultureInfo.InvariantCulture);
    var minnexItem = new FieldName("minnex_item_id");
    var embedOut = new FieldName("embed_done");
    var registry = new InMemoryStageRegistry(
        new[]
        {
          Stage(AiStages.EmbedImageStageId, minnexItem, embedOut),
          Stage(AiStages.DetectSensitivityStageId, embedOut, AiStages.SensitivityDetectorScoreField),
          Stage(AiStages.AssessSensitivityStageId, AiStages.SensitivityDetectorScoreField, new FieldName("sensitivity_state")),
        },
        new[] { minnexItem });
    new PipelineJobCreationService(database.Path, registry, () => clock, () => "job_reopen").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Reopen job",
        new[] { AiStages.EmbedImageStageId, AiStages.DetectSensitivityStageId, AiStages.AssessSensitivityStageId },
        SeedItems: new[]
        {
          new PipelineSeedItem(MinnexItemId: "minnex_item_r0"),
          new PipelineSeedItem(MinnexItemId: "minnex_item_r1"),
          new PipelineSeedItem(MinnexItemId: "minnex_item_r2"),
        }));

    var embedSubtask = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_reopen' AND stage_id = 'embed_image';");
    var detectSubtask = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_reopen' AND stage_id = 'detect_sensitivity';");
    var assessSubtask = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_reopen' AND stage_id = 'assess_sensitivity';");

    Execute(database.Path, $$"""
        UPDATE job_subtasks SET state = 'running' WHERE job_id = 'job_reopen';
        -- Item 0: blocked on embed_image because model not installed
        UPDATE job_subtask_items SET state = 'blocked', blocked_reason = '{{AiResults.ImageModelNotInstalledReason}}'
        WHERE subtask_id = '{{embedSubtask}}' AND item_index = 0;
        -- Item 1: completed on embed_image, completed on detect_sensitivity with not_installed, completed downstream on assess_sensitivity
        UPDATE job_subtask_items SET state = 'completed' WHERE subtask_id = '{{embedSubtask}}' AND item_index IN (1, 2);
        INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, output_fields, created_at, completed_at) VALUES
          ('{{detectSubtask}}:1', '{{detectSubtask}}', 'job_reopen', 'minnex_item_r1', 1, 'completed', '{"sensitivity_detector_score":"not_installed"}', '{{Now}}', '{{Now}}'),
          ('{{detectSubtask}}:2', '{{detectSubtask}}', 'job_reopen', 'minnex_item_r2', 2, 'completed', '{"sensitivity_detector_score":"0.01"}', '{{Now}}', '{{Now}}'),
          ('{{assessSubtask}}:1', '{{assessSubtask}}', 'job_reopen', 'minnex_item_r1', 1, 'completed', '{"sensitivity_state":"not_sensitive"}', '{{Now}}', '{{Now}}'),
          ('{{assessSubtask}}:2', '{{assessSubtask}}', 'job_reopen', 'minnex_item_r2', 2, 'completed', '{"sensitivity_state":"not_sensitive"}', '{{Now}}', '{{Now}}');
        UPDATE job_subtasks SET ready_items = 0, completed_items = 2, blocked_items = 1 WHERE id = '{{embedSubtask}}';
        UPDATE job_subtasks SET total_items = 2, ready_items = 0, completed_items = 2 WHERE id IN ('{{detectSubtask}}', '{{assessSubtask}}');
        """);

    using var connection = PipelineSqlite.OpenReadWrite(database.Path);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var plan = new PipelineJobPlanCache(_ => false).Get(command, "job_reopen");
    var reopened = PipelineItemStore.ReopenWithoutModel(command, plan);
    transaction.Commit();

    Require(reopened == 2, $"Expected 2 reopened rows (1 blocked + 1 not_installed), got {reopened}.");
    Require(Scalar<string>(database.Path, $"SELECT state FROM job_subtask_items WHERE id = '{embedSubtask}:0';") == "ready", "Blocked item 0 should reopen to ready.");
    Require(Scalar<string>(database.Path, $"SELECT state FROM job_subtask_items WHERE id = '{detectSubtask}:1';") == "ready", "Not-installed item 1 should reopen to ready.");
    Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE id = '{assessSubtask}:1';") == 0, "Downstream assess row for item 1 should be deleted.");
    Require(Scalar<string>(database.Path, $"SELECT state FROM job_subtask_items WHERE id = '{detectSubtask}:2';") == "completed", "Normally completed item 2 should stay completed.");
    Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE id = '{assessSubtask}:2';") == 1, "Downstream assess row for item 2 should remain.");
  }

  private static void VerifyStartupRuleSweepsPersistAndSkip()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var file = LibraryTestRecords.AddFile(database.Path, "job_rules", Path.Combine(database.Root, "Rules"), "r1.jpg", key: "rules_1");
    var requests = new EngineDerivationRequests(database.Path);

    // First boot: no persisted stamps -> sweeps run and persist all 5 rule versions in library_settings.
    CameraQuirkVersions.RequestStaleIfVersionChanged(database.Path, requests);
    ReadImageStageExecutor.RequestStaleIfVersionChanged(database.Path, requests);
    ReadFacesStageExecutor.RequestStaleIfVersionChanged(database.Path, ModelCatalog.DefaultImageModelId, requests);

    Require(Scalar<string>(database.Path, $"SELECT value FROM library_settings WHERE key = '{CameraQuirkVersions.CameraMappingRuleKey}';") == CaptureProfiles.MappingVersion.ToString(CultureInfo.InvariantCulture), "camera_mapping rule version should persist.");
    Require(Scalar<string>(database.Path, $"SELECT value FROM library_settings WHERE key = '{CameraQuirkVersions.FileNameDatesRuleKey}';") == CameraQuirks.Version.ToString(CultureInfo.InvariantCulture), "file_name_dates rule version should persist.");
    Require(Scalar<string>(database.Path, $"SELECT value FROM library_settings WHERE key = '{CameraQuirkVersions.FolderDatesRuleKey}';") == PathTimes.RulesVersion.ToString(CultureInfo.InvariantCulture), "folder_dates rule version should persist.");
    Require(Scalar<string>(database.Path, $"SELECT value FROM library_settings WHERE key = '{ReadImageStageExecutor.ImageReadingsRuleKey}';") == ReadImageStageExecutor.StageVersion.ToString(CultureInfo.InvariantCulture), "image_readings rule version should persist.");
    Require(Scalar<string>(database.Path, $"SELECT value FROM library_settings WHERE key = '{ReadFacesStageExecutor.FaceAttributesRuleKey}';") == ReadFacesStageExecutor.AttributesRuleVersion.ToString(CultureInfo.InvariantCulture), "face_attributes rule version should persist.");

    // Insert a matching face_readings row and a stale capture_profiles row after stamps persisted:
    // - CameraQuirkVersions.RequestStaleIfVersionChanged skips in < 1 ms (rule version unchanged)
    // - ReadFacesStageExecutor.RequestStaleIfVersionChanged skips when no stale face_readings exist
    // - Direct StaleProfiles still detects the mismatched capture_profiles version via indexed range seek.
    var expectedFaceModel = ReadFacesStageExecutor.ExpectedAttributesModel(ModelCatalog.DefaultImageModelId);
    Execute(database.Path, $"""
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, origin_kind, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        VALUES ('{file.RevisionId}', {CaptureProfiles.MappingVersion + 1}, 1, 'jpeg', 'photo', 'camera', 1, 'Cam', 'camera', jsonb(json_object()), jsonb(json_object()), '{Now}');
        INSERT INTO face_readings (minnex_item_id, revision_id, detected_at, attributes_state, attributes_model, expression_state, read_at)
        VALUES ('{file.MinnexItemId}', '{file.RevisionId}', '{Now}', 'read', '{expectedFaceModel}', 'not_enabled', '{Now}');
        """);

    var skipped = CameraQuirkVersions.RequestStaleIfVersionChanged(database.Path, requests);
    Require(skipped == (0, 0), $"Unchanged rule version should skip sweep; got {skipped}.");
    ReadFacesStageExecutor.RequestStaleIfVersionChanged(database.Path, ModelCatalog.DefaultImageModelId, requests);
    Require(requests.PendingItems().Count == 0, "Unchanged face_attributes rule version with no stale face_readings must skip sweep without queuing items.");

    // Now simulate a stale face_readings row written under an older model even though stamps match:
    // HasStaleAttributeItems detects it via covering index EXISTS seek and self-heals by queuing the item.
    Execute(database.Path, $"UPDATE face_readings SET attributes_model = '{ModelCatalog.DefaultImageModelId}' WHERE minnex_item_id = '{file.MinnexItemId}';");

    using var connection = PipelineSqlite.OpenRead(database.Path);
    var staleProfiles = CameraQuirkVersions.StaleProfiles(connection);
    Require(staleProfiles.SequenceEqual(new[] { file.MinnexItemId }, StringComparer.Ordinal), "Direct StaleProfiles should detect mismatched version via range seek.");
    var staleFaces = ReadFacesStageExecutor.StaleAttributeItems(connection, expectedFaceModel);
    Require(staleFaces.SequenceEqual(new[] { file.MinnexItemId }, StringComparer.Ordinal), "Direct StaleAttributeItems should detect v1 face_readings via covering range seek.");
    ReadFacesStageExecutor.RequestStaleIfVersionChanged(database.Path, ModelCatalog.DefaultImageModelId, requests);
    Require(requests.PendingItems().SequenceEqual(new[] { file.MinnexItemId }, StringComparer.Ordinal), "Stale face_readings rows must still be queued even when persisted stamps match.");
  }

  private static void VerifyFolderDistinctItemCountsAcrossCopyStates()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var folderRoot = Path.Combine(database.Root, "Counts");
    var item1 = LibraryTestRecords.AddFile(database.Path, "job_fc", folderRoot, "p1.jpg", key: "fc_1");
    var item2 = LibraryTestRecords.AddFile(database.Path, "job_fc", folderRoot, "p2.jpg", key: "fc_2");
    var item3 = LibraryTestRecords.AddFile(database.Path, "job_fc", folderRoot, "p3.jpg", key: "fc_3");
    var sourceFolderId = Scalar<string>(database.Path, $"SELECT source_folder_id FROM file_copies WHERE id = '{item1.FileCopyId}';");

    // Add a missing duplicate copy of item1 in the same source folder, mark item2 missing, and item3 replaced.
    Execute(database.Path, $"""
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, first_seen_at, state_changed_at)
        VALUES ('file_copy_fc_1_dup', '{sourceFolderId}', 'dup/p1.jpg', 'dup', 'p1.jpg', 'jpg', '{item1.MinnexItemId}', 'missing', 100, 1, '{Now}', '{Now}');
        UPDATE file_copies SET state = 'missing' WHERE id = '{item2.FileCopyId}';
        UPDATE file_copies SET state = 'replaced' WHERE id = '{item3.FileCopyId}';
        """);

    var identity = new LibraryIdentityQueries(database.Path);
    var listings = identity.ListSourceFolders(sourceFolderId);
    Require(listings.Count == 1, "Expected 1 source folder listing.");
    Require(listings[0].PresentCount == 1, $"Expected 1 present file copy, got {listings[0].PresentCount}.");
    Require(listings[0].MissingCount == 2, $"Expected 2 missing file copies, got {listings[0].MissingCount}.");

    var folderList = new FolderQueries(database.Path).List(listings);
    var photosCount = folderList["folders"]!.AsArray().Single()!["photos"]!.GetValue<long>();
    // item1 has 1 present + 1 missing copy (counts once); item2 has 1 missing copy (counts once); item3 is replaced (excluded) => 2 distinct items.
    Require(photosCount == 2, $"Expected 2 distinct non-replaced items across present+missing copies, got {photosCount}.");
  }

  private static void VerifyImportDigestBytesFoundNeverArrivingAndYearSamples()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var clock = DateTimeOffset.Parse(Now, CultureInfo.InvariantCulture);
    var folderRoot = Path.Combine(database.Root, "Digest");
    Directory.CreateDirectory(folderRoot);
    new PipelineJobCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), () => clock, () => "job_dig").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Digest test",
        new[]
        {
          PipelineReferenceStages.DiscoveryStageId,
          PipelineReferenceStages.MetadataExtractionStageId,
          PipelineReferenceStages.ResolveMetadataStageId,
          PipelineReferenceStages.GenerateThumbnailsStageId,
        },
        JobParams: JsonDocument.Parse(JsonSerializer.Serialize(new { sourceFolders = new[] { folderRoot } })).RootElement.Clone()));
    var discoverySubtask = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_dig' AND stage_id = 'discovery';");
    var extractionSubtask = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_dig' AND stage_id = 'metadata_extraction';");
    var thumbSubtask = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_dig' AND stage_id = 'generate_thumbnails';");

    long expectedBytes = 0;
    var arrivedIds = new List<string>();
    for (var i = 0; i < 65; i++)
    {
      var year = i < 63 ? "2024" : "2023";
      var size = 1000L + i;
      expectedBytes += size;
      var file = LibraryTestRecords.AddFile(database.Path, "job_dig", folderRoot, $"img_{i:D3}.jpg", key: $"dig_{i:D3}", size: size);
      arrivedIds.Add(file.MinnexItemId);
      var capturedAt = $"{year}-05-{(i % 28) + 1:D2}T10:00:00";
      Execute(database.Path, $"""
          UPDATE minnex_items SET captured_at = '{capturedAt}', captured_at_precision = 'datetime', shown_revision_id = '{file.RevisionId}' WHERE id = '{file.MinnexItemId}';
          INSERT INTO file_copy_resolutions (revision_id, display_name, captured_at, captured_at_precision, resolution_version, resolved_at)
          VALUES ('{file.RevisionId}', 'img_{i:D3}.jpg', '{capturedAt}', 'datetime', 'v1', '{Now}');
          INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, minnex_item_id, item_index, state, created_at, completed_at) VALUES
            ('{discoverySubtask}:{i}', '{discoverySubtask}', 'job_dig', '/p/{i}.jpg', '{file.DiscoveredFileId}', '{file.MinnexItemId}', {i}, 'completed', '{Now}', '{Now}'),
            ('{extractionSubtask}:{i}', '{extractionSubtask}', 'job_dig', '/p/{i}.jpg', '{file.DiscoveredFileId}', '{file.MinnexItemId}', {i}, 'completed', '{Now}', '{Now}'),
            ('{thumbSubtask}:{i}', '{thumbSubtask}', 'job_dig', '/p/{i}.jpg', '{file.DiscoveredFileId}', '{file.MinnexItemId}', {i}, 'completed', '{Now}', '{Now}');
          """);
    }

    // Hide item 0 via left_out_photos so NeverArriving excludes it.
    Execute(database.Path, $"""
        INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ('{arrivedIds[0]}', 'photo', '{Now}');
        UPDATE job_subtasks SET state = 'completed', total_items = 65, completed_items = 65 WHERE job_id = 'job_dig';
        UPDATE jobs SET state = 'completed', total_items = 65, completed_items = 65 WHERE id = 'job_dig';
        """);

    using (var writeConn = PipelineSqlite.OpenReadWrite(database.Path))
    using (var cmd = writeConn.CreateCommand())
    {
      ImportArrivals.Append(cmd, "job_dig", arrivedIds, Now);
    }

    var digestService = new ImportDigestService(database.Path, assessments: new SensitivityArrivalAssessments(), utcNow: () => clock);
    var tallies = digestService.Tallies("job_dig")!;

    Require(tallies["bytes"]!["found"]!.GetValue<long>() == expectedBytes, $"BytesFound should equal {expectedBytes}; got {tallies["bytes"]!["found"]}.");
    var years = tallies["years"]!.AsObject();
    Require(years["2024"]!["photos"]!.GetValue<long>() == 62, $"2024 should have 62 arriving photos (63 - 1 hidden); got {years["2024"]!["photos"]}.");
    var samples2024 = years["2024"]!["samples"]!.AsArray();
    Require(samples2024.Count == ImportArrivals.YearSamples, $"2024 should cap samples at {ImportArrivals.YearSamples}; got {samples2024.Count}.");
    // Samples must be the newest 60 (seq 4..63), ordered ascending by seq.
    var seqs = samples2024.Select(node => node!["seq"]!.GetValue<long>()).ToArray();
    Require(seqs.SequenceEqual(seqs.OrderBy(s => s)), "Year samples should be ordered ascending by seq.");
    Require(seqs[^1] == 63, $"Newest 2024 sample should have seq 63; got {seqs[^1]}.");
    Require(years["2023"]!["samples"]!.AsArray().Count == 2, $"2023 should have 2 samples; got {years["2023"]!["samples"]!.AsArray().Count}.");
  }

  private static void VerifyCaptureFacetSizeNotesCacheAndInvalidation()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var folderRoot = Path.Combine(database.Root, "CaptureCache");
    var items = new List<FacetItem>();
    // Seed 210 distinct pixel sizes (> SizeQueriesPerFill = 200) to exercise the global SizeCounts cache path.
    for (var i = 0; i < 210; i++)
    {
      var file = LibraryTestRecords.AddFile(database.Path, "job_cap", folderRoot, $"c_{i:D3}.jpg", key: $"cap_{i:D3}");
      var width = 2000 + i;
      var height = 1500;
      Execute(database.Path, $"""
          UPDATE minnex_items SET shown_revision_id = '{file.RevisionId}' WHERE id = '{file.MinnexItemId}';
          INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, width, height, model, origin_kind, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
          VALUES ('{file.RevisionId}', 1, 1, 'jpeg', 'photo', {width}, {height}, 'CameraAlpha', 'camera', 1, 'CameraAlpha', 'camera', jsonb(json_object()), jsonb(json_object()), '{Now}');
          """);
      var ordinal = Scalar<int>(database.Path, $"SELECT ordinal FROM minnex_items WHERE id = '{file.MinnexItemId}';");
      items.Add(new FacetItem(file.MinnexItemId, ordinal));
    }

    var source = new CaptureFacetSource();

    // Chunk 1 fills cache; Chunk 2 hits cache with identical notes.
    var batch1 = new FacetIndexBatch();
    using (var conn1 = PipelineSqlite.OpenRead(database.Path))
    {
      source.Fill(batch1, conn1, items, CancellationToken.None);
    }

    var batch2 = new FacetIndexBatch();
    using (var conn2 = PipelineSqlite.OpenRead(database.Path))
    {
      source.Fill(batch2, conn2, items, CancellationToken.None);
    }

    var sizeNodeId = CaptureFacetSource.PixelSizeNode((2000, 1500));
    var nodeBefore = batch2.NodeUpserts[CaptureFacetSource.File].Last(n => n.Id == sizeNodeId);
    Require(nodeBefore.Note == "CameraAlpha", $"Expected note CameraAlpha before mutation, got '{nodeBefore.Note}'.");

    // Mutate the profile model and ensure cache invalidates cleanly.
    Execute(database.Path, "UPDATE capture_profiles SET model = 'CameraBeta' WHERE width = 2000 AND height = 1500;");
    CaptureFacetSource.NoteProfileMutation();

    var batch3 = new FacetIndexBatch();
    using (var conn3 = PipelineSqlite.OpenRead(database.Path))
    {
      source.Fill(batch3, conn3, items, CancellationToken.None);
    }

    var nodeAfter = batch3.NodeUpserts[CaptureFacetSource.File].Last(n => n.Id == sizeNodeId);
    Require(nodeAfter.Note == "CameraBeta", $"Expected note CameraBeta after invalidation, got '{nodeAfter.Note}'.");
  }

  private static void VerifyStoryItemsNotFusedAndFindTripsWholeChunked()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var folderRoot = Path.Combine(database.Root, "Trips");
    var homeItem = LibraryTestRecords.AddFile(database.Path, "job_trips", folderRoot, "home.jpg", key: "tr_home");
    var away1 = LibraryTestRecords.AddFile(database.Path, "job_trips", folderRoot, "away1.jpg", key: "tr_away1");
    var away2 = LibraryTestRecords.AddFile(database.Path, "job_trips", folderRoot, "away2.jpg", key: "tr_away2");
    var away3 = LibraryTestRecords.AddFile(database.Path, "job_trips", folderRoot, "away3.jpg", key: "tr_away3");
    var unfused = LibraryTestRecords.AddFile(database.Path, "job_trips", folderRoot, "unfused.jpg", key: "tr_unfused");

    Execute(database.Path, $$"""
        UPDATE minnex_items SET captured_at = '2025-07-01T10:00:00', captured_at_precision = 'datetime', latitude = 59.91, longitude = 10.75 WHERE id = '{{homeItem.MinnexItemId}}';
        UPDATE minnex_items SET captured_at = '2025-07-10T10:00:00', captured_at_precision = 'datetime', latitude = 48.85, longitude = 2.35 WHERE id = '{{away1.MinnexItemId}}';
        UPDATE minnex_items SET captured_at = '2025-07-11T10:00:00', captured_at_precision = 'datetime', latitude = 48.86, longitude = 2.36 WHERE id = '{{away2.MinnexItemId}}';
        UPDATE minnex_items SET captured_at = '2025-07-11T15:00:00', captured_at_precision = 'datetime', latitude = 48.865, longitude = 2.365 WHERE id = '{{away3.MinnexItemId}}';
        UPDATE minnex_items SET captured_at = '2025-07-12T10:00:00', captured_at_precision = 'datetime', latitude = 48.87, longitude = 2.37 WHERE id = '{{unfused.MinnexItemId}}';
        INSERT INTO effective_values (minnex_item_id, captured_at_local, captured_at_precision, captured_at_source, captured_at_sort_key, canonical_chosen_by, shown_file_count, provenance, signature, fused_at) VALUES
          ('{{homeItem.MinnexItemId}}', '2025-07-01T10:00:00', 'datetime', 'camera', 1, 'score', 1, jsonb('{}'), 'sig1', '{{Now}}'),
          ('{{away1.MinnexItemId}}', '2025-07-10T10:00:00', 'datetime', 'camera', 2, 'score', 1, jsonb('{}'), 'sig2', '{{Now}}'),
          ('{{away2.MinnexItemId}}', '2025-07-11T10:00:00', 'datetime', 'camera', 3, 'score', 1, jsonb('{}'), 'sig3', '{{Now}}'),
          ('{{away3.MinnexItemId}}', '2025-07-11T15:00:00', 'datetime', 'camera', 4, 'score', 1, jsonb('{}'), 'sig4', '{{Now}}');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, state, created_at)
        VALUES ('subtask_job_trips_fuse', 'job_trips', 'fuse_metadata', 'Fuse', 'running', '{{Now}}');
        INSERT INTO homes (id, kind, latitude, longitude, radius_m, state, created_at, updated_at)
        VALUES ('home_1', 'home', 59.91, 10.75, 5000, 'active', '{{Now}}', '{{Now}}');
        INSERT INTO home_stays (id, home_id, person_id, state, created_at, updated_at)
        VALUES ('home_stay_1', 'home_1', 'me_1', 'active', '{{Now}}', '{{Now}}');
        INSERT INTO persons (id, name, state, created_by, created_at, updated_at)
        VALUES ('me_1', 'Me', 'active', 'user', '{{Now}}', '{{Now}}');
        INSERT INTO library_settings (key, value, change_id, updated_at)
        VALUES ('people.me', '"me_1"', 'c1', '{{Now}}');
        """);

    var loaded = StoryItems.LoadAll(database.Path, CancellationToken.None, wholeOnly: true, timeSource: false);
    var loadedIds = loaded.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
    Require(loadedIds.Contains(homeItem.MinnexItemId) && loadedIds.Contains(away1.MinnexItemId) && loadedIds.Contains(away2.MinnexItemId) && loadedIds.Contains(away3.MinnexItemId), "Fused items should be loaded.");
    Require(!loadedIds.Contains(unfused.MinnexItemId), "Unfused item from an open fuse_metadata job should be excluded.");

    var executor = new FindTripsStageExecutor();
    var workItems = new[]
    {
      new PipelineWorkItem("w1", 0, null, null, away1.MinnexItemId),
      new PipelineWorkItem("w2", 1, null, null, away2.MinnexItemId),
      new PipelineWorkItem("w3", 2, null, null, away3.MinnexItemId),
    };
    var commit = executor.Pass(database.Path, workItems, CancellationToken.None, everyTrip: true);
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var tx = connection.BeginTransaction())
    using (var cmd = connection.CreateCommand())
    {
      cmd.Transaction = tx;
      commit(cmd);
      tx.Commit();
    }

    Require(executor.LastPassReadTheWholeLibrary, "First pass should execute Whole() across short connections.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM trips;") == 1, "Expected 1 trip created from away1+away2+away3.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM trip_items;") == 3, "Expected 3 trip_items (unfused item excluded).");
  }

  private static void VerifySchemaReopenAndIndexUpgrade()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    static (string[] Tables, string[] Indexes, string Fingerprint) Snapshot(string path)
    {
      using var conn = PipelineSqlite.OpenRead(path);
      using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
      var tables = new List<string>();
      using (var r = cmd.ExecuteReader())
      {
        while (r.Read())
        {
          tables.Add(r.GetString(0));
        }
      }

      cmd.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'index' AND name NOT LIKE 'sqlite_autoindex_%' ORDER BY name;";
      var indexes = new List<string>();
      using (var r = cmd.ExecuteReader())
      {
        while (r.Read())
        {
          indexes.Add(r.GetString(0));
        }
      }

      cmd.CommandText = "SELECT type || ':' || name || ':' || COALESCE(sql, '') FROM sqlite_schema ORDER BY type, name;";
      var ddl = new List<string>();
      using (var r = cmd.ExecuteReader())
      {
        while (r.Read())
        {
          ddl.Add(r.GetString(0));
        }
      }

      return (tables.ToArray(), indexes.ToArray(), string.Join("\n", ddl));
    }

    var first = Snapshot(database.Path);
    DatabaseBootstrap.Run(database.Path, null);
    var reopened = Snapshot(database.Path);
    Require(first.Fingerprint == reopened.Fingerprint, "Reopening a fresh database must leave sqlite_schema completely unchanged.");
    Require(first.Tables.SequenceEqual(first.Tables.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal), "UserTables must be sorted with StringComparer.Ordinal.");
    Require(first.Indexes.SequenceEqual(first.Indexes.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal), "UserIndexes must be sorted with StringComparer.Ordinal.");

    // Simulate a pre-#359 database with old index/view definitions and verify EnsureReady upgrades them cleanly in place.
    Execute(database.Path, """
        DROP INDEX idx_file_copies_minnex_item;
        CREATE INDEX idx_file_copies_minnex_item ON file_copies(minnex_item_id);
        DROP INDEX idx_file_copies_active_revision;
        CREATE INDEX idx_file_copies_active_revision ON file_copies(active_revision_id) WHERE active_revision_id IS NOT NULL;
        DROP INDEX idx_discovered_format;
        CREATE INDEX idx_discovered_format ON discovered_files(job_id, file_format);
        DROP INDEX idx_capture_profiles_pixels;
        CREATE INDEX idx_capture_profiles_pixels ON capture_profiles(max(width, height), min(width, height), model) WHERE width IS NOT NULL AND height IS NOT NULL;
        DROP INDEX idx_minnex_items_shown_revision;
        CREATE INDEX idx_minnex_items_shown_revision ON minnex_items(shown_revision_id);
        DROP VIEW item_apple_records;
        CREATE VIEW item_apple_records AS
        SELECT c.minnex_item_id, c.id AS file_copy_id, a.revision_id, a.apple_uuid, a.hidden, a.burst_picked, a.burst_default_pick, a.favorite, a.record
        FROM apple_photos_records AS a
        JOIN file_copy_revisions AS r ON r.id = a.revision_id
        JOIN file_copies AS c ON c.id = r.file_copy_id AND c.active_revision_id = a.revision_id
        WHERE c.state <> 'replaced';
        """);

    DatabaseBootstrap.Run(database.Path, null);
    var upgraded = Snapshot(database.Path);
    Require(upgraded.Fingerprint == first.Fingerprint, "DatabaseBootstrap.Run must upgrade pre-#359 indexes and views in place to match a fresh database.");

    DatabaseBootstrap.Run(database.Path, null);
    var afterUpgradeReopen = Snapshot(database.Path);
    Require(afterUpgradeReopen.Fingerprint == first.Fingerprint, "Reopening an upgraded database must leave sqlite_schema unchanged.");
    Console.WriteLine($"[SCHEMA] tables={first.Tables.Length} indexes={first.Indexes.Length} fingerprint=OK");
  }

  /// <summary>
  /// Verifies short-circuit gating of <see cref="ShownItems.AppleHiddenPhotos"/> and
  /// <see cref="ShownItems.UncheckedKeptOutSet"/> (O(1) VM steps when disabled) and O(1) per-file
  /// <see cref="VersionStatements.Find"/> behavior on a flat folder of 2,000 files.
  /// </summary>
  private static void VerifyShownItemsAndVersionStatementsFlatFolderScale()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var folderRoot = Path.Combine(database.Root, "FlatIcloud");
    const string sourceFolderId = "source_folder_flat";
    const int fileCount = 2_000;

    Execute(database.Path, $$"""
        INSERT INTO source_folders (id, name, root_name, ignores_case, created_at)
        VALUES ('{{sourceFolderId}}', 'FlatIcloud', 'FlatIcloud', 1, '{{Now}}');
        """);

    var copyIds = new List<string>(fileCount);
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var tx = connection.BeginTransaction())
    using (var cmd = connection.CreateCommand())
    {
      cmd.Transaction = tx;
      for (var i = 0; i < fileCount; i++)
      {
        var itemId = $"minnex_item_flat_{i:D4}";
        var copyId = $"file_copy_flat_{i:D4}";
        var revId = $"rev_flat_{i:D4}";
        var name = $"IMG_{i:D4}.JPG";
        copyIds.Add(copyId);
        var variant = i == 1 ? "edited" : "original";
        var uuid = i is 0 or 1 ? "apple-uuid-pair-0" : $"apple-uuid-{i:D4}";
        cmd.CommandText = $$"""
            INSERT INTO minnex_items (id, state, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at)
            VALUES ('{{itemId}}', 'active', '{{copyId}}', '{{revId}}', '{{name}}', '{{Now}}', '{{Now}}');
            INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
            VALUES ('{{copyId}}', '{{sourceFolderId}}', '{{name}}', '', '{{name}}', 'jpg', '{{itemId}}', 'present', 1000, 1, '{{revId}}', '{{Now}}', '{{Now}}');
            INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
            VALUES ('{{revId}}', '{{copyId}}', 1, 'active', 1000, 1, '{{Now}}');
            INSERT INTO apple_photos_records (revision_id, apple_uuid, hidden, burst_picked, burst_default_pick, favorite, record)
            VALUES ('{{revId}}', '{{uuid}}', {{(i == 2 ? 1 : 0)}}, 0, 0, 0, '{"exported_variant":"{{variant}}"}');
            """;
        cmd.ExecuteNonQuery();
      }

      // Add one XMP plain-text DerivedFrom pair in the same flat folder (case-insensitive match to IMG_0003.JPG).
      cmd.CommandText = """
          INSERT INTO file_derivation_facts (revision_id, fact, value, source)
          VALUES ('rev_flat_0004', 'derived_from', 'img_0003.jpg', 'file');
          """;
      cmd.ExecuteNonQuery();
      tx.Commit();
    }

    static long CountSteps(SqliteConnection conn, string sql)
    {
      var handle = conn.Handle!;
      Require(SQLitePCL.raw.sqlite3_prepare_v2(handle, sql, out var stmt) == SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_errmsg(handle).utf8_to_string());
      using (stmt)
      {
        while (SQLitePCL.raw.sqlite3_step(stmt) == SQLitePCL.raw.SQLITE_ROW)
        {
        }

        return SQLitePCL.raw.sqlite3_stmt_status(stmt, SQLitePCL.raw.SQLITE_STMTSTATUS_VM_STEP, 0);
      }
    }

    using (var read = PipelineSqlite.OpenRead(database.Path))
    {
      // Default sensitive.flagged is 'blur': UncheckedKeptOutSet must short-circuit in O(1) VM steps without touching the 2,000 items.
      var uncheckedStepsWhenBlur = CountSteps(read, ShownItems.UncheckedKeptOutSet + ";");
      Require(uncheckedStepsWhenBlur < 200, $"UncheckedKeptOutSet must short-circuit when flagged='blur'; took {uncheckedStepsWhenBlur} VM steps.");

      // Default apple.hidden is 'hide': returns exactly the 1 hidden item in O(1) steps.
      var appleStepsWhenHide = CountSteps(read, ShownItems.AppleHiddenPhotos + ";");
      Require(appleStepsWhenHide < 500, $"AppleHiddenPhotos must traverse sparse hidden index only; took {appleStepsWhenHide} VM steps.");
      using (var cmd = read.CreateCommand())
      {
        cmd.CommandText = ShownItems.AppleHiddenPhotos + ";";
        var hiddenIds = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
          hiddenIds.Add(r.GetString(0));
        }

        Require(hiddenIds.SequenceEqual(new[] { "minnex_item_flat_0002" }, StringComparer.Ordinal),
            $"AppleHiddenPhotos should return minnex_item_flat_0002; got [{string.Join(", ", hiddenIds)}].");
      }
    }

    // Set apple.hidden = 'show' and verify AppleHiddenPhotos short-circuits to 0 rows in O(1) steps.
    Execute(database.Path, $"""
        INSERT INTO library_settings (key, value, change_id, updated_at)
        VALUES ('{IntentSettings.AppleHidden}', '"show"', 'c_apple_show', '{Now}');
        """);
    using (var read = PipelineSqlite.OpenRead(database.Path))
    {
      var appleStepsWhenShow = CountSteps(read, ShownItems.AppleHiddenPhotos + ";");
      Require(appleStepsWhenShow < 200, $"AppleHiddenPhotos must short-circuit when apple.hidden='show'; took {appleStepsWhenShow} VM steps.");
      using var cmd = read.CreateCommand();
      cmd.CommandText = $"SELECT COUNT(*) FROM ({ShownItems.AppleHiddenPhotos});";
      Require(Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0, "AppleHiddenPhotos must return 0 rows when apple.hidden='show'.");
    }

    // Set sensitive.enabled = true and sensitive.flagged = 'hide' and verify UncheckedKeptOutSet returns all 2,000 unchecked items via idx_mi_active_id.
    Execute(database.Path, $"""
        INSERT INTO library_settings (key, value, change_id, updated_at)
        VALUES ('{IntentSettings.SensitiveEnabled}', 'true', 'c_flagged_hide', '{Now}'),
               ('{IntentSettings.SensitiveFlagged}', '"hide"', 'c_flagged_hide', '{Now}');
        """);
    using (var read = PipelineSqlite.OpenRead(database.Path))
    {
      using var cmd = read.CreateCommand();
      cmd.CommandText = $"SELECT COUNT(*) FROM ({ShownItems.UncheckedKeptOutSet});";
      Require(Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == fileCount,
          $"UncheckedKeptOutSet should return all {fileCount} unchecked items when flagged='hide'.");
    }

    // Verify VersionStatements.Find on 500 files in the 2,000-file flat folder completes in well under 1 second and finds both osxphotos + XMP pairs.
    var watch = System.Diagnostics.Stopwatch.StartNew();
    IReadOnlyList<VersionStatement> statements;
    using (var read = PipelineSqlite.OpenRead(database.Path))
    {
      statements = VersionStatements.Find(read, copyIds.Take(500).ToArray());
    }

    watch.Stop();
    Require(watch.ElapsedMilliseconds < 2_000, $"VersionStatements.Find on 500 flat-folder files must be fast (indexed, not O(N^2)); took {watch.ElapsedMilliseconds} ms.");
    Require(statements.Any(s => s.Source == VersionStatements.Osxphotos && s.FileCopyId == "file_copy_flat_0001" && s.OriginalFileCopyId == "file_copy_flat_0000"),
        "FindOsxphotos must link edited copy to original via idx_apple_photos_records_uuid.");
    Require(statements.Any(s => s.Source == VersionStatements.Xmp && s.FileCopyId == "file_copy_flat_0004" && s.OriginalFileCopyId == "file_copy_flat_0003"),
        "FindXmp must link same-folder plain-text DerivedFrom via idx_file_derivation_facts_derived_from_upper.");
    Console.WriteLine($"[FLAT-SCALE] 500/2000 VersionStatements.Find completed in {watch.ElapsedMilliseconds} ms.");
  }

  private static void SeedPopulatedScaleFixture(FingerprintRepositoryTestSupport.TestDatabase database)
  {
    var folderRoot = Path.Combine(database.Root, "Scale");
    var sourceFolderId = "source_folder_scale";
    Execute(database.Path, $$"""
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, created_at)
        VALUES ('job_scale', 'import', 'Scale', 'completed_with_errors', '["discovery","metadata_extraction","detect_sensitivity","fuse_metadata"]', '{}', '{}', '{{Now}}');
        INSERT INTO source_folders (id, name, root_name, ignores_case, created_at)
        VALUES ('{{sourceFolderId}}', 'Scale', 'Scale', 1, '{{Now}}');
        INSERT INTO job_source_folders (id, job_id, position, source_folder_id, selected_path, created_at)
        VALUES ('jsf_scale', 'job_scale', 0, '{{sourceFolderId}}', '{{folderRoot.Replace("\\", "/", StringComparison.Ordinal)}}', '{{Now}}');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, state, total_items, completed_items, failed_items, blocked_items, created_at) VALUES
          ('sub_disc', 'job_scale', 'discovery', 'Discovery', 'completed', 50, 50, 0, 0, '{{Now}}'),
          ('sub_ext', 'job_scale', 'metadata_extraction', 'Extract', 'completed_with_errors', 50, 48, 2, 0, '{{Now}}'),
          ('sub_sens', 'job_scale', 'detect_sensitivity', 'Sensitivity', 'running', 50, 48, 0, 2, '{{Now}}'),
          ('sub_fuse', 'job_scale', 'fuse_metadata', 'Fuse', 'running', 50, 48, 0, 0, '{{Now}}');
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, created_at) VALUES
          ('job_other_1', 'import', 'Other 1', 'completed', '["discovery","fuse_metadata"]', '{}', '{}', '{{Now}}'),
          ('job_other_2', 'import', 'Other 2', 'completed', '["discovery","fuse_metadata"]', '{}', '{}', '{{Now}}'),
          ('job_other_3', 'import', 'Other 3', 'completed', '["discovery","fuse_metadata"]', '{}', '{}', '{{Now}}'),
          ('job_other_4', 'import', 'Other 4', 'completed', '["discovery","fuse_metadata"]', '{}', '{}', '{{Now}}');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, state, total_items, completed_items, failed_items, blocked_items, created_at) VALUES
          ('sub_o1_1', 'job_other_1', 'discovery', 'Discovery', 'completed', 10, 10, 0, 0, '{{Now}}'),
          ('sub_o1_2', 'job_other_1', 'fuse_metadata', 'Fuse', 'completed', 10, 10, 0, 0, '{{Now}}'),
          ('sub_o2_1', 'job_other_2', 'discovery', 'Discovery', 'completed', 10, 10, 0, 0, '{{Now}}'),
          ('sub_o2_2', 'job_other_2', 'fuse_metadata', 'Fuse', 'completed', 10, 10, 0, 0, '{{Now}}'),
          ('sub_o3_1', 'job_other_3', 'discovery', 'Discovery', 'completed', 10, 10, 0, 0, '{{Now}}'),
          ('sub_o3_2', 'job_other_3', 'fuse_metadata', 'Fuse', 'completed', 10, 10, 0, 0, '{{Now}}'),
          ('sub_o4_1', 'job_other_4', 'discovery', 'Discovery', 'completed', 10, 10, 0, 0, '{{Now}}'),
          ('sub_o4_2', 'job_other_4', 'fuse_metadata', 'Fuse', 'completed', 10, 10, 0, 0, '{{Now}}');
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES
          ('person_vis', 'Visible', 0, 'active', 'user', '{{Now}}', '{{Now}}'),
          ('person_hid', 'Hidden', 1, 'active', 'user', '{{Now}}', '{{Now}}');
        """);

    using var connection = PipelineSqlite.OpenReadWrite(database.Path);
    using var tx = connection.BeginTransaction();
    using var cmd = connection.CreateCommand();
    cmd.Transaction = tx;
    for (var i = 0; i < 50; i++)
    {
      var itemId = $"minnex_item_{i}";
      var copyId = $"file_copy_{i}";
      var revId = $"rev_{i}";
      var discId = $"disc_{i}";
      var sensOutput = i == 1 ? """'{"sensitivity_detector_score":"not_installed"}'""" : """'{"sensitivity_detector_score":"0.02"}'""";
      var lat = (59.9 + ((i % 5) * 0.2)).ToString("0.00", CultureInfo.InvariantCulture);
      var lon = (10.7 + ((i % 3) * 0.2)).ToString("0.00", CultureInfo.InvariantCulture);
      cmd.CommandText = $$"""
          INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at)
          VALUES ('person_scale_{{i}}', 'Person {{i}}', 0, 'active', 'user', '{{Now}}', '{{Now}}');
          INSERT INTO minnex_items (id, state, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at)
          VALUES ('{{itemId}}', 'active', '{{copyId}}', '{{revId}}', 'p{{i}}.jpg', '{{Now}}', '{{Now}}');
          INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
          VALUES ('{{copyId}}', '{{sourceFolderId}}', 'p{{i}}.jpg', '', 'p{{i}}.jpg', 'jpg', '{{itemId}}', 'present', 1000, 1, '{{revId}}', '{{Now}}', '{{Now}}');
          INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
          VALUES ('{{revId}}', '{{copyId}}', 1, 'active', 1000, 1, '{{Now}}');
          INSERT INTO discovered_files (id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
          VALUES ('{{discId}}', 'job_scale', 'jsf_scale', '{{copyId}}', '{{revId}}', 'new', 'p{{i}}.jpg', 1000, '{{Now}}', 'jpg', '{{Now}}');
          INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, width, height, model, origin_kind, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
          VALUES ('{{revId}}', 1, 1, 'jpeg', 'photo', 4032, 3024, 'iPhone 15', 'camera', 1, 'iPhone 15', 'phone', jsonb(json_object()), jsonb(json_object()), '{{Now}}');
          INSERT INTO apple_photos_records (revision_id, apple_uuid, hidden, burst_picked, burst_default_pick, favorite, record)
          VALUES ('{{revId}}', 'uuid-{{i}}', {{(i == 0 ? 1 : 0)}}, 0, 0, 0, '{}');
          INSERT INTO apple_photos_labels (revision_id, label_group, label) VALUES ('{{revId}}', 'scene', 'beach');
          INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
          VALUES ('{{itemId}}', 'm', 'v', 'p', 'photo', 0.9, 0.5, '{}', '{{revId}}', 2, '{{Now}}');
          INSERT INTO face_readings (minnex_item_id, revision_id, detected_at, attributes_state, attributes_model, expression_state, read_at)
          VALUES ('{{itemId}}', '{{revId}}', '{{Now}}', 'read', '{{(i < 2 ? "siglip2-base-patch16-224" : "siglip2-base-patch16-224/v3")}}', 'not_enabled', '{{Now}}');
          INSERT INTO file_name_times (revision_id, source_folder_id, folder_key, camera_key, camera_agrees, name_time_used, quirks_version)
          VALUES ('{{revId}}', '{{sourceFolderId}}', '', 'apple|iphone', 1, 0, 1);
          INSERT INTO path_time_members (revision_id, file_copy_id, folder_unit, catalog_version, provenance)
          VALUES ('{{revId}}', '{{copyId}}', 'f:u', 1, '{}');
          INSERT INTO file_copy_capture_times (revision_id, is_utc, precision, source, stand_in, resolved_at)
          VALUES ('{{revId}}', 0, 'datetime', '{{(i < 5 ? "folder" : "camera")}}', 0, '{{Now}}');
          INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, inputs, stage_version, derived_by, derived_at)
          VALUES ('{{itemId}}', {{lat}}, {{lon}}, 'gps', 1, 0, 'x', 1, 'name_places', '{{Now}}');
          INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('{{itemId}}', '{{(i == 0 ? "person_hid" : "person_vis")}}', 1);
          INSERT INTO job_arrivals (job_id, seq, minnex_item_id, arrived_at) VALUES ('job_scale', {{i + 1}}, '{{itemId}}', '{{Now}}');
          INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, blocked_reason, output_fields, created_at, completed_at) VALUES
            ('sub_ext:{{i}}', 'sub_ext', 'job_scale', '{{itemId}}', {{i}}, '{{(i < 2 ? "failed" : "completed")}}', NULL, NULL, '{{Now}}', '{{Now}}'),
            ('sub_sens:{{i}}', 'sub_sens', 'job_scale', '{{itemId}}', {{i}}, '{{(i == 0 ? "blocked" : "completed")}}', {{(i == 0 ? "'model_runtime_unavailable'" : "NULL")}}, {{sensOutput}}, '{{Now}}', '{{Now}}');
          """;
      cmd.ExecuteNonQuery();
      if (i < 48)
      {
        cmd.CommandText = $$"""
            INSERT INTO effective_values (minnex_item_id, captured_at_precision, captured_at_source, canonical_chosen_by, shown_file_count, provenance, signature, fused_at)
            VALUES ('{{itemId}}', 'datetime', 'camera', 'score', 1, jsonb('{}'), 'sig{{i}}', '{{Now}}');
            """;
        cmd.ExecuteNonQuery();
      }
    }

    cmd.CommandText = "ANALYZE;";
    cmd.ExecuteNonQuery();
    tx.Commit();
  }

  private static void VerifyImportTracksProgressO1AndJobProfileAndSummaryRead()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    SeedPopulatedScaleFixture(database);

    // 1. ImportTracks.Progress uses O(1) PRIMARY KEY seek on job_subtasks and never touches job_subtask_items.
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      AssertPlan(
          connection,
          "12. ImportTracks.Progress O(1) job_subtasks PK lookup",
          "SELECT total_items, completed_items, failed_items FROM job_subtasks WHERE id = 'subtask_scale_discovery';",
          mustContain: new[] { "SEARCH job_subtasks USING INDEX sqlite_autoindex_job_subtasks_1" },
          forbidTableScanOn: ScaledTables,
          forbidTempBTree: true);

      Execute(database.Path, """
          INSERT OR REPLACE INTO job_subtasks (
              id, job_id, stage_id, display_name, state,
              total_items, completed_items, failed_items, blocked_items, created_at)
          VALUES (
              'subtask_job_scale_read_tracks', 'job_scale', 'read_tracks', 'Read tracks', 'running',
              250, 180, 7, 0, '2026-06-01T12:00:00.000Z');
          """);
      var progress = ImportTracks.Progress(connection, "job_scale", "read_tracks");
      Require(progress.Files == 250 && progress.Read == 180 && progress.Failed == 7,
          $"ImportTracks.Progress should read job_subtasks counters (got files={progress.Files}, read={progress.Read}, failed={progress.Failed}).");
    }

    // 2. PipelineRestQueryService.ListJobs includes profile so /api/app/jobs always carries profile and speed.
    Execute(database.Path, "UPDATE jobs SET profile = 'full' WHERE id = 'job_scale';");
    var listed = new PipelineRestQueryService(database.Path).ListJobs(new PipelineJobListQuery(Array.Empty<string>(), null, null, 20, 0));
    var scaleRow = listed.Jobs.Single(job => job.JobId == "job_scale");
    Require(scaleRow.Profile == "full", $"ListJobs must return job profile (got '{scaleRow.Profile}').");
    Require(AddPhotosEndpoints.SpeedOf(scaleRow.Profile) == "fast", "SpeedOf('full') maps to 'fast'.");

    // 3. ImportDigestService.Summary includes read count so 0 ms modal render never shows 0 read.
    var digestService = new ImportDigestService(database.Path);
    var fullDigest = digestService.TalliesIfNewer("job_scale", -1, out _);
    var summary = digestService.Summary("job_scale");
    Require(fullDigest is not null && summary is not null, "ImportDigestService should read and summarize job_scale.");
    Require(summary!.ContainsKey("read") && summary["read"]?.GetValue<long>() == fullDigest!["read"]?.GetValue<long>(),
        $"ImportDigestService.Summary must include 'read' matching the full digest (summary={summary.ToJsonString()}).");
  }

  private static void AssertPlan(
      SqliteConnection connection,
      string label,
      string sql,
      string[] mustContain,
      string[] forbidTableScanOn,
      bool forbidTempBTree = false)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + sql;
    var lines = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        lines.Add(reader.GetString(3));
      }
    }

    var plan = string.Join(" | ", lines);
    Console.WriteLine($"[EQP] {label}: {plan}");

    foreach (var expected in mustContain)
    {
      Require(plan.Contains(expected, StringComparison.Ordinal), $"{label}: expected plan to contain '{expected}'. Actual: {plan}");
    }

    foreach (var table in forbidTableScanOn)
    {
      foreach (var line in lines)
      {
        var isFullTableScan = line.Contains($"SCAN {table}", StringComparison.Ordinal)
            && !line.Contains("USING COVERING INDEX", StringComparison.Ordinal)
            && !line.Contains("USING INDEX", StringComparison.Ordinal);
        Require(!isFullTableScan, $"{label}: forbidden full-table SCAN on '{table}'. Actual: {plan}");
      }
    }

    if (forbidTempBTree)
    {
      Require(!plan.Contains("TEMP B-TREE", StringComparison.Ordinal), $"{label}: unexpected TEMP B-TREE. Actual: {plan}");
    }
  }

  private static StageContract Stage(StageId id, FieldName requires, FieldName produces) => new(
      id,
      new[] { requires },
      new[] { produces },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      id.Value.Replace('_', ' '),
      $"Test stage {id.Value}.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true);

  private static void Execute(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static T Scalar<T>(string databasePath, string sql) => FingerprintRepositoryTestSupport.Scalar<T>(databasePath, sql);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
