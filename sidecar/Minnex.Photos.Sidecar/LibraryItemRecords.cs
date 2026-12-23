// What the library feed reads about each minnex item from the library records: whether it is a tile
// of the grid, its effective capture time and location, and the values of its list row. The
// effective value is the user's value when there is one, else the value the minnex item holds from
// its file copies (resolved from the shown file copy, or merged across its copies once fused).

using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The effective capture time of a minnex item: the day and time of day where it was taken (local
/// wall-clock, never converted), the precision, and for a rough date the date the user gave.
/// </summary>
internal readonly record struct EffectiveCaptureTime(DateOnly? Day, TimeOnly? Time, byte Precision, RoughDate? Rough)
{
  public static EffectiveCaptureTime Undated => new(null, null, CapturePrecisionCodes.Unknown, null);

  /// <summary>The capture order key: rough dates sort at their representative moment.</summary>
  public long SortKey => Rough is { } rough
      ? CaptureSortKey.From(rough.OrderedMoment)
      : Day is { } day ? CaptureSortKey.From(day, Time) : CaptureSortKey.Undated;

  /// <summary>A stable key of the rough date, for the label table of the grid index; null when not rough.</summary>
  public string? RoughKey => Rough is not { } rough
      ? null
      : rough.Precision switch
      {
        CapturePrecision.Month => string.Create(CultureInfo.InvariantCulture, $"month:{rough.Year:D4}-{rough.Month:D2}"),
        CapturePrecision.Season => string.Create(CultureInfo.InvariantCulture, $"season:{rough.Year:D4}-{rough.Season}"),
        CapturePrecision.Year => string.Create(CultureInfo.InvariantCulture, $"year:{rough.Year:D4}"),
        CapturePrecision.Range => string.Create(CultureInfo.InvariantCulture, $"range:{rough.FromYear:D4}-{rough.ToYear:D4}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"about:{rough.Year:D4}"),
      };

  /// <summary>Adds the Dates value of this time to the batch and returns its id.</summary>
  public string AddDateLeaf(FacetIndexBatch batch)
  {
    if (Rough is { } rough)
    {
      var moment = rough.RepresentativeMoment;
      return rough.Precision == CapturePrecision.Month
          ? DateFacet.AddDayNotKnown(batch, moment.Year, moment.Month)
          : DateFacet.AddMonthNotKnown(batch, moment.Year);
    }

    return Day is { } day ? DateFacet.AddDay(batch, day) : DateFacet.AddNoDate(batch);
  }

  /// <summary>
  /// The effective time from the user's capture time intent, else from the value the minnex item
  /// holds. "Keep only the date" keeps the day of the held value.
  /// </summary>
  public static EffectiveCaptureTime Of(string? heldValue, string? heldPrecision, CaptureTimeIntent? intent)
  {
    var held = FromHeld(heldValue, heldPrecision);
    if (intent is not { } user)
    {
      return held;
    }

    switch (user.Kind)
    {
      case "datetime" when TryDateTime(user.LocalDateTime, out var moment):
        return new EffectiveCaptureTime(DateOnly.FromDateTime(moment), TimeOnly.FromDateTime(moment), CapturePrecisionCodes.Datetime, null);
      case "date" when TryDay(user.Date, out var day):
        return new EffectiveCaptureTime(day, null, CapturePrecisionCodes.Date, null);
      case "rough" when RoughOf(user) is { } rough:
        return new EffectiveCaptureTime(null, null, CapturePrecisionCodes.Of(rough.Precision), rough);
      case "date_kept" when held.Day is { } keptDay:
        return new EffectiveCaptureTime(keptDay, null, CapturePrecisionCodes.Date, null);
      default:
        return held;
    }
  }

  /// <summary>The short and long label of a rough date key, as the photo view and the rough groups show them.</summary>
  public static (string Short, string Long) LabelsOf(string roughKey)
  {
    var colon = roughKey.IndexOf(':', StringComparison.Ordinal);
    var kind = roughKey[..colon];
    var value = roughKey[(colon + 1)..];
    switch (kind)
    {
      case "month":
        var month = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(int.Parse(value[5..7], CultureInfo.InvariantCulture));
        return ($"{month} {value[..4]}", $"Sometime in {month} {value[..4]}");
      case "season":
        var season = value[5..];
        var seasonLabel = char.ToUpperInvariant(season[0]) + season[1..];
        return ($"{seasonLabel} {value[..4]}", $"{seasonLabel} {value[..4]}");
      case "year":
        return (value, $"Sometime in {value}");
      case "range":
        return ($"{value[..4]}–{value[5..]}", $"Between {value[..4]} and {value[5..]}");
      default:
        return ($"Around {value}", $"Around {value}");
    }
  }

  private static EffectiveCaptureTime FromHeld(string? value, string? precision)
  {
    if (string.IsNullOrWhiteSpace(value) || !TryDay(value.Length >= 10 ? value[..10] : value, out var day))
    {
      return Undated;
    }

    switch (precision)
    {
      case CapturePrecision.Month:
        return new EffectiveCaptureTime(null, null, CapturePrecisionCodes.Month, RoughDate.OfMonth(day.Year, day.Month));
      case CapturePrecision.Year or CapturePrecision.Season or CapturePrecision.Range or CapturePrecision.About:
        return new EffectiveCaptureTime(null, null, CapturePrecisionCodes.Year, RoughDate.OfYear(day.Year));
      case CapturePrecision.Date:
        return new EffectiveCaptureTime(day, null, CapturePrecisionCodes.Date, null);
      case CapturePrecision.Unknown:
        return Undated;
      default:
        return value.Length >= 19 && TryDateTime(value[..19], out var moment)
            ? new EffectiveCaptureTime(day, TimeOnly.FromDateTime(moment), CapturePrecisionCodes.Datetime, null)
            : new EffectiveCaptureTime(day, null, CapturePrecisionCodes.Date, null);
    }
  }

  private static RoughDate? RoughOf(CaptureTimeIntent user)
  {
    RoughDate? rough = user.Precision switch
    {
      CapturePrecision.Month when user.Year is { } year && user.Month is { } month => RoughDate.OfMonth(year, month),
      CapturePrecision.Season when user.Year is { } year && user.Season is { } season => RoughDate.OfSeason(year, season),
      CapturePrecision.Year when user.Year is { } year => RoughDate.OfYear(year),
      CapturePrecision.About when user.Year is { } year => RoughDate.About(year),
      CapturePrecision.Range when user.FromYear is { } from && user.ToYear is { } to => RoughDate.OfRange(from, to),
      _ => null,
    };
    return rough is not null && rough.Problem(DateTime.UtcNow.Year + 1) is null ? rough.WithOrder(user.SortOrder ?? 0) : null;
  }

  private static bool TryDay(string? text, out DateOnly day) =>
      DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

  private static bool TryDateTime(string? text, out DateTime moment) =>
      DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out moment);
}

/// <summary>A minnex item's capture time intent row (item_capture_time_intent).</summary>
internal sealed record CaptureTimeIntent(string Kind, string? LocalDateTime, string? Date, string? Precision, int? Year, int? Month, string? Season, int? FromYear, int? ToYear, int? SortOrder = null);

/// <summary>What the library feed reads about one minnex item.</summary>
/// <param name="IsTile">
/// Whether the minnex item shows as a tile: it is active, also when its files are missing, which its
/// tile marks, and its thumbnail exists or will not be made (the work failed, or no import makes it). A
/// photo an import found but has not finished, because the import runs, is paused or was stopped,
/// waits out of sight: only photos that came in whole show.
/// </param>
internal sealed record LibraryItemRecord(
    int Ordinal,
    string MinnexItemId,
    bool IsTile,
    bool WaitsForThumbnail,
    EffectiveCaptureTime Capture,
    LibraryRow Row,
    FileSortValues FileSort = default);

/// <summary>Reads minnex items for the library feed, by ordinal, by id or by ordinal range.</summary>
internal static class LibraryItemRecords
{
  private static readonly MediaFormatCatalog Formats = MediaFormatCatalog.CreateDefault();

  private const int FileSortColumnStart = 39;

  private static readonly string Columns = $"""
      m.ordinal, m.id, m.state, m.all_copies_missing, m.has_user_intent, m.shown_revision_id,
      m.captured_at, m.captured_at_precision, m.latitude, m.longitude, m.aspect_ratio, m.width, m.height, m.orientation, m.mime_type,
      shown.source_folder_id, shown.availability, shown.file_format,
      EXISTS (SELECT 1 FROM thumbnail_artifacts AS tier WHERE tier.revision_id = m.shown_revision_id AND tier.size_tier <> 'display'),
      (SELECT count(*) FROM file_copies AS copy WHERE copy.minnex_item_id = m.id AND (copy.capture_role IS NULL OR copy.capture_role IN ('still', 'processed_still'))),
      EXISTS (SELECT 1 FROM file_copies AS clip WHERE clip.minnex_item_id = m.id AND clip.capture_role = 'motion_clip'),
      (SELECT turn.quarter_turns FROM file_copy_intent AS turn WHERE turn.file_copy_id = shown.id),
      time.kind, time.local_datetime, time.date, time.precision, time.year, time.month, time.season, time.year_from, time.year_to,
      place.latitude, place.longitude,
      export.minnex_item_id,
      (SELECT lent.captured_at_local FROM effective_values AS lent WHERE lent.minnex_item_id = m.id AND lent.captured_at_source = 'copy'),
      EXISTS (SELECT 1 FROM file_copies AS gone WHERE gone.minnex_item_id = m.id AND gone.state = 'missing'),
      time.sort_order,
      fav.minnex_item_id,
      CASE
          WHEN scan_on.minnex_item_id IS NOT NULL THEN 1
          WHEN scan_off.minnex_item_id IS NOT NULL THEN 0
          WHEN eff_scan.minnex_item_id IS NOT NULL THEN eff_scan.is_scan
          WHEN scan_profile.origin_kind = 'scan' OR scan_profile.source_kind = 'scan' THEN 1
          ELSE 0
      END,
      {FileSorts.AllSelect}
      """;

  // A date a rough sort gave yields to a time of the photo's own, and an area is no position (OwnEvidence).
  private static readonly string Joins = $"""
      LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
      LEFT JOIN file_copies AS shown ON shown.id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
      LEFT JOIN item_capture_time_intent AS time ON time.minnex_item_id = m.id AND {OwnEvidence.TimeApplies("time", "m.id")}
      LEFT JOIN item_place_intent AS place ON place.minnex_item_id = m.id AND {OwnEvidence.Spot("place")}
      LEFT JOIN item_export_intent AS export ON export.minnex_item_id = m.id
      LEFT JOIN item_favorite_intent AS fav ON fav.minnex_item_id = m.id
      LEFT JOIN item_scan_intent AS scan_on ON scan_on.minnex_item_id = m.id
      LEFT JOIN item_scan_rejections AS scan_off ON scan_off.minnex_item_id = m.id
      LEFT JOIN effective_values AS eff_scan ON eff_scan.minnex_item_id = m.id
      LEFT JOIN capture_profiles AS scan_profile ON scan_profile.revision_id = m.shown_revision_id
      """;

  /// <summary>The minnex items with these ordinals that exist; an ordinal without a minnex item is left out.</summary>
  public static IReadOnlyList<LibraryItemRecord> ReadOrdinals(SqliteConnection connection, IReadOnlyCollection<int> ordinals)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT {Columns}
        FROM json_each($ordinals) AS wanted
        JOIN minnex_items AS m ON m.ordinal = wanted.value
        {Joins};
        """;
    command.Parameters.AddWithValue("$ordinals", JsonSerializer.Serialize(ordinals));
    return ReadAll(connection, command);
  }

  /// <summary>The minnex items with these ids that exist; an id of a retired or unknown minnex item is left out.</summary>
  public static IReadOnlyList<LibraryItemRecord> ReadIds(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT {Columns}
        FROM json_each($ids) AS wanted
        JOIN minnex_items AS m ON m.id = wanted.value
        {Joins};
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    return ReadAll(connection, command);
  }

  /// <summary>The minnex items whose ordinals lie from <paramref name="first"/> up to but not including <paramref name="end"/>.</summary>
  public static IReadOnlyList<LibraryItemRecord> ReadRange(SqliteConnection connection, int first, int end)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT {Columns}
        FROM minnex_items AS m
        {Joins}
        WHERE m.ordinal >= $first AND m.ordinal < $end
        ORDER BY m.ordinal;
        """;
    command.Parameters.AddWithValue("$first", first);
    command.Parameters.AddWithValue("$end", end);
    return ReadAll(connection, command);
  }

  /// <summary>The largest ordinal a minnex item has ever had, or 0 for a library without minnex items.</summary>
  public static int MaxOrdinal(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MAX(ordinal), 0) FROM minnex_items;";
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// A 64-bit key in minnex item id order, for minnex items with the same capture time: the first 16
  /// hex digits of a generated id, else the first 8 bytes after the id prefix.
  /// </summary>
  public static ulong IdOrder(string minnexItemId)
  {
    var key = minnexItemId.StartsWith(MinnexItems.IdPrefix, StringComparison.Ordinal) ? minnexItemId.AsSpan(MinnexItems.IdPrefix.Length) : minnexItemId.AsSpan();
    if (key.Length >= 16 && ulong.TryParse(key[..16], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) && IsLowerHex(key))
    {
      return hex;
    }

    ulong value = 0;
    for (var index = 0; index < 8; index++)
    {
      value = (value << 8) | (index < key.Length ? (byte)Math.Min((int)key[index], 255) : (byte)0);
    }

    return value;
  }

  private static bool IsLowerHex(ReadOnlySpan<char> key)
  {
    foreach (var character in key)
    {
      if (!char.IsAsciiHexDigitLower(character) && !char.IsAsciiDigit(character))
      {
        return false;
      }
    }

    return true;
  }

  private static IReadOnlyList<LibraryItemRecord> ReadAll(SqliteConnection connection, SqliteCommand command)
  {
    var records = new List<LibraryItemRecord>();
    var withoutTier = new List<(int Position, string RevisionId)>();
    var withTier = new List<(int Position, string RevisionId)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var record = Read(reader, out var needsWaitCheck);
        if (needsWaitCheck)
        {
          withoutTier.Add((records.Count, reader.GetString(5)));
        }
        else if (record.IsTile && !reader.IsDBNull(5))
        {
          withTier.Add((records.Count, reader.GetString(5)));
        }

        records.Add(record);
      }
    }

    // A file with its previews waits out of sight until its job decided whether it is a photo of its own or the same
    // photo as one the library has: it never shows beside that photo. A job that ended makes no decision, so a file it
    // left undecided shows as a photo of its own until the copy sweep or another import decides it.
    var deciding = withTier.Count > 0 ? UndecidedNearDuplicates.Revisions(connection, withTier.Select(entry => entry.RevisionId).Distinct().ToArray()) : null;
    foreach (var (position, revisionId) in deciding is { Count: > 0 } ? withTier : [])
    {
      if (deciding!.Contains(revisionId))
      {
        records[position] = records[position] with { IsTile = false, WaitsForThumbnail = true };
      }
    }

    if (withoutTier.Count > 0)
    {
      var waiting = RevisionsWaitingForThumbnails(connection, withoutTier.Select(entry => entry.RevisionId).Distinct().ToArray());
      foreach (var (position, revisionId) in withoutTier)
      {
        var record = records[position];
        var waits = waiting.Contains(revisionId);
        records[position] = record with { IsTile = !waits, WaitsForThumbnail = waits };
      }
    }

    return records;
  }

  /// <summary>
  /// The revisions that a job with thumbnails enabled has yet to make tiers for: a job that runs or is paused, or one
  /// that ended (stopped) with their thumbnail work still to do, whose photos wait until another import finishes them
  /// (or the import is undone). The thumbnail work still to do is gathered once, through the claim index of each job,
  /// not looked up per revision: a paused import with thousands of photos to go would scan its items once per photo.
  /// </summary>
  private static HashSet<string> RevisionsWaitingForThumbnails(SqliteConnection connection, IReadOnlyList<string> revisionIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT DISTINCT d.revision_id
        FROM json_each($revisions) AS wanted
        JOIN discovered_files AS d ON d.revision_id = wanted.value
        JOIN jobs AS j ON j.id = d.job_id
        WHERE EXISTS (SELECT 1 FROM json_each(j.enabled_stages) WHERE value = $stage)
          AND (j.state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled')
            OR (d.job_id, d.id) IN (
                SELECT pending.id, i.discovered_file_id
                FROM jobs AS pending
                JOIN job_subtask_items AS i ON i.subtask_id = 'subtask_' || pending.id || '_' || $stage
                  AND i.state IN ('ready', 'queued', 'active')));
        """;
    command.Parameters.AddWithValue("$revisions", JsonSerializer.Serialize(revisionIds));
    command.Parameters.AddWithValue("$stage", PipelineReferenceStages.GenerateThumbnailsStageId.Value);
    var waiting = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      waiting.Add(reader.GetString(0));
    }

    return waiting;
  }

  private static LibraryItemRecord Read(SqliteDataReader reader, out bool needsWaitCheck)
  {
    var ordinal = reader.GetInt32(0);
    var id = reader.GetString(1);
    var active = reader.GetString(2) == "active";
    var allMissing = reader.GetInt32(3) == 1;
    var hasIntent = reader.GetInt32(4) == 1;
    var hasShownRevision = !reader.IsDBNull(5);
    var hasTier = reader.GetInt32(18) == 1;
    var intent = reader.IsDBNull(22)
        ? null
        : new CaptureTimeIntent(
            reader.GetString(22),
            NullableString(reader, 23),
            NullableString(reader, 24),
            NullableString(reader, 25),
            NullableInt(reader, 26),
            NullableInt(reader, 27),
            NullableString(reader, 28),
            NullableInt(reader, 29),
            NullableInt(reader, 30),
            NullableInt(reader, 36));
    // A time lent by a look-alike stands in for the held time; the user's intent still comes first.
    var lentTime = NullableString(reader, 34);
    var capture = lentTime is null
        ? EffectiveCaptureTime.Of(NullableString(reader, 6), NullableString(reader, 7), intent)
        : EffectiveCaptureTime.Of(lentTime, CapturePrecision.Datetime, intent);

    var format = NullableString(reader, 17) ?? string.Empty;
    var mime = NullableString(reader, 14);
    var classification = Formats.Classify(format);
    var video = classification?.Entry.Kind == MediaFormatKind.Video || mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
    var quarterTurns = NullableInt(reader, 21) ?? 0;
    var row = LibraryRow.Empty;
    row.Aspect = AspectOf(reader, quarterTurns);
    row.Copies = (ushort)Math.Clamp(reader.GetInt64(19), 0, ushort.MaxValue);
    row.Precision = capture.Precision;
    row.RoughLabel = capture.RoughKey;
    row.SourceFolderId = NullableString(reader, 15);
    var flags = TileFlags.None;
    flags |= video ? TileFlags.Video | TileFlags.Motion : TileFlags.None;
    flags |= reader.GetInt32(20) == 1 ? TileFlags.Motion : TileFlags.None;
    flags |= classification?.Entry.Family == "images_raw" ? TileFlags.Raw : TileFlags.None;
    flags |= allMissing ? TileFlags.OriginalMissing : TileFlags.None;
    flags |= NullableString(reader, 16) == "cloud_only" ? TileFlags.InTheCloud : TileFlags.None;
    flags |= hasIntent ? TileFlags.HasUserIntent : TileFlags.None;
    flags |= reader.IsDBNull(33) ? TileFlags.None : TileFlags.LeftOut;
    flags |= reader.IsDBNull(37) ? TileFlags.None : TileFlags.Favorite;
    flags |= reader.GetInt64(38) == 1 ? TileFlags.Scan : TileFlags.None;
    row.Flags = flags;
    if (!reader.IsDBNull(31) && !reader.IsDBNull(32))
    {
      SetLocation(ref row, reader.GetDouble(31), reader.GetDouble(32), LocationSourceCodes.User);
    }
    else if (!reader.IsDBNull(8) && !reader.IsDBNull(9))
    {
      SetLocation(ref row, reader.GetDouble(8), reader.GetDouble(9), LocationSourceCodes.Camera);
    }

    // A file that went leaves its photo in place, marked; a file that was replaced has a photo of its own now.
    var shown = active && (!allMissing || hasIntent || reader.GetInt64(35) == 1);
    needsWaitCheck = shown && !hasTier && hasShownRevision;
    var fileSort = FileSorts.ReadAllValues(reader, FileSortColumnStart, quarterTurns);
    return new LibraryItemRecord(ordinal, id, shown && (hasTier || !hasShownRevision), false, capture, row, fileSort);
  }

  private static void SetLocation(ref LibraryRow row, double latitude, double longitude, byte source)
  {
    if (!double.IsFinite(latitude) || !double.IsFinite(longitude) || (latitude == 0 && longitude == 0))
    {
      return;
    }

    row.Latitude = (float)latitude;
    row.Longitude = (float)longitude;
    row.LocationSource = source;
    row.Flags |= TileFlags.HasLocation;
  }

  /// <summary>The upright aspect ratio × 1,000 after the user's quarter turns; 0 when not known.</summary>
  private static ushort AspectOf(SqliteDataReader reader, int quarterTurns)
  {
    double? ratio = reader.IsDBNull(10) ? null : reader.GetDouble(10);
    if (ratio is null && !reader.IsDBNull(11) && !reader.IsDBNull(12))
    {
      var width = reader.GetDouble(11);
      var height = reader.GetDouble(12);
      var sideways = !reader.IsDBNull(13) && reader.GetInt32(13) is >= 5 and <= 8;
      ratio = sideways ? height / width : width / height;
    }

    if (ratio is not { } value || !double.IsFinite(value) || value <= 0)
    {
      return 0;
    }

    if (quarterTurns % 2 == 1)
    {
      value = 1 / value;
    }

    return (ushort)Math.Clamp(Math.Round(value * 1000), 1, ushort.MaxValue);
  }

  private static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  private static int? NullableInt(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}
