using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

public sealed record MappedToolFields(
        IReadOnlyList<RawMetadataFieldWrite> Fields,
        IReadOnlyList<RawMetadataWarningWrite> Warnings);

/// <summary>
/// Maps ffprobe JSON documents (format + streams) to metadata candidates. The
/// evidence mapping runs it over the stored ffprobe output of a video.
/// </summary>
public static class FfprobeRawMetadataMapper
{
  public const string AdapterName = "ffprobe";
  public const string SourceCategory = "container";
  private const string PrimaryFileRelationship = "primary_file";

  /// <summary>Every (normalized name, source) this mapper can produce.</summary>
  public static IReadOnlyList<(string Field, string Source)> Sources { get; } = new[]
  {
        ("duration", "ffprobe:format.duration"),
        ("container_format", "ffprobe:format.format_name"),
        ("bit_rate", "ffprobe:format.bit_rate"),
        ("video_codec", "ffprobe:streams.video.codec_name"),
        ("image_width", "ffprobe:streams.video.width"),
        ("image_height", "ffprobe:streams.video.height"),
    };

  public static MappedToolFields Map(string filePath, JsonElement toolOutput)
  {
    if (string.IsNullOrWhiteSpace(filePath))
    {
      throw new ArgumentException("File path must be non-empty.", nameof(filePath));
    }

    var fields = new List<RawMetadataFieldWrite>();
    var warnings = new List<RawMetadataWarningWrite>();
    if (toolOutput.ValueKind != JsonValueKind.Object)
    {
      return new MappedToolFields(fields, warnings);
    }

    if (toolOutput.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object)
    {
      AddField(fields, warnings, filePath, format, "duration", "duration", "number", "ffprobe:format.duration", 0.9);
      AddField(fields, warnings, filePath, format, "format_name", "container_format", "string", "ffprobe:format.format_name", 0.9);
      AddField(fields, warnings, filePath, format, "bit_rate", "bit_rate", "number", "ffprobe:format.bit_rate", 0.8);
    }

    if (toolOutput.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
    {
      foreach (var stream in streams.EnumerateArray())
      {
        if (stream.ValueKind != JsonValueKind.Object
                || !stream.TryGetProperty("codec_type", out var codecType)
                || codecType.ValueKind != JsonValueKind.String
                || codecType.GetString() != "video")
        {
          continue;
        }

        AddField(fields, warnings, filePath, stream, "codec_name", "video_codec", "string", "ffprobe:streams.video.codec_name", 0.9);
        AddField(fields, warnings, filePath, stream, "width", "image_width", "number", "ffprobe:streams.video.width", 0.9);
        AddField(fields, warnings, filePath, stream, "height", "image_height", "number", "ffprobe:streams.video.height", 0.9);
        break;
      }
    }

    return new MappedToolFields(fields, warnings);
  }

  private static void AddField(
          List<RawMetadataFieldWrite> fields,
          List<RawMetadataWarningWrite> warnings,
          string filePath,
          JsonElement container,
          string propertyName,
          string normalizedName,
          string valueType,
          string source,
          double confidence)
  {
    if (!container.TryGetProperty(propertyName, out var value))
    {
      return;
    }

    var rawValue = value.ValueKind switch
    {
      JsonValueKind.String => value.GetString(),
      JsonValueKind.Number => value.GetRawText(),
      _ => null,
    };
    if (string.IsNullOrWhiteSpace(rawValue))
    {
      return;
    }

    var (normalizedValue, normalizationWarning) = MetadataValueNormalization.Normalize(valueType, value, rawValue);
    if (normalizationWarning is not null)
    {
      warnings.Add(new RawMetadataWarningWrite(
              normalizationWarning,
              "warning",
              $"Value '{rawValue}' from {source} could not be normalized as {valueType}.",
              source,
              SourceCategory,
              AdapterName,
              filePath));
    }

    fields.Add(new RawMetadataFieldWrite(
            normalizedName,
            normalizedValue,
            valueType,
            rawValue,
            source,
            SourceCategory,
            AdapterName,
            filePath,
            normalizationWarning is null ? confidence : 0.0,
            PrimaryFileRelationship));
  }
}

/// <summary>
/// Turns one raw tool value into its normalized text. Value types: <c>datetime</c> (exiftool date
/// text with or without an offset; a trailing <c>Z</c> means <c>+00:00</c>), <c>datetime_utc</c>
/// (the same, but a date and time without an offset is UTC and gets <c>Z</c>), <c>number</c>,
/// <c>coordinate</c>, <c>integer</c> (the first number in the text, rounded to a whole number),
/// <c>flash</c> (the EXIF flash code; the value is its fired bit, 1 or 0), <c>boolean</c>
/// (true/false or 1/0, as 1 or 0), and plain strings for every other type.
/// </summary>
public static class MetadataValueNormalization
{
  private static readonly string[] ExiftoolDateTimeFormats =
  {
        "yyyy:MM:dd HH:mm:ss.FFFFFFFzzz",
        "yyyy:MM:dd HH:mm:sszzz",
        "yyyy:MM:dd HH:mm:ss.FFFFFFF",
        "yyyy:MM:dd HH:mm:ss",
        "yyyy:MM:dd",
    };

