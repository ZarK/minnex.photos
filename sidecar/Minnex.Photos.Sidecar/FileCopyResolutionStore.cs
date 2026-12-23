using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <param name="FieldDecisions">The decision of every library field that the provenance document records, in field name order.</param>
/// <param name="ConflictCount">Resolution-core fields whose valid candidates disagreed.</param>
/// <param name="NullFieldCount">Resolution-core fields without a value; camera settings never count.</param>
public sealed record FileCopyResolution(
        string FileCopyId,
        string RevisionId,
        string MinnexItemId,
        string DisplayName,
        string? CapturedAt,
        string? Dimensions,
        IReadOnlyList<ResolutionDecision> FieldDecisions,
        int ConflictCount,
        int NullFieldCount);

/// <summary>
/// The resolved values of file copies: one row and one provenance document per
/// resolved revision, the active one or a pending one that waits for its checks, and the minnex
/// item values that follow the resolution of the file copy it shows while its values come from
/// resolution. Only the resolve stage and revision activation write them.
/// </summary>
public static class FileCopyResolutionStore
{
  public const string ResolutionVersion = "metadata-resolution-v4";

  /// <summary>The value columns that file copy resolutions and minnex items share, in one order.</summary>
  private static readonly string[] ValueColumns =
  {
    "captured_at", "captured_at_precision", "captured_at_timezone", "latitude", "longitude", "altitude",
    "camera_make", "camera_model", "lens_model", "width", "height", "aspect_ratio", "duration_seconds",
    "orientation", "mime_type", "title", "description", "keywords",
    "aperture", "exposure_time", "iso", "focal_length", "flash_fired", "display_name",
  };

  public static LibrarySchemaPart SchemaPart { get; } = new("resolution", new[]
  {
    """
    -- The values resolve chose for one revision of a file copy. The file copy's resolution is the row of its active revision.
    CREATE TABLE IF NOT EXISTS file_copy_resolutions (
        revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
        captured_at TEXT,
        captured_at_precision TEXT CHECK (captured_at_precision IS NULL OR captured_at_precision IN ('datetime', 'date', 'month', 'season', 'year', 'range', 'about', 'unknown')),
        captured_at_timezone TEXT,
        latitude REAL,
        longitude REAL,
        altitude REAL,
        camera_make TEXT,
        camera_model TEXT,
        lens_model TEXT,
        width INTEGER CHECK (width IS NULL OR width > 0),
        height INTEGER CHECK (height IS NULL OR height > 0),
        aspect_ratio REAL CHECK (aspect_ratio IS NULL OR aspect_ratio > 0),
        duration_seconds REAL CHECK (duration_seconds IS NULL OR duration_seconds >= 0),
        orientation INTEGER CHECK (orientation IS NULL OR orientation BETWEEN 1 AND 8),
        mime_type TEXT,
        title TEXT,
        description TEXT,
        keywords TEXT CHECK (keywords IS NULL OR json_valid(keywords)),
        aperture REAL CHECK (aperture IS NULL OR aperture > 0),
        exposure_time REAL CHECK (exposure_time IS NULL OR exposure_time > 0),
        iso INTEGER CHECK (iso IS NULL OR iso > 0),
        focal_length REAL CHECK (focal_length IS NULL OR focal_length > 0),
        flash_fired INTEGER CHECK (flash_fired IS NULL OR flash_fired IN (0, 1)),
        display_name TEXT NOT NULL,
        resolution_version TEXT NOT NULL,
        resolved_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- How resolve chose each value of one revision, as SQLite JSONB. resolve_job_id records the job that wrote it; it is not a reference.
    CREATE TABLE IF NOT EXISTS file_copy_provenance (
        revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
        schema_version INTEGER NOT NULL CHECK (schema_version >= 1),
        evidence_version INTEGER NOT NULL CHECK (evidence_version >= 1),
        resolve_job_id TEXT NOT NULL,
        resolved_at TEXT NOT NULL,
        conflict_count INTEGER NOT NULL CHECK (conflict_count >= 0),
        null_field_count INTEGER NOT NULL CHECK (null_field_count >= 0),
        doc BLOB NOT NULL CHECK (json_valid(doc, 4))
    );
    """,
    // The resolution summary reads a job's problem items in this order.
    "CREATE INDEX IF NOT EXISTS idx_file_copy_provenance_problems ON file_copy_provenance(resolve_job_id, conflict_count DESC, null_field_count DESC, revision_id);",
    """
    CREATE TABLE IF NOT EXISTS resolution_rulesets (
        id TEXT PRIMARY KEY,
        field_name TEXT NOT NULL,
        priority INTEGER NOT NULL CHECK (priority >= 0),
        source_category TEXT NOT NULL,
        source_pattern TEXT NOT NULL,
        is_default INTEGER NOT NULL DEFAULT 1 CHECK (is_default IN (0, 1)),
        UNIQUE (field_name, priority)
    );
    """,
  }, ReplaceDefaultResolutionRules, new[] { "file_copy_resolutions", "file_copy_provenance" });

