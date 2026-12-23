using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A stored capture profile with the evidence version it was classified from and the zoom step its model's framing gives.</summary>
public sealed record StoredCaptureProfile(string RevisionId, int MappingVersion, int EvidenceVersion, CaptureProfile Profile, FrameSignals FrameSignals, double? ZoomStep);

/// <summary>
/// The capture products of file copy revisions: the capture profile and frame signals that
/// <c>classify_capture</c> writes, the capture time that <c>resolve_metadata</c> writes, and the 1x
/// framing per camera model that the framing sweep measures. Profiles and times are per revision;
/// a minnex item has those of the revision it shows.
/// </summary>
public static class CaptureProfileStore
{
  public const string ProfilesTable = "capture_profiles";
  public const string CaptureTimesTable = "file_copy_capture_times";

  private static readonly string[] Statements =
  {
    """
    -- What one revision's metadata says about its capture (classify_capture). The columns are the values filters and queries read; doc holds the whole profile as SQLite JSONB.
    CREATE TABLE IF NOT EXISTS capture_profiles (
            revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
            mapping_version INTEGER NOT NULL CHECK (mapping_version >= 1),
            evidence_version INTEGER NOT NULL CHECK (evidence_version >= 1),
            format TEXT NOT NULL,
            format_kind TEXT NOT NULL CHECK (format_kind IN ('photo', 'raw', 'video')),
            width INTEGER CHECK (width IS NULL OR width > 0),     -- After orientation
            height INTEGER CHECK (height IS NULL OR height > 0),
            make TEXT,
            model TEXT,                                           -- Without a leading make; the key of the 1x framing
            side TEXT CHECK (side IS NULL OR side IN ('front', 'back')),
            lens_class TEXT CHECK (lens_class IS NULL OR lens_class IN ('ultra_wide', 'main', 'telephoto', 'front')),
            lens_name TEXT,
            focal_35mm INTEGER,
            zoom_step REAL,                                       -- From focal_35mm and the model's 1x framing; null without one
            modes INTEGER NOT NULL DEFAULT 0,                     -- Bit set over CaptureModes.All
            origin_kind TEXT NOT NULL CHECK (origin_kind IN ('camera', 'screenshot', 'social', 'scan', 'none')),
            origin_app TEXT,
            camera_data INTEGER NOT NULL CHECK (camera_data IN (0, 1)),
            source_key TEXT NOT NULL,
            source_kind TEXT NOT NULL,
            duration_seconds REAL,
            frame_rate INTEGER,
            codec TEXT,
            doc BLOB NOT NULL CHECK (json_valid(doc, 4)),
            frame_signals BLOB NOT NULL CHECK (json_valid(frame_signals, 4)),
            classified_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_capture_profiles_framing ON capture_profiles(model, focal_35mm) WHERE lens_class = 'main' AND focal_35mm IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_capture_profiles_zoom ON capture_profiles(model) WHERE side = 'back' AND focal_35mm IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_capture_profiles_pixels ON capture_profiles(max(width, height), min(width, height), model, format_kind, width, height, revision_id) WHERE width IS NOT NULL AND height IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_capture_profiles_mapping ON capture_profiles(mapping_version);",
    "CREATE INDEX IF NOT EXISTS idx_capture_profiles_scan ON capture_profiles(revision_id) WHERE origin_kind = 'scan' OR source_kind = 'scan';",
    // The facets read a minnex item's profile through the revision it shows, and a pixel size's note counts the minnex items showing it.
    "CREATE INDEX IF NOT EXISTS idx_minnex_items_shown_revision ON minnex_items(shown_revision_id, id) WHERE state = 'active' AND shown_revision_id IS NOT NULL;",
    """
    -- The capture time one revision states (resolve_metadata), with the full precision set and its source, for the fusion of a minnex item's file copies.
    CREATE TABLE IF NOT EXISTS file_copy_capture_times (
            revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
            local_time TEXT,                                      -- Wall-clock time with the real fraction; a day for 'date'; the representative moment of a rough date
            offset_minutes INTEGER,
            is_utc INTEGER NOT NULL CHECK (is_utc IN (0, 1)),
            precision TEXT NOT NULL CHECK (precision IN ('datetime', 'date', 'month', 'season', 'year', 'range', 'about', 'unknown')),
            source TEXT NOT NULL CHECK (source IN ('camera', 'sidecar', 'file_name', 'folder', 'file_date', 'user', 'copy', 'none')),
            source_key TEXT,
            stand_in INTEGER NOT NULL CHECK (stand_in IN (0, 1)),
            subsecond TEXT,
            folder_month TEXT,                                    -- A yyyy/MM/ folder in the path that disagrees with the date
            resolved_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_capture_times_path_source ON file_copy_capture_times(revision_id) WHERE source IN ('file_name', 'folder');",
    """
    -- The 1x framing of each camera model (the 35 mm equivalent its main lens shows as 1x), measured over the library.
    CREATE TABLE IF NOT EXISTS camera_framings (
            model TEXT PRIMARY KEY,
            framing INTEGER NOT NULL CHECK (framing > 0),
            sample_count INTEGER NOT NULL CHECK (sample_count >= 1),
            source TEXT NOT NULL CHECK (source IN ('measured', 'known')),
            measured_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
  };

  public static LibrarySchemaPart SchemaPart { get; } = new("capture", Statements, Seed: command =>
  {
    LibrarySchema.EnsureIndex(
        command,
        "idx_capture_profiles_pixels",
        "width, height, revision_id",
        "CREATE INDEX IF NOT EXISTS idx_capture_profiles_pixels ON capture_profiles(max(width, height), min(width, height), model, format_kind, width, height, revision_id) WHERE width IS NOT NULL AND height IS NOT NULL;");
    LibrarySchema.EnsureIndex(
        command,
        "idx_minnex_items_shown_revision",
        "WHERE state = 'active'",
        "CREATE INDEX IF NOT EXISTS idx_minnex_items_shown_revision ON minnex_items(shown_revision_id, id) WHERE state = 'active' AND shown_revision_id IS NOT NULL;");
    LibrarySchema.EnsureIndex(
        command,
        "idx_capture_profiles_scan",
        "origin_kind = 'scan' OR source_kind = 'scan'",
        "CREATE INDEX IF NOT EXISTS idx_capture_profiles_scan ON capture_profiles(revision_id) WHERE origin_kind = 'scan' OR source_kind = 'scan';");
    LibrarySchema.EnsureTableCheck(command, CaptureTimesTable, "'sidecar'", Statements);
  }, RevisionTables: new[] { ProfilesTable, CaptureTimesTable });

  /// <summary>The bit of a mode in the <c>modes</c> column; -1 for an unknown mode.</summary>
  public static int ModeBit(string mode)
  {
    for (var index = 0; index < CaptureModes.All.Count; index++)
    {
      if (CaptureModes.All[index] == mode)
      {
        return index;
      }
    }

    return -1;
  }

  /// <summary>The bit set of a profile's modes.</summary>
  public static long ModeBits(IEnumerable<string> modes)
  {
    ArgumentNullException.ThrowIfNull(modes);
    var bits = 0L;
    foreach (var mode in modes)
    {
      if (ModeBit(mode) is >= 0 and var bit)
      {
        bits |= 1L << bit;
      }
    }

    return bits;
  }

  /// <summary>The modes of a bit set, in the order of <see cref="CaptureModes.All"/>.</summary>
  public static IReadOnlyList<string> ModesOf(long bits) =>
      CaptureModes.All.Where((_, index) => (bits & (1L << index)) != 0).ToArray();

  /// <summary>
  /// Writes the profile and frame signals of one revision inside the caller's write transaction,
  /// replacing earlier ones. The zoom step follows the stored framing of the profile's model.
  /// </summary>
  public static void Upsert(SqliteCommand command, string revisionId, int evidenceVersion, CaptureProfile profile, FrameSignals frameSignals, string classifiedAt)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    ArgumentNullException.ThrowIfNull(profile);
    ArgumentNullException.ThrowIfNull(frameSignals);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO capture_profiles (
            revision_id, mapping_version, evidence_version, format, format_kind, width, height, make, model, side, lens_class,
            lens_name, focal_35mm, zoom_step, modes, origin_kind, origin_app, camera_data, source_key, source_kind,
            duration_seconds, frame_rate, codec, doc, frame_signals, classified_at)
        VALUES (
            $revisionId, $mappingVersion, $evidenceVersion, $format, $formatKind, $width, $height, $make, $model, $side, $lensClass,
            $lensName, $focal, NULL, $modes, $originKind, $originApp, $cameraData, $sourceKey, $sourceKind,
            $duration, $fps, $codec, jsonb($doc), jsonb($frameSignals), $classifiedAt)
        ON CONFLICT (revision_id) DO UPDATE SET
            mapping_version = excluded.mapping_version, evidence_version = excluded.evidence_version, format = excluded.format,
            format_kind = excluded.format_kind, width = excluded.width, height = excluded.height, make = excluded.make,
            model = excluded.model, side = excluded.side, lens_class = excluded.lens_class, lens_name = excluded.lens_name,
            focal_35mm = excluded.focal_35mm, modes = excluded.modes, origin_kind = excluded.origin_kind,
            origin_app = excluded.origin_app, camera_data = excluded.camera_data, source_key = excluded.source_key,
            source_kind = excluded.source_kind, duration_seconds = excluded.duration_seconds, frame_rate = excluded.frame_rate,
            codec = excluded.codec, doc = excluded.doc, frame_signals = excluded.frame_signals, classified_at = excluded.classified_at;
        UPDATE capture_profiles
        SET zoom_step = CASE WHEN side = 'back' AND focal_35mm IS NOT NULL
            THEN (SELECT {ZoomStepSql} FROM camera_framings AS f WHERE f.model = capture_profiles.model) END
        WHERE revision_id = $revisionId;
        """.Replace("{ZoomStepSql}", ZoomStepSql, StringComparison.Ordinal);
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$mappingVersion", profile.MappingVersion);
    command.Parameters.AddWithValue("$evidenceVersion", evidenceVersion);
    command.Parameters.AddWithValue("$format", profile.Format);
    command.Parameters.AddWithValue("$formatKind", profile.FormatKind);
    command.Parameters.AddWithValue("$width", profile.Pixels is { Length: 2 } pixels ? pixels[0] : DBNull.Value);
    command.Parameters.AddWithValue("$height", profile.Pixels is { Length: 2 } both ? both[1] : DBNull.Value);
    command.Parameters.AddWithValue("$make", Db(profile.Make));
    command.Parameters.AddWithValue("$model", Db(profile.Model));
    command.Parameters.AddWithValue("$side", Db(profile.Side));
    command.Parameters.AddWithValue("$lensClass", Db(profile.LensClass));
    command.Parameters.AddWithValue("$lensName", Db(profile.LensName));
    command.Parameters.AddWithValue("$focal", profile.Focal35mm is { } focal ? focal : DBNull.Value);
    command.Parameters.AddWithValue("$modes", ModeBits(profile.Modes));
    command.Parameters.AddWithValue("$originKind", profile.OriginKind);
    command.Parameters.AddWithValue("$originApp", Db(profile.OriginApp));
    command.Parameters.AddWithValue("$cameraData", profile.CameraData ? 1 : 0);
    command.Parameters.AddWithValue("$sourceKey", profile.SourceKey);
    command.Parameters.AddWithValue("$sourceKind", profile.SourceKind);
    command.Parameters.AddWithValue("$duration", profile.Video?.DurationSeconds is { } duration ? duration : DBNull.Value);
    command.Parameters.AddWithValue("$fps", profile.Video?.FramesPerSecond is { } fps ? fps : DBNull.Value);
    command.Parameters.AddWithValue("$codec", Db(profile.Video?.Codec));
    command.Parameters.AddWithValue("$doc", CaptureProfiles.Serialize(profile));
    command.Parameters.AddWithValue("$frameSignals", FrameSignalReader.Serialize(frameSignals));
    command.Parameters.AddWithValue("$classifiedAt", classifiedAt);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    CaptureFacetSource.NoteProfileMutation();
  }

  /// <summary>
  /// The zoom step of a profile row over framing row <c>f</c>, as SQL: the 35 mm value over the
  /// framing, snapped at the breaks of <see cref="CameraFramings.ZoomStep(double, double)"/>.
  /// </summary>
  private const string ZoomStepSql = """
      CASE
        WHEN capture_profiles.focal_35mm * 1.0 / f.framing < 0.75 THEN 0.5
        WHEN capture_profiles.focal_35mm * 1.0 / f.framing < 1.4 THEN 1
        WHEN capture_profiles.focal_35mm * 1.0 / f.framing < 2.5 THEN 2
        WHEN capture_profiles.focal_35mm * 1.0 / f.framing < 4 THEN 3
        WHEN capture_profiles.focal_35mm * 1.0 / f.framing < 7 THEN 5
        ELSE 10 END
      """;

  /// <summary>The mapping and evidence versions of stored profiles, keyed by revision id.</summary>
  public static IReadOnlyDictionary<string, (int MappingVersion, int EvidenceVersion)> ReadVersions(SqliteConnection connection, IEnumerable<string> revisionIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(revisionIds);
    var versions = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT revision_id, mapping_version, evidence_version FROM capture_profiles
        WHERE revision_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(revisionIds.Distinct(StringComparer.Ordinal)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      versions[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2));
    }

    return versions;
  }

