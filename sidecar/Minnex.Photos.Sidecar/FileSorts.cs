// Rules of every flat file/item attribute sort: its SQL select list over minnex_items and the shown
// copy/revision joins, value conversion, kind (number, text, or camera pair), natural direction,
// missing-value handling, text and folder-segment comparisons, and full-table loader.

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The values of every flat attribute sort for one minnex item, read during feed refresh.</summary>
internal readonly record struct FileSortValues(
    long? FileSize,
    long? PixelSize,
    string? FileType,
    long? VideoLength,
    string? CameraMake,
    string? CameraModel,
    long? FileDate,
    long? FileCopies,
    string? FolderPath,
    string? FileName,
    long? DateAdded,
    long? AspectRatio);

/// <summary>Single source of truth for flat attribute sort SQL, value conversion, direction, and comparisons.</summary>
internal static class FileSorts
{
  /// <summary>Total number of <see cref="FileSort"/> values.</summary>
  public const int Count = 11;

  /// <summary>Sentinel value for a missing numeric sort value inside a dense <see cref="long"/> column.</summary>
  public const long MissingNumber = long.MinValue;

  /// <summary>SQL select list for all flat attribute sorts over <c>minnex_items AS m</c> with <see cref="LibraryItemRecords"/> joins (quarter turns read from existing column).</summary>
  internal const string AllSelect = """
      COALESCE(shown_revision.size, shown.size),
      m.width,
      m.height,
      (SELECT cp.format FROM capture_profiles AS cp WHERE cp.revision_id = m.shown_revision_id),
      (SELECT cp.format_kind FROM capture_profiles AS cp WHERE cp.revision_id = m.shown_revision_id),
      shown.file_format,
      m.duration_seconds,
      m.camera_make,
      m.camera_model,
      COALESCE(shown_revision.modified_time, shown.modified_time),
      m.file_copy_count,
      COALESCE(m.folder, shown.folder_key),
      COALESCE(NULLIF(m.file_name, ''), m.display_name),
      CASE WHEN m.file_copy_count > 1
        THEN COALESCE((SELECT MIN(fc.first_seen_at) FROM file_copies AS fc WHERE fc.minnex_item_id = m.id), m.created_at)
        ELSE COALESCE(shown.first_seen_at, m.created_at)
      END,
      m.orientation
      """;

  private const string ShownJoins = """
      LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
      LEFT JOIN file_copies AS shown ON shown.id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
      """;

  /// <summary>Parses a query sort id into a <see cref="FileSort"/>, or null when it is not a flat attribute sort.</summary>
  public static FileSort? TryParse(string? id) => id switch
  {
    "fileSize" => FileSort.FileSize,
    "pixelSize" => FileSort.PixelSize,
    "fileType" => FileSort.FileType,
    "videoLength" => FileSort.VideoLength,
    "camera" => FileSort.Camera,
    "fileDate" => FileSort.FileDate,
    "fileCopies" => FileSort.FileCopies,
    "folderPath" => FileSort.FolderPath,
    "fileName" => FileSort.FileName,
    "dateAdded" => FileSort.DateAdded,
    "aspectRatio" => FileSort.AspectRatio,
    _ => null,
  };

  /// <summary>Parses an optional query direction string ("asc" or "desc").</summary>
  public static SortDirection? TryParseDirection(string? direction) => direction switch
  {
    "asc" => SortDirection.Ascending,
    "desc" => SortDirection.Descending,
    _ => null,
  };

  /// <summary>Whether this sort stores a numeric <see cref="long"/> value per ordinal.</summary>
  public static bool IsNumeric(FileSort sort) => sort switch
  {
    FileSort.FileSize or FileSort.PixelSize or FileSort.VideoLength or FileSort.FileDate or FileSort.FileCopies or FileSort.DateAdded or FileSort.AspectRatio => true,
    _ => false,
  };

  /// <summary>Whether repeated text values of this sort should be deduplicated into one string object per distinct value.</summary>
  public static bool PoolsText(FileSort sort) => sort is FileSort.FileType or FileSort.FolderPath or FileSort.Camera;

  /// <summary>The natural display direction of a flat attribute sort when no explicit direction is given.</summary>
  public static SortDirection NaturalDirection(FileSort sort) => sort switch
  {
    FileSort.FileType or FileSort.Camera or FileSort.FolderPath or FileSort.FileName => SortDirection.Ascending,
    _ => SortDirection.Descending,
  };