  private static readonly Regex FirstNumber = new(@"[-+]?\d+(?:\.\d+)?", RegexOptions.Compiled | RegexOptions.CultureInvariant);
  private static readonly Regex TrailingOffset = new(@"(?:[+-]\d{2}:?\d{2})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  public static (string? NormalizedValue, string? WarningType) Normalize(string valueType, JsonElement value, string rawValue) => valueType switch
  {
    "datetime" => NormalizeDateTime(rawValue, noOffsetIsUtc: false),
    "datetime_utc" => NormalizeDateTime(rawValue, noOffsetIsUtc: true),
    "datetime_h264" => NormalizeH264DateTime(rawValue),
    "h264_make" => NormalizeH264Make(value, rawValue),
    "coordinate" => NormalizeNumber(value, rawValue, "invalid_coordinate_value"),
    "number" => NormalizeNumber(value, rawValue, "invalid_numeric_value"),
    "integer" => TryWholeNumber(value, rawValue, out var integer)
            ? (integer.ToString(CultureInfo.InvariantCulture), null)
            : (null, "invalid_numeric_value"),
    "flash" => TryWholeNumber(value, rawValue, out var flashCode) && flashCode >= 0
            ? ((flashCode & 1) == 1 ? "1" : "0", null)
            : (null, "invalid_numeric_value"),
    "boolean" => NormalizeBoolean(value, rawValue),
    _ => (rawValue.Trim(), null),
  };

  /// <summary>
  /// The value type a normalized value is reported as. Parsing types that only change how a value is
  /// read report the type of the value they produce, so readers see one small set of value types.
  /// </summary>
  public static string ReportedValueType(string valueType) => valueType switch
  {
    "datetime_utc" => "datetime",
    "datetime_h264" => "datetime",
    "h264_make" => "string",
    "integer" => "number",
    "flash" => "boolean",
    "list" => "string",
    _ => valueType,
  };

  private static (string? NormalizedValue, string? WarningType) NormalizeDateTime(string rawValue, bool noOffsetIsUtc)
  {
    var trimmed = rawValue.Trim();
    if (trimmed.StartsWith("0000", StringComparison.Ordinal))
    {
      return (null, "invalid_datetime_value");
    }

    if (trimmed.Length > 1 && trimmed[^1] is 'Z' or 'z' && char.IsAsciiDigit(trimmed[^2]))
    {
      trimmed = string.Concat(trimmed.AsSpan(0, trimmed.Length - 1), "+00:00");
    }

    foreach (var format in ExiftoolDateTimeFormats)
    {
      if (format.EndsWith("zzz", StringComparison.Ordinal))
      {
        if (DateTimeOffset.TryParseExact(trimmed, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset))
        {
          return (withOffset.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture), null);
        }

        continue;
      }

      if (DateTime.TryParseExact(trimmed, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withoutOffset))
      {
        return (FormatWithoutOffset(withoutOffset, noOffsetIsUtc && format.Length > "yyyy:MM:dd".Length), null);
      }
    }

    if (TrailingOffset.IsMatch(trimmed)
            && DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fallback))
    {
      return (fallback.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture), null);
    }

