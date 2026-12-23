-- Frozen v0.9 forward-migration seed fixture.
-- DO NOT EDIT retroactively after v0.9 ships.
-- Seeds every core persisted domain: source folders, watched folders, items/copies/revisions,
-- derivatives, thumbnails, intent log, albums, people, family links, settings, and jobs.

INSERT OR IGNORE INTO schema_migrations (migration_id, applied_at_utc, description)
VALUES ('0001', '2026-12-01T10:00:00.000Z', 'The library schema');

-- Source folders & watched folders
INSERT INTO source_folders (id, name, root_name, ignores_case, parent_folder_names, retired_into_id, retired_prefix, created_at)
VALUES
  ('source_folder_00000000000000000000000000000001', 'Family Archive', 'Family Archive', 1, '["Pictures"]', NULL, NULL, '2026-12-01T10:01:00.000Z');

INSERT INTO source_folder_locations (source_folder_id, host_id, root_path, volume_id, file_system, id_reliability, last_connected_at, last_complete_scan_at)
VALUES
  ('source_folder_00000000000000000000000000000001', 'host-local', '/sample/Family Archive', 'vol-0001', 'apfs', 'strong', '2026-12-01T10:05:00.000Z', '2026-12-01T10:05:00.000Z');

INSERT INTO folder_watches (source_folder_id, every, checked_at, signature)
VALUES
  ('source_folder_00000000000000000000000000000001', 'daily', '2026-12-01T10:05:00.000Z', 'sig-v09-001');

-- Items, file copies, and revisions (includes active item, Unicode name, null GPS, and deleted edge case)
INSERT INTO minnex_items (
  id, state, deleted_at, canonical_file_copy_id, shown_revision_id, file_copy_count, all_copies_missing, has_user_intent,
  captured_at, captured_at_precision, captured_at_timezone, latitude, longitude, altitude,
  camera_make, camera_model, width, height, aspect_ratio, orientation, mime_type,
  title, description, keywords, display_name, file_name, folder, values_from, created_at, updated_at
)
VALUES
  (
    'minnex_item_00000000000000000000000000000001', 'active', NULL,
    'file_copy_00000000000000000000000000000001', 'file_copy_revision_00000000000000000000000000000001',
    1, 0, 1,
    '2025-07-14T18:22:10', 'datetime', '+02:00', 59.9139, 10.7522, 23.0,
    'ExampleCam', 'M1', 4000, 3000, 1.3333333, 1, 'image/jpeg',
    'Summer fjord view', 'Evening walk near the harbor.', '["summer","harbor"]',
    'Sommerfjord_01.jpg', 'Sommerfjord_01', '2025/Summer', 'fusion',
    '2026-12-01T10:02:00.000Z', '2026-12-01T10:04:00.000Z'
  ),
  (
    'minnex_item_00000000000000000000000000000002', 'deleted', '2026-12-01T10:03:00.000Z',
    'file_copy_00000000000000000000000000000002', NULL,
    1, 1, 0,
    NULL, 'unknown', NULL, NULL, NULL, NULL,
    NULL, NULL, NULL, NULL, NULL, NULL, 'image/png',
    NULL, NULL, NULL,
    'ÆØÅ_screenshot.png', NULL, '', 'resolution',
    '2026-12-01T10:02:30.000Z', '2026-12-01T10:03:00.000Z'
  );

INSERT INTO file_copies (
  id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id,
  state, availability, capture_role, size, modified_time, fs_volume_id, fs_file_id,
  active_revision_id, first_seen_at, state_changed_at
)
VALUES
  (
    'file_copy_00000000000000000000000000000001',
    'source_folder_00000000000000000000000000000001',
    '2025/Summer/Sommerfjord_01.jpg', '2025/summer', 'sommerfjord_01.jpg', 'jpeg',
    'minnex_item_00000000000000000000000000000001',
    'present', 'local', 'still', 4200000, 638880000000000000, 'vol-0001', '0000000000000042',
    'file_copy_revision_00000000000000000000000000000001',
    '2026-12-01T10:02:00.000Z', '2026-12-01T10:02:00.000Z'
  ),
  (
    'file_copy_00000000000000000000000000000002',
    'source_folder_00000000000000000000000000000001',
    'ÆØÅ_screenshot.png', '', 'æøå_screenshot.png', 'png',
    'minnex_item_00000000000000000000000000000002',
    'missing', 'cloud_only', NULL, 128000, 638880000000000000, NULL, NULL,
    NULL,
    '2026-12-01T10:02:30.000Z', '2026-12-01T10:03:00.000Z'
  );

