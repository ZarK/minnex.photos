using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The effective values of one minnex item as stored, with what bursts and lending read of it.</summary>
internal sealed record StoredEffectiveValues(
    string MinnexItemId,
    string? CapturedAtLocal,
    int? CapturedAtOffset,
    string CapturedAtPrecision,
    string CapturedAtSource,
    string? CapturedAtFrom,
    long? SortKey,
    string? CameraMoment,
    int? CameraMomentOffset,
    string? DeviceLabel,
    bool IsVideo,
    double? Latitude,
    double? Longitude,
    string? LocationSource,
    string Signature);

/// <summary>
/// What fusion reads of the library and writes back: the file copies of minnex items with their
/// resolved values and copy facts, the user's decisions about them, the look-alikes that can lend
/// a time, and the merged and effective values.
/// </summary>
internal static class FusionStore
{
  private const string ResolutionColumns = """
      res.captured_at, res.captured_at_precision, res.captured_at_timezone, res.latitude, res.longitude, res.altitude,
      res.camera_make, res.camera_model, res.lens_model, res.width, res.height, res.aspect_ratio, res.duration_seconds,
      res.orientation, res.mime_type, res.title, res.description, res.keywords, res.aperture, res.exposure_time, res.iso,
      res.focal_length, res.flash_fired, res.display_name
      """;