  /// <summary>Whether an explicit direction reverses the sort's natural display direction.</summary>
  public static bool IsReversed(FileSort sort, SortDirection? direction) =>
      direction is { } explicitDirection && explicitDirection != NaturalDirection(sort);

  /// <summary>The SQL select list of one sort over <c>minnex_items AS m</c> and the shown copy/revision joins.</summary>
  public static string Select(FileSort sort) => sort switch
  {
    FileSort.FileSize => "COALESCE(shown_revision.size, shown.size)",
    FileSort.PixelSize => "m.width, m.height",
    FileSort.FileType => "(SELECT cp.format FROM capture_profiles AS cp WHERE cp.revision_id = m.shown_revision_id), shown.file_format",
    FileSort.VideoLength => "(SELECT cp.format FROM capture_profiles AS cp WHERE cp.revision_id = m.shown_revision_id), (SELECT cp.format_kind FROM capture_profiles AS cp WHERE cp.revision_id = m.shown_revision_id), shown.file_format, m.duration_seconds",
    FileSort.Camera => "m.camera_make, m.camera_model",
    FileSort.FileDate => "COALESCE(shown_revision.modified_time, shown.modified_time)",
    FileSort.FileCopies => "m.file_copy_count",
    FileSort.FolderPath => "COALESCE(m.folder, shown.folder_key)",
    FileSort.FileName => "COALESCE(NULLIF(m.file_name, ''), m.display_name)",
    FileSort.DateAdded => """
        CASE WHEN m.file_copy_count > 1
          THEN COALESCE((SELECT MIN(fc.first_seen_at) FROM file_copies AS fc WHERE fc.minnex_item_id = m.id), m.created_at)
          ELSE COALESCE(shown.first_seen_at, m.created_at)
        END
        """,
    FileSort.AspectRatio => "m.width, m.height, m.orientation, (SELECT turn.quarter_turns FROM file_copy_intent AS turn WHERE turn.file_copy_id = shown.id)",
    _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown file sort."),
  };

  /// <summary>Reads all flat sort values from a <see cref="LibraryItemRecords"/> row starting at <paramref name="start"/>.</summary>
  public static FileSortValues ReadAllValues(SqliteDataReader reader, int start, int quarterTurns)
  {
    var fileSize = NullableLong(reader, start);
    var width = NullableInt(reader, start + 1);
    var height = NullableInt(reader, start + 2);
    var profileFormat = NullableString(reader, start + 3);
    var profileKind = NullableString(reader, start + 4);
    var fileFormat = NullableString(reader, start + 5);
    var durationSeconds = NullableDouble(reader, start + 6);
    var cameraMake = NullableString(reader, start + 7);
    var cameraModel = NullableString(reader, start + 8);
    var fileDate = NullableLong(reader, start + 9);
    var fileCopies = NullableLong(reader, start + 10);
    var folderPath = NullableString(reader, start + 11);
    var fileName = NonEmptyString(NullableString(reader, start + 12));
    var dateAdded = ParseUtcTicks(NullableString(reader, start + 13));
    var orientation = NullableInt(reader, start + 14);
    return new FileSortValues(
        FileSize: fileSize,
        PixelSize: PixelCountOf(width, height),
        FileType: FormatLabelOf(profileFormat, fileFormat),
        VideoLength: VideoLengthMsOf(profileFormat, profileKind, fileFormat, durationSeconds),
        CameraMake: cameraMake,
        CameraModel: cameraModel,
        FileDate: fileDate,
        FileCopies: fileCopies,
        FolderPath: folderPath,
        FileName: fileName,
        DateAdded: dateAdded,
        AspectRatio: AspectRatioKeyOf(width, height, orientation, quarterTurns));
  }