  /// <summary>The stored profiles of the given revisions, keyed by revision id; revisions without one are left out.</summary>
  public static IReadOnlyDictionary<string, StoredCaptureProfile> Read(SqliteConnection connection, IEnumerable<string> revisionIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(revisionIds);
    var profiles = new Dictionary<string, StoredCaptureProfile>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT revision_id, mapping_version, evidence_version, json(doc), json(frame_signals), zoom_step FROM capture_profiles
        WHERE revision_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(revisionIds.Distinct(StringComparer.Ordinal)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var revisionId = reader.GetString(0);
      profiles[revisionId] = new StoredCaptureProfile(
          revisionId,
          reader.GetInt32(1),
          reader.GetInt32(2),
          CaptureProfiles.Deserialize(reader.GetString(3)),
          JsonSerializer.Deserialize<FrameSignals>(reader.GetString(4)) ?? throw new JsonException("The frame signals document is empty."),
          reader.IsDBNull(5) ? null : reader.GetDouble(5));
    }

    return profiles;
  }

  /// <summary>The frame signals of the given revisions, keyed by revision id.</summary>
  public static IReadOnlyDictionary<string, FrameSignals> ReadFrameSignals(SqliteConnection connection, IEnumerable<string> revisionIds) =>
      Read(connection, revisionIds).ToDictionary(entry => entry.Key, entry => entry.Value.FrameSignals, StringComparer.Ordinal);