INSERT INTO file_copy_revisions (
  id, file_copy_id, seq, state, size, modified_time, created_time, fs_file_id, observed_at, problem, bytes_checked_at, picture_checked_at
)
VALUES
  (
    'file_copy_revision_00000000000000000000000000000001',
    'file_copy_00000000000000000000000000000001',
    1, 'active', 4200000, 638880000000000000, 638880000000000000, '0000000000000042',
    '2026-12-01T10:02:00.000Z', NULL, '2026-12-01T10:02:01.000Z', '2026-12-01T10:02:02.000Z'
  );

-- Thumbnail artifact
INSERT INTO thumbnail_artifacts (
  id, revision_id, size_tier, file_path, width, height, file_size_bytes, format,
  generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage, content_sha256
)
VALUES
  (
    'thumb_00000000000000000000000000000001',
    'file_copy_revision_00000000000000000000000000000001',
    'medium', 'medium/0a/thumb_00000000000000000000000000000001.webp',
    512, 384, 24576, 'webp',
    '2026-12-01T10:02:05.000Z', 'derived_thumbnail', 'libvips-still', 'libvips-webp', 82,
    '{"maxEdge":512}', '{"revisionId":"file_copy_revision_00000000000000000000000000000001"}',
    '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef'
  );

-- Non-destructive photo derivative
INSERT INTO photo_derivatives (
  id, minnex_item_id, kind, recipe, source, generated, file_path, width, height, format, bytes, sha256, state, created_at, updated_at
)
VALUES
  (
    'deriv_00000000000000000000000000000001',
    'minnex_item_00000000000000000000000000000001',
    'edit',
    '{"version":1,"rotate":90,"exposure":0.25}',
    '{"revisionId":"file_copy_revision_00000000000000000000000000000001"}',
    1, 'derivatives/deriv_00000000000000000000000000000001.jpg',
    3000, 4000, 'jpeg', 3100000,
    'fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210',
    'active', '2026-12-01T10:04:00.000Z', '2026-12-01T10:04:00.000Z'
  );

-- Intent log
INSERT INTO intent_change_sets (
  id, command, action, label, surface, origin, group_id, session_id, reverts_change_set_id,
  derivations, trace_id, span_id, created_at, change_count
)
VALUES
  (
    'cs_00000000000000000000000000000001',
    'album.add_items', 'add', 'Added Summer fjord view to Summer 2025', 'albums', 'user',
    'grp_0001', 'sess_0001', NULL, '[]', NULL, NULL, '2026-12-01T10:04:30.000Z', 1
  );

INSERT INTO intent_changes (
  id, change_set_id, seq, actor, target_kind, target_id, target_id2, field,
  before, after, reason, minnex_item_id, person_id, displaced_change_id, reverts_change_id, reverted_by_change_id
)
VALUES
  (
    'chg_00000000000000000000000000000001',
    'cs_00000000000000000000000000000001', 1, 'user',
    'album_item', 'album_0001', 'minnex_item_00000000000000000000000000000001', 'member',
    'false', 'true', '{"source":"fixture"}',
    'minnex_item_00000000000000000000000000000001', NULL, NULL, NULL, NULL
  );

-- Albums & album folders
INSERT INTO album_folders (id, name, parent_id, position, state, source, apple_uuid, created_at, updated_at)
VALUES
  ('af_0001', 'Trips', NULL, 0, 'active', 'sidecar', NULL, '2026-12-01T10:04:10.000Z', '2026-12-01T10:04:10.000Z');

INSERT INTO albums (
  id, name, folder_id, position, kind, query, distance, group_by, layout, sort, sort_direction,
  state, source, apple_uuid, created_at, updated_at
)
VALUES
  (
    'album_0001', 'Summer 2025', 'af_0001', 0, 'fixed', NULL, NULL, NULL, 'grid', 'captured_at', 'asc',
    'active', 'sidecar', NULL, '2026-12-01T10:04:20.000Z', '2026-12-01T10:04:20.000Z'
  );