  /// <summary>Turns the columns of <see cref="Select(FileSort)"/> starting at <paramref name="start"/> into <see cref="FileSortValues"/>.</summary>
  public static FileSortValues Read(SqliteDataReader reader, int start, FileSort sort) => sort switch
  {
    FileSort.FileSize => default(FileSortValues) with { FileSize = NullableLong(reader, start) },
    FileSort.PixelSize => default(FileSortValues) with { PixelSize = PixelCountOf(NullableInt(reader, start), NullableInt(reader, start + 1)) },
    FileSort.FileType => default(FileSortValues) with { FileType = FormatLabelOf(NullableString(reader, start), NullableString(reader, start + 1)) },
    FileSort.VideoLength => default(FileSortValues) with
    {
      VideoLength = VideoLengthMsOf(
          NullableString(reader, start),
          NullableString(reader, start + 1),
          NullableString(reader, start + 2),
          NullableDouble(reader, start + 3)),
    },
    FileSort.Camera => default(FileSortValues) with { CameraMake = NullableString(reader, start), CameraModel = NullableString(reader, start + 1) },
    FileSort.FileDate => default(FileSortValues) with { FileDate = NullableLong(reader, start) },
    FileSort.FileCopies => default(FileSortValues) with { FileCopies = NullableLong(reader, start) },
    FileSort.FolderPath => default(FileSortValues) with { FolderPath = NullableString(reader, start) },
    FileSort.FileName => default(FileSortValues) with { FileName = NonEmptyString(NullableString(reader, start)) },
    FileSort.DateAdded => default(FileSortValues) with { DateAdded = ParseUtcTicks(NullableString(reader, start)) },
    FileSort.AspectRatio => default(FileSortValues) with
    {
      AspectRatio = AspectRatioKeyOf(
          NullableInt(reader, start),
          NullableInt(reader, start + 1),
          NullableInt(reader, start + 2),
          NullableInt(reader, start + 3) ?? 0),
    },
    _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown file sort."),
  };

  /// <summary>Reads <c>(ordinal, value)</c> for every active minnex item in ordinal order, checking cancellation every 65,536 rows.</summary>
  public static IReadOnlyList<(int Ordinal, FileSortValues Values)> ReadAll(SqliteConnection connection, FileSort sort, CancellationToken cancellationToken)
  {
    using var command = connection.CreateCommand();
    var joins = NeedsShownJoins(sort) ? ShownJoins : string.Empty;
    command.CommandText = $"""
        SELECT m.ordinal, {Select(sort)}
        FROM minnex_items AS m
        {joins}
        WHERE m.state = 'active'
        ORDER BY m.ordinal;
        """;
    var rows = new List<(int Ordinal, FileSortValues Values)>();
    using var reader = command.ExecuteReader();
    var count = 0;
    while (reader.Read())
    {
      if ((count & 0xFFFF) == 0)
      {
        cancellationToken.ThrowIfCancellationRequested();
      }

      rows.Add((reader.GetInt32(0), Read(reader, 1, sort)));
      count++;
    }

    return rows;
  }

  /// <summary>Extracts the numeric sort value (or <see cref="MissingNumber"/> when absent) for a numeric <see cref="FileSort"/>.</summary>
  public static long NumberOf(FileSort sort, in FileSortValues values) => sort switch
  {
    FileSort.FileSize => values.FileSize ?? MissingNumber,
    FileSort.PixelSize => values.PixelSize ?? MissingNumber,
    FileSort.VideoLength => values.VideoLength ?? MissingNumber,
    FileSort.FileDate => values.FileDate ?? MissingNumber,
    FileSort.FileCopies => values.FileCopies ?? MissingNumber,
    FileSort.DateAdded => values.DateAdded ?? MissingNumber,
    FileSort.AspectRatio => values.AspectRatio ?? MissingNumber,
    _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Not a numeric file sort."),
  };

  /// <summary>Extracts the text sort value (or null when absent) for a single-text <see cref="FileSort"/>.</summary>
  public static string? TextOf(FileSort sort, in FileSortValues values) => sort switch
  {
    FileSort.FileType => values.FileType,
    FileSort.FolderPath => values.FolderPath,
    FileSort.FileName => values.FileName,
    _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Not a single-text file sort."),
  };

  /// <summary>Compares two non-null folder paths segment by segment split at '/'; root '' comes first and a folder comes before its subfolders.</summary>
  public static int CompareFolderPath(string left, string right)
  {
    if (ReferenceEquals(left, right))
    {
      return 0;
    }

    if (left.Length == 0)
    {
      return right.Length == 0 ? 0 : -1;
    }

    if (right.Length == 0)
    {
      return 1;
    }

    var leftSpan = left.AsSpan();
    var rightSpan = right.AsSpan();
    var compareInfo = CultureInfo.InvariantCulture.CompareInfo;
    while (true)
    {
      var leftSlash = leftSpan.IndexOf('/');
      var rightSlash = rightSpan.IndexOf('/');
      var leftPart = leftSlash < 0 ? leftSpan : leftSpan[..leftSlash];
      var rightPart = rightSlash < 0 ? rightSpan : rightSpan[..rightSlash];
      var cmp = compareInfo.Compare(leftPart, rightPart, CompareOptions.None);
      if (cmp != 0)
      {
        return cmp;
      }

      if (leftSlash < 0 && rightSlash < 0)
      {
        return 0;
      }

      if (leftSlash < 0)
      {
        return -1;
      }

      if (rightSlash < 0)
      {
        return 1;
      }

      leftSpan = leftSpan[(leftSlash + 1)..];
      rightSpan = rightSpan[(rightSlash + 1)..];
    }
  }