  /// <summary>
  /// Revisions of present file copies whose profile a mapping of another version classified, at
  /// most <paramref name="limit"/>: the work of a re-run after <see cref="CaptureProfiles.MappingVersion"/> changed.
  /// </summary>
  public static IReadOnlyList<string> StaleRevisions(SqliteConnection connection, int limit)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.revision_id
        FROM (
            SELECT revision_id FROM capture_profiles WHERE mapping_version < $version
            UNION ALL
            SELECT revision_id FROM capture_profiles WHERE mapping_version > $version
        ) AS p
        JOIN file_copies AS c ON c.active_revision_id = p.revision_id
        LIMIT $limit;
        """;
    command.Parameters.AddWithValue("$version", CaptureProfiles.MappingVersion);
    command.Parameters.AddWithValue("$limit", limit);
    using var reader = command.ExecuteReader();
    var revisions = new List<string>();
    while (reader.Read())
    {
      revisions.Add(reader.GetString(0));
    }

    return revisions;
  }

  /// <summary>Writes the capture time one revision states, inside the caller's write transaction.</summary>
  public static void UpsertCaptureTime(SqliteCommand command, string revisionId, FileCaptureTime time, string resolvedAt)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    ArgumentNullException.ThrowIfNull(time);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO file_copy_capture_times (revision_id, local_time, offset_minutes, is_utc, precision, source, source_key, stand_in, subsecond, folder_month, resolved_at)
        VALUES ($revisionId, $local, $offset, $isUtc, $precision, $source, $sourceKey, $standIn, $subsecond, $folderMonth, $resolvedAt)
        ON CONFLICT (revision_id) DO UPDATE SET
            local_time = excluded.local_time, offset_minutes = excluded.offset_minutes, is_utc = excluded.is_utc,
            precision = excluded.precision, source = excluded.source, source_key = excluded.source_key,
            stand_in = excluded.stand_in, subsecond = excluded.subsecond, folder_month = excluded.folder_month,
            resolved_at = excluded.resolved_at;
        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$local", Db(time.Local));
    command.Parameters.AddWithValue("$offset", time.OffsetMinutes is { } offset ? offset : DBNull.Value);
    command.Parameters.AddWithValue("$isUtc", time.IsUtc ? 1 : 0);
    command.Parameters.AddWithValue("$precision", time.Precision);
    command.Parameters.AddWithValue("$source", time.Source);
    command.Parameters.AddWithValue("$sourceKey", Db(time.SourceKey));
    command.Parameters.AddWithValue("$standIn", time.StandIn ? 1 : 0);
    command.Parameters.AddWithValue("$subsecond", Db(time.Subsecond));
    command.Parameters.AddWithValue("$folderMonth", Db(time.FolderMonth));
    command.Parameters.AddWithValue("$resolvedAt", resolvedAt);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The capture times of the given revisions, keyed by revision id; revisions without one are left out.</summary>
  public static IReadOnlyDictionary<string, FileCaptureTime> ReadCaptureTimes(SqliteConnection connection, IEnumerable<string> revisionIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(revisionIds);
    var times = new Dictionary<string, FileCaptureTime>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT revision_id, local_time, offset_minutes, is_utc, precision, source, source_key, stand_in, subsecond, folder_month
        FROM file_copy_capture_times
        WHERE revision_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(revisionIds.Distinct(StringComparer.Ordinal)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      times[reader.GetString(0)] = new FileCaptureTime(
          reader.IsDBNull(1) ? null : reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetInt32(2),
          reader.GetInt32(3) == 1,
          reader.GetString(4),
          reader.GetString(5),
          reader.IsDBNull(6) ? null : reader.GetString(6),
          reader.GetInt32(7) == 1,
          reader.IsDBNull(8) ? null : reader.GetString(8),
          reader.IsDBNull(9) ? null : reader.GetString(9));
    }

    return times;
  }

  /// <summary>The main-lens 35 mm histogram of each given model over the active revisions of present file copies.</summary>
  public static IReadOnlyDictionary<string, Dictionary<int, int>> ReadFramingHistograms(SqliteCommand command, IEnumerable<string> models)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(models);
    var histograms = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
    command.Parameters.Clear();
    command.CommandText = """
        SELECT p.model, p.focal_35mm, COUNT(*)
        FROM capture_profiles AS p INDEXED BY idx_capture_profiles_framing
        WHERE p.model IN (SELECT value FROM json_each($models)) AND p.lens_class = 'main' AND p.focal_35mm IS NOT NULL
          AND EXISTS (SELECT 1 FROM file_copies AS c WHERE c.active_revision_id = p.revision_id AND c.state = 'present')
        GROUP BY p.model, p.focal_35mm;
        """;
    command.Parameters.AddWithValue("$models", JsonSerializer.Serialize(models.Distinct(StringComparer.Ordinal)));
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var model = reader.GetString(0);
        if (!histograms.TryGetValue(model, out var histogram))
        {
          histogram = new Dictionary<int, int>();
          histograms[model] = histogram;
        }

        histogram[reader.GetInt32(1)] = reader.GetInt32(2);
      }
    }

    command.Parameters.Clear();
    return histograms;
  }

  /// <summary>
  /// Stores the framing of a model (or removes it when <paramref name="framing"/> is null) and, when
  /// <paramref name="framingChanged"/>, sets the zoom step of every back-camera profile of that
  /// model. Returns the minnex items showing a revision whose zoom step changed.
  /// </summary>
  public static IReadOnlyList<string> ApplyFraming(SqliteCommand command, string model, CameraFraming? framing, string measuredAt, bool framingChanged = true)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(model);
    command.Parameters.Clear();
    command.CommandText = framing is null
        ? "DELETE FROM camera_framings WHERE model = $model;"
        : """
          INSERT INTO camera_framings (model, framing, sample_count, source, measured_at)
          VALUES ($model, $framing, $samples, $source, $measuredAt)
          ON CONFLICT (model) DO UPDATE SET framing = excluded.framing, sample_count = excluded.sample_count,
              source = excluded.source, measured_at = excluded.measured_at;
          """;
    command.Parameters.AddWithValue("$model", model);
    if (framing is not null)
    {
      command.Parameters.AddWithValue("$framing", framing.Framing);
      command.Parameters.AddWithValue("$samples", framing.SampleCount);
      command.Parameters.AddWithValue("$source", framing.Source);
      command.Parameters.AddWithValue("$measuredAt", measuredAt);
    }

    command.ExecuteNonQuery();
    command.Parameters.Clear();
    if (!framingChanged)
    {
      return Array.Empty<string>();
    }

    command.CommandText = """
        UPDATE capture_profiles INDEXED BY idx_capture_profiles_zoom
        SET zoom_step = (SELECT {ZoomStepSql} FROM camera_framings AS f WHERE f.model = capture_profiles.model)
        WHERE model = $model AND side = 'back' AND focal_35mm IS NOT NULL
          AND zoom_step IS NOT (SELECT {ZoomStepSql} FROM camera_framings AS f WHERE f.model = capture_profiles.model)
        RETURNING revision_id;
        """.Replace("{ZoomStepSql}", ZoomStepSql, StringComparison.Ordinal);
    command.Parameters.AddWithValue("$model", model);
    var revisions = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        revisions.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return MinnexItemsShowing(command, revisions);
  }

  /// <summary>The stored framings of all models.</summary>
  public static IReadOnlyDictionary<string, CameraFraming> ReadFramings(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT model, framing, sample_count, source FROM camera_framings;";
    using var reader = command.ExecuteReader();
    var framings = new Dictionary<string, CameraFraming>(StringComparer.Ordinal);
    while (reader.Read())
    {
      framings[reader.GetString(0)] = new CameraFraming(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3));
    }

    return framings;
  }

  /// <summary>The minnex items that show one of the given revisions.</summary>
  public static IReadOnlyList<string> MinnexItemsShowing(SqliteCommand command, IReadOnlyCollection<string> revisionIds)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(revisionIds);
    if (revisionIds.Count == 0)
    {
      return Array.Empty<string>();
    }

    command.Parameters.Clear();
    command.CommandText = """
        SELECT DISTINCT m.id FROM minnex_items AS m INDEXED BY idx_minnex_items_shown_revision
        WHERE m.state = 'active' AND m.shown_revision_id IS NOT NULL
          AND m.shown_revision_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(revisionIds));
    var ids = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return ids;
  }

  /// <summary>
  /// Updates <c>effective_values.is_scan</c> for the given minnex items in the caller's transaction,
  /// applying user scan intent and scan rejections over capture-profile classification.
  /// </summary>
  public static void SyncEffectiveScan(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    if (minnexItemIds.Count == 0)
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'effective_values';";
    if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
    {
      return;
    }

    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'capture_profiles';";
    var hasProfiles = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    var profileScanSql = hasProfiles
        ? """
          CASE
              WHEN EXISTS (
                  SELECT 1
                  FROM minnex_items AS m
                  JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
                  WHERE m.id = effective_values.minnex_item_id
                    AND (p.origin_kind = 'scan' OR p.source_kind = 'scan'))
              THEN 1
              ELSE 0
          END
          """
        : "0";
    command.CommandText = $"""
        UPDATE effective_values
        SET is_scan = CASE
            WHEN EXISTS (SELECT 1 FROM item_scan_intent AS si WHERE si.minnex_item_id = effective_values.minnex_item_id) THEN 1
            WHEN EXISTS (SELECT 1 FROM item_scan_rejections AS sr WHERE sr.minnex_item_id = effective_values.minnex_item_id) THEN 0
            ELSE {profileScanSql}
        END
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  internal static string FormatZoom(double zoom) => zoom.ToString("0.#", CultureInfo.InvariantCulture);

  private static object Db(string? value) => value is null ? DBNull.Value : value;
}