INSERT INTO album_items (album_id, minnex_item_id, added_at, added_from, change_id)
VALUES
  ('album_0001', 'minnex_item_00000000000000000000000000000001', '2026-12-01T10:04:30.000Z', 'save_form', 'chg_00000000000000000000000000000001');

-- People, pets & family links
INSERT INTO persons (
  id, name, sex, born, died, favourite, hidden, state, merged_into_person_id, portrait_face_id,
  kind, species, cover_minnex_item_id, created_by, created_at, updated_at
)
VALUES
  ('person_0001', 'Alex Example', 'f', '1990-05-12', NULL, 1, 0, 'active', NULL, NULL, NULL, NULL, NULL, 'user', '2026-12-01T10:04:40.000Z', '2026-12-01T10:04:40.000Z'),
  ('person_0002', 'Sam Example', 'm', '1988', NULL, 0, 0, 'active', NULL, NULL, NULL, NULL, NULL, 'user', '2026-12-01T10:04:41.000Z', '2026-12-01T10:04:41.000Z'),
  ('pet_0001', 'Milo', NULL, NULL, NULL, 1, 0, 'active', NULL, NULL, 'pet', 'dog', 'minnex_item_00000000000000000000000000000001', 'user', '2026-12-01T10:04:42.000Z', '2026-12-01T10:04:42.000Z');

INSERT INTO person_links (person_low_id, person_high_id, person_a_id, person_b_id, kind, how, reason, change_id)
VALUES
  ('person_0001', 'person_0002', 'person_0001', 'person_0002', 'partner', 'typed', NULL, 'chg_00000000000000000000000000000001');

-- Settings
INSERT INTO library_settings (key, value, change_id, updated_at)
VALUES
  ('language', '"en"', 'chg_00000000000000000000000000000001', '2026-12-01T10:04:50.000Z');

INSERT INTO host_settings (host_id, key, value, updated_at)
VALUES
  ('host-local', 'files.cacheKey', '"fixture-cache-key-v09"', '2026-12-01T10:04:50.000Z');

-- Completed job with historical completed items + one failed diagnostic item (for #322 pruning checks)
INSERT INTO jobs (
  id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config,
  created_at, started_at, completed_at, total_items, completed_items, failed_items, warning_count, error_count
)
VALUES
  (
    'job_v09_completed', 'import', 'Initial import', 'completed_with_errors',
    '["discovery"]', '[]', '{}', 'standard', '{}',
    '2026-12-01T10:00:00.000Z', '2026-12-01T10:00:01.000Z', '2026-12-01T10:05:00.000Z',
    3, 2, 1, 0, 1
  );

INSERT INTO job_subtasks (
  id, job_id, stage_id, display_name, execution_class, state,
  total_items, ready_items, queued_items, active_items, completed_items, failed_items, blocked_items,
  blocked_reasons, created_at, started_at, completed_at
)
VALUES
  (
    'subtask_v09_completed_discovery', 'job_v09_completed', 'discovery', 'Discovery',
    'streaming-item-worker', 'completed_with_errors',
    3, 0, 0, 0, 2, 1, 0, '{}',
    '2026-12-01T10:00:00.000Z', '2026-12-01T10:00:01.000Z', '2026-12-01T10:05:00.000Z'
  );

INSERT INTO job_subtask_items (
  id, subtask_id, job_id, file_path, minnex_item_id, item_index, state, error_message, created_at, completed_at
)
VALUES
  ('item_v09_done_1', 'subtask_v09_completed_discovery', 'job_v09_completed', '/sample/a.jpg', 'minnex_item_00000000000000000000000000000001', 0, 'completed', NULL, '2026-12-01T10:00:01.000Z', '2026-12-01T10:00:02.000Z'),
  ('item_v09_done_2', 'subtask_v09_completed_discovery', 'job_v09_completed', '/sample/b.jpg', NULL, 1, 'completed', NULL, '2026-12-01T10:00:01.000Z', '2026-12-01T10:00:03.000Z'),
  ('item_v09_fail_1', 'subtask_v09_completed_discovery', 'job_v09_completed', '/sample/bad.jpg', NULL, 2, 'failed', 'Undecodable image header', '2026-12-01T10:00:01.000Z', '2026-12-01T10:00:04.000Z');