  /// <summary>Compares two non-null single-text sort values in natural ascending order.</summary>
  public static int CompareText(FileSort sort, string left, string right) =>
      sort == FileSort.FolderPath
          ? CompareFolderPath(left, right)
          : StringComparer.InvariantCulture.Compare(left, right);

  /// <summary>Compares two camera (make, model) pairs where at least one of each pair is non-null; a null field counts as empty text.</summary>
  public static int CompareCamera(string? leftMake, string? leftModel, string? rightMake, string? rightModel)
  {
    var byMake = StringComparer.InvariantCulture.Compare(leftMake ?? string.Empty, rightMake ?? string.Empty);
    return byMake != 0 ? byMake : StringComparer.InvariantCulture.Compare(leftModel ?? string.Empty, rightModel ?? string.Empty);
  }

  /// <summary>Computes the format family label matching <see cref="CaptureFacetSource"/>.</summary>
  public static string? FormatLabelOf(string? profileFormat, string? fileFormat)
  {
    var family = profileFormat is { Length: > 0 }
        ? profileFormat
        : fileFormat is { Length: > 0 } ? CaptureProfiles.FormatOf(fileFormat).Family : null;
    if (string.IsNullOrEmpty(family))
    {
      return null;
    }

    return CaptureFacetSource.FormatLabels.GetValueOrDefault(family) ?? family.ToUpperInvariant();
  }

  /// <summary>Computes video duration in milliseconds only when the item's format kind is video.</summary>
  public static long? VideoLengthMsOf(string? profileFormat, string? profileKind, string? fileFormat, double? durationSeconds)
  {
    if (durationSeconds is not { } seconds || !double.IsFinite(seconds) || seconds < 0)
    {
      return null;
    }

    var kind = profileFormat is { Length: > 0 } && profileKind is { Length: > 0 }
        ? profileKind
        : fileFormat is { Length: > 0 } ? CaptureProfiles.FormatOf(fileFormat).Kind : null;
    return string.Equals(kind, CaptureProfiles.VideoKind, StringComparison.Ordinal)
        ? (long)Math.Round(seconds * 1000.0)
        : null;
  }

  /// <summary>Computes total pixel count from width and height, or null if either dimension is absent or non-positive.</summary>
  public static long? PixelCountOf(int? width, int? height) =>
      width is > 0 && height is > 0 ? (long)width.Value * height.Value : null;

  /// <summary>Computes scaled effective display aspect ratio (width / height * 1,000,000) accounting for EXIF orientation and user quarter turns.</summary>
  public static long? AspectRatioKeyOf(int? width, int? height, int? orientation, int quarterTurns)
  {
    if (width is not > 0 || height is not > 0)
    {
      return null;
    }

    long effectiveWidth = width.Value;
    long effectiveHeight = height.Value;
    if (orientation is >= 5 and <= 8)
    {
      (effectiveWidth, effectiveHeight) = (effectiveHeight, effectiveWidth);
    }

    if ((quarterTurns & 1) != 0)
    {
      (effectiveWidth, effectiveHeight) = (effectiveHeight, effectiveWidth);
    }

    return (long)Math.Round((double)effectiveWidth * 1_000_000.0 / effectiveHeight);
  }

  /// <summary>Parses an ISO-8601 UTC timestamp string into UTC ticks, or null when missing or unparseable.</summary>
  public static long? ParseUtcTicks(string? timestamp) =>
      !string.IsNullOrWhiteSpace(timestamp)
      && DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
          ? parsed.UtcTicks
          : null;

  private static bool NeedsShownJoins(FileSort sort) => sort switch
  {
    FileSort.PixelSize or FileSort.Camera or FileSort.FileCopies or FileSort.FileName => false,
    _ => true,
  };

  private static string? NonEmptyString(string? text) => string.IsNullOrEmpty(text) ? null : text;

  private static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  private static int? NullableInt(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

  private static long? NullableLong(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

  private static double? NullableDouble(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
}