  /// <summary>
  /// The file copies of minnex items, keyed by minnex item id, each with its resolved values, its
  /// complete content hash and whether the user set it aside. Copy facts are left for the caller.
  /// </summary>
  public static Dictionary<string, List<FusionCopy>> ReadCopies(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"""
        SELECT c.minnex_item_id, c.id, c.active_revision_id, c.state, c.capture_role, c.first_seen_at, c.relative_path, c.file_format,
               COALESCE((SELECT r.state = 'damaged' FROM file_copy_revisions AS r WHERE r.file_copy_id = c.id ORDER BY r.seq DESC LIMIT 1), 0),
               CASE WHEN f.hash_status = 'complete' THEN f.content_hash_hex END,
               COALESCE(i.set_aside, 0),
               res.revision_id IS NOT NULL,
               {ResolutionColumns},
               EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = c.minnex_item_id AND m.canonical_file_copy_id = c.id),
               COALESCE((SELECT MAX(t.width, t.height) FROM thumbnail_artifacts AS t WHERE t.revision_id = c.active_revision_id AND t.size_tier = 'large'), 0),
               (SELECT t.decode_path FROM thumbnail_artifacts AS t WHERE t.revision_id = c.active_revision_id AND t.size_tier = 'large'),
               c.size,
               c.duplicate_quality_score,
               c.duplicate_score_breakdown,
               sf.root_name,
               sf.parent_folder_names
        FROM file_copies AS c
        JOIN source_folders AS sf ON sf.id = c.source_folder_id
        LEFT JOIN fingerprints AS f ON f.revision_id = c.active_revision_id
        LEFT JOIN file_copy_intent AS i ON i.file_copy_id = c.id
        LEFT JOIN file_copy_resolutions AS res ON res.revision_id = c.active_revision_id
        WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids))
        ORDER BY c.minnex_item_id, c.first_seen_at, c.id;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var copies = new Dictionary<string, List<FusionCopy>>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var minnexItemId = reader.GetString(0);
        if (!copies.TryGetValue(minnexItemId, out var list))
        {
          list = new List<FusionCopy>();
          copies[minnexItemId] = list;
        }

        var relativePath = reader.GetString(6);
        var rootName = reader.GetString(42);
        var parentNames = JsonSerializer.Deserialize<string[]>(reader.GetString(43)) ?? Array.Empty<string>();
        list.Add(new FusionCopy
        {
          FileCopyId = reader.GetString(1),
          RevisionId = Text(reader, 2),
          State = reader.GetString(3),
          CaptureRole = Text(reader, 4),
          FoundOrder = list.Count,
          RelativePath = relativePath,
          EvidencePath = PathKeys.EvidencePath(parentNames, rootName, relativePath),
          FileFormat = reader.GetString(7),
          Damaged = reader.GetInt64(8) == 1,
          ContentHash = Text(reader, 9),
          SetAside = reader.GetInt64(10) == 1,
          Values = reader.GetInt64(11) == 1 ? ReadValues(reader, 12) : null,
          Canonical = reader.GetInt64(36) == 1,
          PreviewLongEdge = reader.GetInt32(37),
          LargeDecodePath = Text(reader, 38),
          Size = reader.GetInt64(39),
          StoredScore = Real(reader, 40),
          StoredBreakdown = Text(reader, 41),
        });
      }
    }

    var multiCopies = copies.Values.Where(list => list.Count >= 2).SelectMany(list => list).ToArray();
    if (multiCopies.Length > 0)
    {
      var evidence = VisualCopyEvidence.Read(connection, multiCopies, transaction);
      foreach (var list in copies.Values)
      {
        if (list.Count < 2)
        {
          continue;
        }

        for (var i = 0; i < list.Count; i++)
        {
          if (evidence.TryGetValue(list[i].FileCopyId, out var copyEvidence))
          {
            list[i] = list[i] with { Evidence = copyEvidence };
          }
        }
      }
    }

    return copies;
  }

  private static ResolvedCopyValues ReadValues(SqliteDataReader reader, int first) => new(
      Text(reader, first),
      Text(reader, first + 1),
      Text(reader, first + 2),
      Real(reader, first + 3),
      Real(reader, first + 4),
      Real(reader, first + 5),
      Text(reader, first + 6),
      Text(reader, first + 7),
      Text(reader, first + 8),
      Integer(reader, first + 9),
      Integer(reader, first + 10),
      Real(reader, first + 11),
      Real(reader, first + 12),
      Integer(reader, first + 13),
      Text(reader, first + 14),
      Text(reader, first + 15),
      Text(reader, first + 16),
      Text(reader, first + 17),
      Real(reader, first + 18),
      Real(reader, first + 19),
      Integer(reader, first + 20),
      Real(reader, first + 21),
      Integer(reader, first + 22),
      reader.GetString(first + 23));

  /// <summary>The user's decisions that fusion applies to minnex items, keyed by minnex item id.</summary>
  public static Dictionary<string, FusionIntent> ReadIntents(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    var ids = JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal));
    var choices = new Dictionary<string, string>(StringComparer.Ordinal);
    var times = new Dictionary<string, UserCaptureTime>(StringComparer.Ordinal);
    var rejected = new HashSet<string>(StringComparer.Ordinal);
    var places = new Dictionary<string, UserPlace>(StringComparer.Ordinal);
    var scans = new HashSet<string>(StringComparer.Ordinal);
    var scanRejections = new HashSet<string>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.Parameters.AddWithValue("$ids", ids);
    command.CommandText = "SELECT minnex_item_id, file_copy_id FROM minnex_item_canonical_choices WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        choices[reader.GetString(0)] = reader.GetString(1);
      }
    }

    command.CommandText = """
        SELECT minnex_item_id, kind, local_datetime, date, precision, year, month, season, year_from, year_to, how,
               source_minnex_item_id, source_file_copy_id, age_person_id, age_months, sort_order
        FROM item_capture_time_intent
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var kind = reader.GetString(1);
        var rough = kind == "rough" ? RoughOf(Text(reader, 4)!, Integer(reader, 5), Integer(reader, 6), Text(reader, 7), Integer(reader, 8), Integer(reader, 9)).WithOrder(Integer(reader, 15) ?? 0) : null;
        times[reader.GetString(0)] = new UserCaptureTime(kind, Text(reader, 2), Text(reader, 3), rough, reader.GetString(10), Text(reader, 11), Text(reader, 12), Text(reader, 13), Integer(reader, 14), FromSort: !reader.IsDBNull(15));
      }
    }

    command.CommandText = "SELECT minnex_item_id FROM item_time_rejections WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rejected.Add(reader.GetString(0));
      }
    }

    command.CommandText = """
        SELECT minnex_item_id, latitude, longitude, place_id, user_place_id, how, source_file_copy_id, radius_m
        FROM item_place_intent
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        places[reader.GetString(0)] = new UserPlace(reader.GetDouble(1), reader.GetDouble(2), Text(reader, 3), Text(reader, 4), reader.GetString(5), Text(reader, 6), reader.IsDBNull(7) ? null : reader.GetDouble(7));
      }
    }

    command.CommandText = "SELECT minnex_item_id FROM item_scan_intent WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        scans.Add(reader.GetString(0));
      }
    }

    command.CommandText = "SELECT minnex_item_id FROM item_scan_rejections WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        scanRejections.Add(reader.GetString(0));
      }
    }

    var intents = new Dictionary<string, FusionIntent>(StringComparer.Ordinal);
    foreach (var id in minnexItemIds)
    {
      intents[id] = new FusionIntent(
          choices.GetValueOrDefault(id),
          times.GetValueOrDefault(id),
          rejected.Contains(id),
          places.GetValueOrDefault(id),
          scans.Contains(id),
          scanRejections.Contains(id));
    }

    return intents;
  }

  private static RoughDate RoughOf(string precision, int? year, int? month, string? season, int? fromYear, int? toYear) => precision switch
  {
    CapturePrecision.Month => RoughDate.OfMonth(year!.Value, month!.Value),
    CapturePrecision.Season => RoughDate.OfSeason(year!.Value, season!),
    CapturePrecision.Range => RoughDate.OfRange(fromYear!.Value, toYear!.Value),
    CapturePrecision.About => RoughDate.About(year!.Value),
    _ => RoughDate.OfYear(year!.Value),
  };

  /// <summary>The stored effective values of minnex items, keyed by minnex item id.</summary>
  public static Dictionary<string, StoredEffectiveValues> ReadEffective(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT minnex_item_id, captured_at_local, captured_at_offset, captured_at_precision, captured_at_source, captured_at_from,
               captured_at_sort_key, camera_moment, camera_moment_offset, device_label, is_video, latitude, longitude, location_source, signature
        FROM effective_values
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var values = new Dictionary<string, StoredEffectiveValues>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      values[reader.GetString(0)] = new StoredEffectiveValues(
          reader.GetString(0),
          Text(reader, 1),
          Integer(reader, 2),
          reader.GetString(3),
          reader.GetString(4),
          Text(reader, 5),
          reader.IsDBNull(6) ? null : reader.GetInt64(6),
          Text(reader, 7),
          Integer(reader, 8),
          Text(reader, 9),
          reader.GetInt64(10) == 1,
          Real(reader, 11),
          Real(reader, 12),
          Text(reader, 13),
          reader.GetString(14));
    }

    return values;
  }

  /// <summary>
  /// What a fusion pass read about a minnex item, to tell at commit whether it is still current:
  /// its file copies with their paths and the newest intent change about it or its file copies.
  /// The file copies are read as a JSON array of arrays, so a path with any character in it
  /// cannot read the same as other file copies.
  /// </summary>
  public static Dictionary<string, string> ReadVersions(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT m.id,
               (SELECT json_group_array(json_array(id, active_revision_id, state, relative_path) ORDER BY id)
                FROM file_copies WHERE minnex_item_id = m.id),
               (SELECT MAX(rowid) FROM intent_changes WHERE minnex_item_id = m.id),
               m.canonical_file_copy_id
        FROM minnex_items AS m
        WHERE m.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var versions = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      versions[reader.GetString(0)] = string.Create(
          CultureInfo.InvariantCulture,
          $"{Text(reader, 1)}#{(reader.IsDBNull(2) ? 0 : reader.GetInt64(2))}#{reader.GetString(3)}");
    }

    return versions;
  }

  /// <summary>
  /// Writes what fusion decided for one minnex item on the caller's command: the capture roles, the
  /// canonical copy, the merged values on the minnex item (its values come from fusion from then
  /// on) and its effective values. Returns the signature of the effective values.
  /// </summary>
  public static string Write(SqliteCommand command, MinnexItemService minnexItems, FusedItem item, IReadOnlyList<FusionCopy> copies, string currentCanonical, string now)
  {
    var byId = copies.ToDictionary(copy => copy.FileCopyId, StringComparer.Ordinal);
    foreach (var copy in copies)
    {
      var role = MinnexItemFusion.RoleName(item.Roles[copy.FileCopyId]);
      if (!string.Equals(role, copy.CaptureRole, StringComparison.Ordinal))
      {
        Execute(command, "UPDATE file_copies SET capture_role = $role WHERE id = $id;", ("$role", role), ("$id", copy.FileCopyId));
      }
    }

    foreach (var copy in copies)
    {
      var scored = item.Scores is not null && item.Scores.TryGetValue(copy.FileCopyId, out var scoring) ? scoring : null;
      double? score = scored?.Score;
      string? breakdown = scored is null ? null : VisualCopyScore.Breakdown(scored);
      if (!Nullable.Equals(score, copy.StoredScore) || !string.Equals(breakdown, copy.StoredBreakdown, StringComparison.Ordinal))
      {
        Execute(
            command,
            "UPDATE file_copies SET duplicate_quality_score = $score, duplicate_score_breakdown = $breakdown WHERE id = $id;",
            ("$score", score),
            ("$breakdown", breakdown),
            ("$id", copy.FileCopyId));
      }
    }

    if (item.Canonical.CanonicalFileCopyId != currentCanonical)
    {
      minnexItems.SetCanonicalCopy(command, item.MinnexItemId, item.Canonical.CanonicalFileCopyId, now);
    }

    WriteMergedValues(command, item, byId, now);
    var signature = Signature(item);
    WriteEffective(command, item, byId, signature, now);
    if (item.TimeZone is { } zone)
    {
      Execute(
          command,
          "INSERT INTO item_time_zones (minnex_item_id, zone) VALUES ($id, $zone) ON CONFLICT (minnex_item_id) DO UPDATE SET zone = excluded.zone WHERE zone <> excluded.zone;",
          ("$id", item.MinnexItemId),
          ("$zone", zone));
    }
    else
    {
      Execute(command, "DELETE FROM item_time_zones WHERE minnex_item_id = $id;", ("$id", item.MinnexItemId));
    }

    // The minnex items merged into this one have no values of their own any more.
    Execute(
        command,
        "DELETE FROM effective_values WHERE minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id);",
        ("$id", item.MinnexItemId));
    Execute(
        command,
        "DELETE FROM item_time_zones WHERE minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id);",
        ("$id", item.MinnexItemId));
    return signature;
  }

  private const string ShownAspectRatioSql = """
      COALESCE(
          (SELECT CAST(t.width AS REAL) / t.height FROM thumbnail_artifacts AS t WHERE t.revision_id = minnex_items.shown_revision_id AND t.size_tier = 'large'),
          $aspectRatio, aspect_ratio)
      """;

  private static (string? MimeType, double? AspectRatio) ShownFileColumns(FusionCopy canonical) =>
      (canonical.Values?.MimeType, canonical.Values?.AspectRatio);

  /// <summary>
  /// Writes only the visual copy of a minnex item and the columns that describe the picture or video shown:
  /// <c>canonical_file_copy_id</c>, <c>shown_revision_id</c>, <c>mime_type</c> and <c>aspect_ratio</c> on
  /// <c>minnex_items</c>, and <c>canonical_chosen_by</c>, <c>is_video</c> and <c>provenance.canonical</c> on
  /// <c>effective_values</c> when the item has been fused. No merged or effective value, signature or fusion time is
  /// changed. Returns true when any stored value changed.
  /// </summary>
  public static bool WriteShown(
      SqliteCommand command,
      MinnexItemService minnexItems,
      string minnexItemId,
      CanonicalCopyChoice choice,
      IReadOnlyList<FusionCopy> copies,
      string currentCanonical,
      string now)
  {
    var byId = copies.ToDictionary(copy => copy.FileCopyId, StringComparer.Ordinal);
    var canonicalCopy = byId[choice.CanonicalFileCopyId];
    var shownCopy = byId[choice.ShownFileCopyId];
    var changed = choice.CanonicalFileCopyId != currentCanonical;
    if (changed)
    {
      minnexItems.SetCanonicalCopy(command, minnexItemId, choice.CanonicalFileCopyId, now);
    }

    var (mimeType, aspectRatio) = ShownFileColumns(canonicalCopy);
    var itemRows = Execute(
        command,
        $"""
        UPDATE minnex_items
        SET mime_type = $mimeType,
            aspect_ratio = {ShownAspectRatioSql},
            updated_at = $now
        WHERE id = $id
          AND (mime_type IS NOT $mimeType OR aspect_ratio IS NOT {ShownAspectRatioSql});
        """,
        ("$mimeType", mimeType),
        ("$aspectRatio", aspectRatio),
        ("$now", now),
        ("$id", minnexItemId));
    changed |= itemRows > 0;

    var chosenBy = MinnexItemFusion.ChosenByName(choice.ChosenBy);
    var isVideo = MinnexItemFusion.IsVideo(shownCopy) ? 1 : 0;
    var canonicalJson = MinnexItemFusion.CanonicalProvenance(choice).ToJsonString();
    var effectiveRows = Execute(
        command,
        """
        UPDATE effective_values
        SET canonical_chosen_by = $chosenBy,
            is_video = $isVideo,
            provenance = jsonb_set(provenance, '$.canonical', json($canonical))
        WHERE minnex_item_id = $id
          AND (canonical_chosen_by IS NOT $chosenBy
               OR is_video IS NOT $isVideo
               OR json_extract(provenance, '$.canonical.fileCopyId') IS NOT $canonicalId
               OR json_extract(provenance, '$.canonical.chosenBy') IS NOT $chosenBy
               OR json_extract(provenance, '$.canonical.shownFileCopyId') IS NOT $shownId);
        """,
        ("$chosenBy", chosenBy),
        ("$isVideo", isVideo),
        ("$canonical", canonicalJson),
        ("$canonicalId", choice.CanonicalFileCopyId),
        ("$shownId", choice.ShownFileCopyId),
        ("$id", minnexItemId));
    return changed || effectiveRows > 0;
  }

  /// <summary>
  /// Writes the merged values of a minnex item, each from the file copy fusion chose for it: the type and the aspect
  /// ratio describe the picture shown and follow the canonical copy; the display name follows the chosen file name;
  /// titles, descriptions and keywords are read in the order the files were found; the file name and the folder are
  /// chosen from the paths of all file copies.
  /// </summary>
  private static void WriteMergedValues(SqliteCommand command, FusedItem item, IReadOnlyDictionary<string, FusionCopy> copies, string now)
  {
    ResolvedCopyValues? From(string? fileCopyId) => fileCopyId is null ? null : copies[fileCopyId].Values;
    var (mimeType, aspectRatio) = ShownFileColumns(copies[item.Canonical.CanonicalFileCopyId]);
    var displayName = copies[item.FileName.FromFileCopyId].Values?.DisplayName;
    var time = From(item.MergedTime?.CopyId);
    var position = From(item.Position?.FromFileCopyId);
    var pixels = From(item.PixelsFileCopyId);
    var duration = From(item.DurationFileCopyId);
    var settings = From(item.SettingsFileCopyId);
    var pool = copies.Values.Any(copy => !copy.SetAside) ? copies.Values.Where(copy => !copy.SetAside).ToArray() : copies.Values.ToArray();
    var ordered = pool.OrderBy(copy => copy.FoundOrder).ThenBy(copy => copy.FileCopyId, StringComparer.Ordinal).ToArray();
    Execute(
        command,
        $"""
        UPDATE minnex_items
        SET captured_at = $capturedAt, captured_at_precision = $precision, captured_at_timezone = $timezone,
            latitude = $latitude, longitude = $longitude, altitude = $altitude,
            camera_make = $make, camera_model = $model, lens_model = $lens,
            width = $width, height = $height, duration_seconds = $duration, orientation = $orientation, mime_type = $mimeType,
            title = $title, description = $description, keywords = $keywords,
            aperture = $aperture, exposure_time = $exposureTime, iso = $iso, focal_length = $focalLength, flash_fired = $flashFired,
            display_name = COALESCE($displayName, display_name),
            file_name = $fileName, folder = $folder,
            aspect_ratio = {ShownAspectRatioSql},
            values_from = 'fusion', updated_at = $now
        WHERE id = $id;
        """,
        ("$capturedAt", time?.CapturedAt),
        ("$precision", time?.CapturedAtPrecision),
        ("$timezone", time?.CapturedAtTimezone),
        ("$latitude", item.Position?.Value.Latitude),
        ("$longitude", item.Position?.Value.Longitude),
        ("$altitude", position?.Altitude),
        ("$make", item.Camera?.Value.Make),
        ("$model", item.Camera?.Value.Model),
        ("$lens", item.Camera?.Value.Lens),
        ("$width", pixels?.Width),
        ("$height", pixels?.Height),
        ("$duration", duration?.DurationSeconds),
        ("$orientation", pixels?.Orientation),
        ("$mimeType", mimeType),
        ("$title", Longest(ordered.Select(copy => copy.Values?.Title))),
        ("$description", Longest(ordered.Select(copy => copy.Values?.Description))),
        ("$keywords", KeywordUnion(ordered.Select(copy => copy.Values?.Keywords))),
        ("$aperture", settings?.Aperture),
        ("$exposureTime", settings?.ExposureTime),
        ("$iso", settings?.Iso),
        ("$focalLength", settings?.FocalLength),
        ("$flashFired", settings?.FlashFired),
        ("$displayName", displayName),
        ("$fileName", item.FileName.Value),
        ("$folder", item.Folder.Value),
        ("$aspectRatio", aspectRatio),
        ("$now", now),
        ("$id", item.MinnexItemId));
  }

  private static void WriteEffective(SqliteCommand command, FusedItem item, IReadOnlyDictionary<string, FusionCopy> copies, string signature, string now)
  {
    var time = item.Time;
    var rough = time.Rough is { } date ? JsonSerializer.Serialize(new
    {
      precision = date.Precision,
      year = date.Year,
      month = date.Month,
      season = date.Season,
      fromYear = date.FromYear,
      toYear = date.ToYear,
      agePersonId = time.RoughAgePersonId,
      ageMonths = time.RoughAgeMonths,
    }) : null;
    Execute(
        command,
        """
        INSERT INTO effective_values (
            minnex_item_id, captured_at_local, captured_at_offset, captured_at_precision, captured_at_source, captured_at_from,
            captured_at_sort_key, rough_date, folder_month_disagrees, subsecond, keep_date_only, camera_moment, camera_moment_offset,
            latitude, longitude, location_source, location_from, location_stand_in, device_label, is_video, is_scan,
            canonical_chosen_by, preservation_file_copy_id, shown_file_count, byte_identical_copies, set_aside_count, format_count,
            has_gps, provenance, signature, fused_at)
        VALUES (
            $id, $local, $offset, $precision, $source, $from, $sortKey, $rough, $folderMonth, $subsecond, $keepDateOnly,
            $cameraMoment, $cameraMomentOffset, $latitude, $longitude, $locationSource, $locationFrom, $locationStandIn,
            $deviceLabel, $isVideo, $isScan, $chosenBy, $preservation, $shownFiles, $byteIdentical, $setAside, $formats,
            $hasGps, jsonb($provenance), $signature, $now)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            captured_at_local = excluded.captured_at_local, captured_at_offset = excluded.captured_at_offset,
            captured_at_precision = excluded.captured_at_precision, captured_at_source = excluded.captured_at_source,
            captured_at_from = excluded.captured_at_from, captured_at_sort_key = excluded.captured_at_sort_key,
            rough_date = excluded.rough_date, folder_month_disagrees = excluded.folder_month_disagrees,
            subsecond = excluded.subsecond, keep_date_only = excluded.keep_date_only, camera_moment = excluded.camera_moment,
            camera_moment_offset = excluded.camera_moment_offset, latitude = excluded.latitude, longitude = excluded.longitude,
            location_source = excluded.location_source, location_from = excluded.location_from,
            location_stand_in = excluded.location_stand_in, device_label = excluded.device_label, is_video = excluded.is_video,
            is_scan = excluded.is_scan, canonical_chosen_by = excluded.canonical_chosen_by,
            preservation_file_copy_id = excluded.preservation_file_copy_id, shown_file_count = excluded.shown_file_count,
            byte_identical_copies = excluded.byte_identical_copies, set_aside_count = excluded.set_aside_count,
            format_count = excluded.format_count, has_gps = excluded.has_gps, provenance = excluded.provenance,
            signature = excluded.signature, fused_at = excluded.fused_at;
        """,
        ("$id", item.MinnexItemId),
        ("$local", time.Local),
        ("$offset", time.OffsetMinutes),
        ("$precision", time.Precision),
        ("$source", time.Source),
        ("$from", time.From),
        ("$sortKey", time.SortKey),
        ("$rough", rough),
        ("$folderMonth", time.FolderMonthDisagrees),
        ("$subsecond", time.Subsecond),
        ("$keepDateOnly", time.KeepDateOnly ? 1 : 0),
        ("$cameraMoment", item.CameraMoment),
        ("$cameraMomentOffset", item.CameraMomentOffset),
        ("$latitude", item.Location?.Latitude),
        ("$longitude", item.Location?.Longitude),
        ("$locationSource", item.Location?.Source),
        ("$locationFrom", item.Location?.From),
        ("$locationStandIn", item.Location?.StandIn == true ? 1 : 0),
        ("$deviceLabel", item.DeviceLabel),
        ("$isVideo", item.IsVideo ? 1 : 0),
        ("$isScan", item.IsScan ? 1 : 0),
        ("$chosenBy", MinnexItemFusion.ChosenByName(item.Canonical.ChosenBy)),
        ("$preservation", item.PreservationFileCopyId),
        ("$shownFiles", item.ShownFileCount),
        ("$byteIdentical", item.ByteIdenticalCopies ? 1 : 0),
        ("$setAside", item.SetAsideCount),
        ("$formats", item.FormatCount),
        ("$hasGps", item.Position is not null ? 1 : 0),
        ("$provenance", MinnexItemFusion.Provenance(item, copies).ToJsonString()),
        ("$signature", signature),
        ("$now", now));
  }

  /// <summary>
  /// A text that changes whenever a value the rest of the engine reads changes: the effective
  /// time and location, the canonical copy, the stack inputs, the file copy counts, the file name and the folder.
  /// </summary>
  public static string Signature(FusedItem item) => JsonSerializer.Serialize(new object?[]
  {
    item.Time.Local, item.Time.OffsetMinutes, item.Time.Precision, item.Time.Source, item.Time.From, item.Time.KeepDateOnly,
    item.Location?.Latitude, item.Location?.Longitude, item.Location?.Source, item.Location?.From,
    item.Canonical.CanonicalFileCopyId, item.Canonical.ChosenBy.ToString(), item.Canonical.ShownFileCopyId,
    item.CameraMoment, item.DeviceLabel, item.IsVideo, item.IsScan, item.ShownFileCount, item.ByteIdenticalCopies,
    item.SetAsideCount, item.FormatCount, item.Position is not null, item.TimeZone, item.FileName.Value, item.Folder.Value,
    item.Folder.Rule, item.Folder.RemovedSyncRoot,
  });

  /// <summary>The longest text among the copies' values, the first found on a tie; null when none has one.</summary>
  public static string? Longest(IEnumerable<string?> values)
  {
    string? longest = null;
    foreach (var value in values)
    {
      if (!string.IsNullOrWhiteSpace(value) && (longest is null || value.Trim().Length > longest.Length))
      {
        longest = value.Trim();
      }
    }

    return longest;
  }

  /// <summary>
  /// The keywords of every copy as one list: each keyword once, compared without letter case and
  /// with runs of white space as one space, in the order first met. Null when no copy has one.
  /// </summary>
  public static string? KeywordUnion(IEnumerable<string?> keywordLists)
  {
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var union = new List<string>();
    foreach (var list in keywordLists)
    {
      if (string.IsNullOrWhiteSpace(list))
      {
        continue;
      }

      string[] keywords;
      try
      {
        keywords = JsonSerializer.Deserialize<string[]>(list) ?? Array.Empty<string>();
      }
      catch (JsonException)
      {
        keywords = new[] { list };
      }

      foreach (var keyword in keywords)
      {
        var normalized = string.Join(' ', (keyword ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length > 0 && seen.Add(normalized))
        {
          union.Add(normalized);
        }
      }
    }

    return union.Count == 0 ? null : JsonSerializer.Serialize(union);
  }

  /// <summary>
  /// 1: rows derived for minnex items merged away are removed (a merge removes them since), and the days and trips
  /// made from items an import had not fused yet, or without items it fused, are made again.
  /// </summary>
  public const int RepairVersion = 1;

  /// <summary>
  /// Once per library, at startup in the background: removes the rows the engine derived for minnex items merged away,
  /// gives their faces to the survivors, and asks for the days and trips of the photos they touch, of the photos an
  /// import counted before it fused them, and of fused photos counted on no day, to be made again. Each read goes
  /// through an index from the few rows it repairs, except one pass over the day rows.
  /// </summary>
  public static void RequestStale(string databasePath, EngineDerivationRequests derivations)
  {
    ArgumentNullException.ThrowIfNull(derivations);
    var again = new HashSet<string>(StringComparer.Ordinal);
    Action requested;
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          CREATE TABLE IF NOT EXISTS derived_repairs (
              id INTEGER PRIMARY KEY CHECK (id = 1),
              version INTEGER NOT NULL
          );
          SELECT COALESCE((SELECT version FROM derived_repairs WHERE id = 1), 0);
          """;
      if ((long)command.ExecuteScalar()! >= RepairVersion)
      {
        return;
      }

      void Collect(string sql)
      {
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          again.Add(reader.GetString(0));
        }
      }

      // The survivors of items merged away that are still counted on a day: their day summaries take them off.
      Collect("""
          SELECT DISTINCT a.minnex_item_id FROM minnex_item_aliases AS a
          JOIN item_days AS d ON d.minnex_item_id = a.alias_id
          JOIN minnex_items AS m ON m.id = a.minnex_item_id AND m.state = 'active';
          """);
      // Items an import found and did not fuse, counted on a day or in a trip.
      Collect($"""
          SELECT n.minnex_item_id FROM ({Stories.StoryItems.NotFusedYet}) AS n
          JOIN minnex_items AS m ON m.id = n.minnex_item_id AND m.state = 'active'
          WHERE EXISTS (SELECT 1 FROM trip_items AS t WHERE t.minnex_item_id = n.minnex_item_id)
             OR EXISTS (SELECT 1 FROM item_days AS d WHERE d.minnex_item_id = n.minnex_item_id);
          """);
      // Fused items with a date that are counted on no day: an import stopped between fusing and summing up.
      Collect("""
          SELECT e.minnex_item_id FROM effective_values AS e
          JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
          WHERE e.captured_at_sort_key IS NOT NULL AND NOT EXISTS (SELECT 1 FROM item_days AS d WHERE d.minnex_item_id = e.minnex_item_id);
          """);

      var tables = MinnexItemService.ExistingTables(command, MinnexItemService.DerivedPerItem.Append("faces").Append(Stories.TripGoneItems.Table));
      if (tables.Contains(Stories.TripGoneItems.Table))
      {
        // The trips are found again around the points of the items merged away and in their trips.
        Stories.TripGoneItems.Note(command, "SELECT alias_id AS id FROM minnex_item_aliases");
      }

      foreach (var table in MinnexItemService.DerivedPerItem.Where(tables.Contains))
      {
        command.CommandText = $"DELETE FROM {table} WHERE minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases);";
        command.ExecuteNonQuery();
      }

      if (tables.Contains("item_inferred_places"))
      {
        command.CommandText = """
            UPDATE item_inferred_places SET from_minnex_item_id = (SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = from_minnex_item_id)
            WHERE from_minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases);
            """;
        command.ExecuteNonQuery();
      }

      if (tables.Contains("faces"))
      {
        command.CommandText = """
            UPDATE faces SET minnex_item_id = (SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = faces.minnex_item_id)
            WHERE minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases);
            """;
        command.ExecuteNonQuery();
      }

      // The request and the version are written together: a start that stops after the repair asks again.
      requested = derivations.Save(command, EngineDerivationRequests.DaysAndTrips, again, EngineReason.ForRules(EngineDerivationRequests.DaysAndTrips, "merged_photos", RepairVersion));
      command.CommandText = "INSERT INTO derived_repairs (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;";
      command.Parameters.AddWithValue("$version", RepairVersion);
      command.ExecuteNonQuery();
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }

    requested();
  }

  internal static int Execute(SqliteCommand command, string sql, params (string Name, object? Value)[] parameters)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var rows = command.ExecuteNonQuery();
    command.Parameters.Clear();
    return rows;
  }

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  private static double? Real(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

  private static int? Integer(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}