    // A value without an offset keeps its clock time; it never takes this machine's time zone.
    if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var clockTime))
    {
      return (FormatWithoutOffset(clockTime.UtcDateTime, noOffsetIsUtc), null);
    }

    return (null, "invalid_datetime_value");
  }

  /// <summary>
  /// An AVCHD recording time as exiftool gives it: the camcorder's clock with its time zone, and
  /// <c> DST</c> when summer time was on. The zone is the standard zone, so summer time adds an hour
  /// to the offset; the clock time stays as the camcorder showed it.
  /// </summary>
  private static (string? NormalizedValue, string? WarningType) NormalizeH264DateTime(string rawValue)
  {
    var trimmed = rawValue.Trim();
    var summerTime = trimmed.EndsWith(" DST", StringComparison.OrdinalIgnoreCase);
    if (summerTime)
    {
      trimmed = trimmed[..^4].TrimEnd();
    }

    var (normalized, warning) = NormalizeDateTime(trimmed, noOffsetIsUtc: false);
    if (!summerTime || normalized is null || !DateTimeOffset.TryParseExact(normalized, "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset))
    {
      return (normalized, warning);
    }

    var summer = new DateTimeOffset(withOffset.DateTime, withOffset.Offset + TimeSpan.FromHours(1));
    return (summer.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture), null);
  }

  /// <summary>The maker of an AVCHD stream, which exiftool gives as a number under <c>-n</c>.</summary>
  private static (string? NormalizedValue, string? WarningType) NormalizeH264Make(JsonElement value, string rawValue)
  {
    var code = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
        ? number
        : int.TryParse(rawValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : (int?)null;
    if (code is null)
    {
      return (rawValue.Trim(), null);
    }

    return code switch
    {
      0x0103 => ("Panasonic", null),
      0x0108 => ("Sony", null),
      0x1011 => ("Canon", null),
      0x1104 => ("JVC", null),
      _ => (null, "unknown_camera_maker"),
    };
  }

  private static string FormatWithoutOffset(DateTime value, bool asUtc) =>
          value.ToString(asUtc ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

  private static (string? NormalizedValue, string? WarningType) NormalizeNumber(JsonElement value, string rawValue, string warningType)
  {
    if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var numeric))
    {
      return (FormatNumber(numeric), null);
    }

    if (double.TryParse(rawValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
    {
      return (FormatNumber(parsed), null);
    }

    return (null, warningType);
  }

  /// <summary>
  /// Reads the first number in the value and rounds it to a whole number, so a computed value such as
  /// 406.35 becomes 406 and 406.6 becomes 407; a value is never cut off.
  /// </summary>
  private static bool TryWholeNumber(JsonElement value, string rawValue, out long wholeNumber)
  {
    wholeNumber = 0;
    double number;
    if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var numeric))
    {
      number = numeric;
    }
    else if (FirstNumber.Match(rawValue) is { Success: true } match
            && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
    {
      number = parsed;
    }
    else
    {
      return false;
    }

    var rounded = Math.Round(number, MidpointRounding.AwayFromZero);
    if (!double.IsFinite(rounded) || rounded < long.MinValue || rounded > long.MaxValue)
    {
      return false;
    }

    wholeNumber = (long)rounded;
    return true;
  }

  private static (string? NormalizedValue, string? WarningType) NormalizeBoolean(JsonElement value, string rawValue)
  {
    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
    {
      return (value.ValueKind == JsonValueKind.True ? "1" : "0", null);
    }

    return rawValue.Trim().ToLowerInvariant() switch
    {
      "true" or "1" => ("1", null),
      "false" or "0" => ("0", null),
      _ => (null, "invalid_boolean_value"),
    };
  }

  private static string FormatNumber(double value) =>
          double.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);
}