  /// <summary>
  /// Writes the resolution and provenance document of one revision with the given command, inside
  /// the caller's transaction, replacing earlier ones. When the revision is its file copy's active
  /// revision, the minnex item's values follow (<see cref="ApplyToMinnexItem"/>).
  /// </summary>
  public static FileCopyResolution Write(
          SqliteCommand command,
          DiscoveredFileRow file,
          MetadataResolutionResult resolution,
          bool datePrefixEnabled,
          int evidenceVersion,
          string resolveJobId,
          string resolvedAt)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(file);
    ArgumentNullException.ThrowIfNull(resolution);
    ArgumentException.ThrowIfNullOrWhiteSpace(resolveJobId);

    var decisions = resolution.Decisions;
    var captureTime = FileCaptureTimes.From(decisions.GetValueOrDefault("captured_at"), file.RelativePath);
    var capture = CaptureDate.From(decisions.GetValueOrDefault("captured_at"), captureTime);
    var displayName = DisplayNameGenerator.Generate(file.RelativePath, capture.NameDate, file.FileCopyId, datePrefixEnabled, capture.Precision ?? NameDatePrecision.Datetime);
    var values = ResolvedValues.From(decisions, capture, displayName);
    UpsertValues(command, file.RevisionId, values, resolvedAt);
    CaptureProfileStore.UpsertCaptureTime(command, file.RevisionId, captureTime, resolvedAt);
    var fieldDecisions = MetadataResolutionEngine.LibraryFields
            .Select(fieldName => fieldName == "display_name"
                    ? DisplayNameDecision(decisions, values.DisplayName)
                    : decisions.GetValueOrDefault(fieldName) ?? EmptyDecision(fieldName))
            .ToArray();
    var coreDecisions = fieldDecisions.Where(decision => !MetadataResolutionEngine.IsPassThroughField(decision.FieldName)).ToArray();
    var conflictCount = coreDecisions.Count(decision => decision.HadConflicts);
    var nullFieldCount = coreDecisions.Count(decision => decision.Value is null);
    ItemProvenanceStore.Upsert(
            command,
            file.RevisionId,
            evidenceVersion,
            resolveJobId,
            resolvedAt,
            conflictCount,
            nullFieldCount,
            ItemProvenanceStore.Serialize(ItemProvenanceDocument.FromDecisions(fieldDecisions)));
    ApplyToMinnexItem(command, file.FileCopyId, file.RevisionId, resolvedAt);
    return new FileCopyResolution(file.FileCopyId, file.RevisionId, file.MinnexItemId, displayName, capture.Value, Value(decisions, "dimensions"), fieldDecisions, conflictCount, nullFieldCount);
  }

  /// <summary>
  /// Copies the values resolved for a file copy's active revision to its minnex item, when the
  /// minnex item's values come from resolution and the file copy is its canonical copy or its only
  /// one. The aspect ratio of stored tiers of the shown revision wins over the
  /// resolved one. Nothing is written for a revision that is not active.
  /// </summary>
  public static void ApplyToMinnexItem(SqliteCommand command, string fileCopyId, string revisionId, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    var assignments = string.Join(", ", ValueColumns.Select(column => column == "aspect_ratio"
        ? "aspect_ratio = COALESCE((SELECT CAST(t.width AS REAL) / t.height FROM thumbnail_artifacts AS t WHERE t.revision_id = minnex_items.shown_revision_id AND t.size_tier = 'large'), resolution.aspect_ratio)"
        : $"{column} = resolution.{column}"));
    command.CommandText = $"""
        UPDATE minnex_items
        SET {assignments}, updated_at = $now
        FROM file_copy_resolutions AS resolution, file_copies AS copy
        WHERE resolution.revision_id = $revisionId
          AND copy.id = $fileCopyId
          AND copy.active_revision_id = $revisionId
          AND minnex_items.id = copy.minnex_item_id
          AND minnex_items.values_from = 'resolution'
          AND (minnex_items.canonical_file_copy_id = $fileCopyId OR minnex_items.file_copy_count = 1);
        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The evidence version that the stored provenance of a revision was resolved from; null without one.</summary>
  public static int? ReadResolvedEvidenceVersion(SqliteCommand command, string revisionId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT evidence_version FROM file_copy_provenance WHERE revision_id = $revisionId;";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    var value = command.ExecuteScalar();
    command.Parameters.Clear();
    return value is null or DBNull ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
  }

  private static void UpsertValues(SqliteCommand command, string revisionId, ResolvedValues values, string resolvedAt)
  {
    command.Parameters.Clear();
    var columns = string.Join(", ", ValueColumns);
    var parameters = string.Join(", ", ValueColumns.Select(column => "$" + column));
    var updates = string.Join(", ", ValueColumns.Concat(new[] { "resolution_version", "resolved_at" }).Select(column => $"{column} = excluded.{column}"));
    command.CommandText = $"""
        INSERT INTO file_copy_resolutions (revision_id, {columns}, resolution_version, resolved_at)
        VALUES ($revisionId, {parameters}, $resolution_version, $resolved_at)
        ON CONFLICT (revision_id) DO UPDATE SET {updates};
        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$captured_at", Db(values.CapturedAt));
    command.Parameters.AddWithValue("$captured_at_precision", Db(values.CapturedAtPrecision));
    command.Parameters.AddWithValue("$captured_at_timezone", Db(values.CapturedAtTimezone));
    command.Parameters.AddWithValue("$latitude", Db(values.Latitude));
    command.Parameters.AddWithValue("$longitude", Db(values.Longitude));
    command.Parameters.AddWithValue("$altitude", Db(values.Altitude));
    command.Parameters.AddWithValue("$camera_make", Db(values.CameraMake));
    command.Parameters.AddWithValue("$camera_model", Db(values.CameraModel));
    command.Parameters.AddWithValue("$lens_model", Db(values.LensModel));
    command.Parameters.AddWithValue("$width", Db(values.Width));
    command.Parameters.AddWithValue("$height", Db(values.Height));
    command.Parameters.AddWithValue("$aspect_ratio", Db(values.AspectRatio));
    command.Parameters.AddWithValue("$duration_seconds", Db(values.DurationSeconds));
    command.Parameters.AddWithValue("$orientation", Db(values.Orientation));
    command.Parameters.AddWithValue("$mime_type", Db(values.MimeType));
    command.Parameters.AddWithValue("$title", Db(values.Title));
    command.Parameters.AddWithValue("$description", Db(values.Description));
    command.Parameters.AddWithValue("$keywords", Db(values.Keywords));
    command.Parameters.AddWithValue("$aperture", Db(values.Aperture));
    command.Parameters.AddWithValue("$exposure_time", Db(values.ExposureTime));
    command.Parameters.AddWithValue("$iso", Db(values.Iso));
    command.Parameters.AddWithValue("$focal_length", Db(values.FocalLength));
    command.Parameters.AddWithValue("$flash_fired", Db(values.FlashFired));
    command.Parameters.AddWithValue("$display_name", values.DisplayName);
    command.Parameters.AddWithValue("$resolution_version", ResolutionVersion);
    command.Parameters.AddWithValue("$resolved_at", resolvedAt);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// Replaces the stored default rules with <see cref="DefaultResolutionRules.All"/>. User rules
  /// (<c>is_default = 0</c>) are never touched; a default rule whose id or field and priority a user
  /// rule already holds is not inserted.
  /// </summary>
  private static void ReplaceDefaultResolutionRules(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM resolution_rulesets WHERE is_default = 1;";
    command.ExecuteNonQuery();
    command.CommandText = """
                        INSERT OR IGNORE INTO resolution_rulesets (id, field_name, priority, source_category, source_pattern, is_default)
                        VALUES ($id, $fieldName, $priority, $sourceCategory, $sourcePattern, 1);
                        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    var fieldName = command.Parameters.Add("$fieldName", SqliteType.Text);
    var priority = command.Parameters.Add("$priority", SqliteType.Integer);
    var sourceCategory = command.Parameters.Add("$sourceCategory", SqliteType.Text);
    var sourcePattern = command.Parameters.Add("$sourcePattern", SqliteType.Text);
    foreach (var rule in DefaultResolutionRules.All)
    {
      id.Value = rule.Id;
      fieldName.Value = rule.FieldName;
      priority.Value = rule.Priority;
      sourceCategory.Value = rule.SourceCategory;
      sourcePattern.Value = rule.SourcePattern;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  private static ResolutionDecision DisplayNameDecision(IReadOnlyDictionary<string, ResolutionDecision> decisions, string displayName)
  {
    var source = decisions.GetValueOrDefault("display_name");
    return new ResolutionDecision(
            "display_name",
            displayName,
            "derived:display_name",
            source?.SelectedCandidate,
            null,
            source?.CandidateCount ?? 0,
            source?.HadConflicts ?? false,
            Array.Empty<ResolutionWarning>());
  }

  private static ResolutionDecision EmptyDecision(string fieldName) =>
          new(fieldName, null, "no_valid_candidates", null, null, 0, false, Array.Empty<ResolutionWarning>());

  private static string? Value(IReadOnlyDictionary<string, ResolutionDecision> decisions, string fieldName) => decisions.GetValueOrDefault(fieldName)?.Value;
  private static object Db<T>(T? value) where T : struct => value is null ? DBNull.Value : value.Value;
  private static object Db(string? value) => value is null ? DBNull.Value : value;

  /// <summary>
  /// The capture date of a file copy as its winning candidate states it: the precision of the source
  /// (a date-only file name, folder or tool value gives <c>date</c>, a month or year folder
  /// <c>month</c> or <c>year</c>), the time zone written in the value (<c>UTC</c> for <c>Z</c> or
  /// <c>+00:00</c>, null without an offset), and the date a display name may use: only a day or a
  /// moment, and never the time a copy was written. A moment keeps the real fraction of a second
  /// the file wrote; a month or year from a path is stored at its representative moment, which
  /// only orders the file.
  /// </summary>
  private sealed record CaptureDate(string? Value, string? Precision, string? Timezone, string? NameDate)
  {
    private const string FileTimeCategory = "filesystem";
    private static readonly Regex TrailingOffset = new(@"[+-]\d{2}:\d{2}$", RegexOptions.CultureInvariant);

    public static CaptureDate From(ResolutionDecision? decision, FileCaptureTime time)
    {
      if (decision?.Value is not { } value)
      {
        return new CaptureDate(null, null, null, null);
      }

      var candidate = decision.SelectedCandidate;
      var precision = CaptureDatePrecision.Of(candidate);
      var fromFileTime = string.Equals(candidate?.SourceCategory, FileTimeCategory, StringComparison.OrdinalIgnoreCase);
      var nameDate = !fromFileTime && precision is NameDatePrecision.Datetime or NameDatePrecision.Date ? value : null;
      return new CaptureDate(StoredValue(value, time), precision, TimezoneOf(value), nameDate);
    }

    private static string StoredValue(string value, FileCaptureTime time) => time.Precision switch
    {
      CapturePrecision.Datetime when time.Subsecond is { } fraction && value.Length >= 19 && (value.Length == 19 || value[19] != '.')
          => string.Concat(value.AsSpan(0, 19), ".", fraction, value.AsSpan(19)),
      CapturePrecision.Month or CapturePrecision.Year when time.Local is { } moment => moment,
      _ => value,
    };

    private static string? TimezoneOf(string value)
    {
      if (value.EndsWith('Z') || value.EndsWith('z'))
      {
        return "UTC";
      }

      var offset = TrailingOffset.Match(value);
      if (!offset.Success)
      {
        return null;
      }

      return offset.Value is "+00:00" or "-00:00" ? "UTC" : offset.Value;
    }
  }

  /// <summary>The values of one resolved revision; the aspect ratio is that of the upright picture.</summary>
  private sealed record ResolvedValues(
          string? CapturedAt,
          string? CapturedAtPrecision,
          string? CapturedAtTimezone,
          double? Latitude,
          double? Longitude,
          double? Altitude,
          string? CameraMake,
          string? CameraModel,
          string? LensModel,
          int? Width,
          int? Height,
          double? AspectRatio,
          double? DurationSeconds,
          int? Orientation,
          string? MimeType,
          string? Title,
          string? Description,
          string? Keywords,
          double? Aperture,
          double? ExposureTime,
          int? Iso,
          double? FocalLength,
          int? FlashFired,
          string DisplayName)
  {
    public static ResolvedValues From(IReadOnlyDictionary<string, ResolutionDecision> decisions, CaptureDate capture, string displayName)
    {
      var width = Integer(Value(decisions, "width"));
      var height = Integer(Value(decisions, "height"));
      var orientation = Integer(Value(decisions, "orientation"));
      double? aspectRatio = null;
      if (width is > 0 && height is > 0)
      {
        var (uprightWidth, uprightHeight) = ThumbnailGeometry.CorrectDimensions(width.Value, height.Value, orientation);
        aspectRatio = (double)uprightWidth / uprightHeight;
      }

      return new(
              capture.Value,
              capture.Precision,
              capture.Timezone,
              Number(Value(decisions, "latitude")), Number(Value(decisions, "longitude")), Number(Value(decisions, "altitude")),
              Value(decisions, "camera_make"), Value(decisions, "camera_model"), Value(decisions, "lens_model"),
              width, height, aspectRatio,
              Number(Value(decisions, "duration_seconds")), orientation, Value(decisions, "mime_type"),
              Value(decisions, "title"), Value(decisions, "description"), KeywordJson(Value(decisions, "keywords")),
              Number(Value(decisions, "aperture")), Number(Value(decisions, "exposure_time")), Integer(Value(decisions, "iso")),
              Number(Value(decisions, "focal_length")), Integer(Value(decisions, "flash_fired")),
              displayName);
    }

    private static int? Integer(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    private static double? Number(string? value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : null;
    private static string? KeywordJson(string? value)
    {
      if (string.IsNullOrWhiteSpace(value)) return null;
      try
      {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.ValueKind == JsonValueKind.Array ? value : JsonSerializer.Serialize(new[] { value });
      }
      catch (JsonException)
      {
        return JsonSerializer.Serialize(new[] { value });
      }
    }
  }
}

public static class DisplayNameGenerator
{
  private static readonly Regex DimensionSuffix = new(@"(?:[_-])\d{2,6}x\d{2,6}(?=$|[_\-\s])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  private static readonly Regex ProcessingMarker = new(@"(?:[_-])(?:hdr|portrait|night|auto|livephoto)(?=$|[_\-\s])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  private static readonly Regex EditMarker = new(@"(?:[_-])(?:edited|final|v\d+|copy\d*)(?=$|[_\-\s])|\s*\(\d+\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  private static readonly Regex GuidFragment = new(@"(?:[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}|[a-f0-9]{32,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  private static readonly Regex DatePrefix = new(@"^\d{4}[-_]\d{2}[-_]\d{2}", RegexOptions.CultureInvariant);
  private static readonly Regex GenericName = new(@"^(?:\d+|img|dsc)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

  private const string FileCopyIdPrefix = "file_copy_";

  /// <summary>
  /// The display name of a file: its name without copy, edit, processing and size markers. A generic
  /// name (digits, IMG, DSC) or an empty one becomes the capture date, as <c>yyyy-MM-dd_HHmmss</c>
  /// for a moment and <c>yyyy-MM-dd</c> for a day without a time, or without a capture date
  /// <c>IMG_</c> and the first 8 characters of the file copy id after its prefix.
  /// </summary>
  public static string Generate(string filePath, string? capturedAt, string fileCopyId, bool datePrefixEnabled, string capturedAtPrecision = NameDatePrecision.Datetime)
  {
    var fileName = filePath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? filePath;
    var extensionIndex = fileName.LastIndexOf('.');
    var name = extensionIndex > 0 ? fileName[..extensionIndex] : fileName;
    name = DimensionSuffix.Replace(name, string.Empty);
    name = ProcessingMarker.Replace(name, string.Empty);
    name = EditMarker.Replace(name, string.Empty);
    name = GuidFragment.Replace(name, string.Empty);
    name = Regex.Replace(name, "__+", "_");
    name = Regex.Replace(name, "--+", "-");
    name = Regex.Replace(name, "[_-]{2,}", "_");
    name = name.Trim(' ', '.', '_', '-');

    var timestamp = ParseTimestamp(capturedAt);
    if (name.Length == 0 || GenericName.IsMatch(name))
    {
      var idPart = fileCopyId.StartsWith(FileCopyIdPrefix, StringComparison.Ordinal) ? fileCopyId[FileCopyIdPrefix.Length..] : fileCopyId;
      name = timestamp is null
              ? $"IMG_{idPart[..Math.Min(8, idPart.Length)]}"
              : timestamp.Value.ToString(capturedAtPrecision == NameDatePrecision.Datetime ? "yyyy-MM-dd_HHmmss" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    if (datePrefixEnabled && timestamp is not null && !DatePrefix.IsMatch(name))
    {
      name = $"{timestamp.Value:yyyy-MM-dd}_{name}";
    }

    return name;
  }

  private static DateTimeOffset? ParseTimestamp(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
}
