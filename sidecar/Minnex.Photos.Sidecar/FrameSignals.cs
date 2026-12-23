using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Minnex.Photos.Sidecar;

/// <summary>The second a camera recorded on its own clock, and the real fraction of it when the file has one.</summary>
/// <param name="Second">The clock time <c>yyyy-MM-ddTHH:mm:ss</c>, without a time zone.</param>
/// <param name="Fraction">The fraction's digits as written ("34" is 0.34 s); null when there is none or it is all zeros.</param>
public sealed record FrameMoment(
        [property: JsonPropertyName("second")] string Second,
        [property: JsonPropertyName("fraction")] string? Fraction);

/// <summary>The camera's image, file and shutter counters as written.</summary>
public sealed record FrameCounters(
        [property: JsonPropertyName("image_number")] string? ImageNumber,
        [property: JsonPropertyName("file_number")] string? FileNumber,
        [property: JsonPropertyName("shutter_count")] string? ShutterCount);

/// <summary>
/// What a file's own metadata says about which frame it is. A missing value says nothing. Copies
/// of one frame keep these values; different frames of a burst differ in them.
/// </summary>
/// <param name="Moment">The recorded moment; null without one, or when the file's time is a stand-in.</param>
/// <param name="ContentId">Apple's content identifier, which pairs a Live Photo still with its clip.</param>
/// <param name="Model">The camera model the counters belong to.</param>
public sealed record FrameSignals(
        [property: JsonPropertyName("moment")] FrameMoment? Moment,
        [property: JsonPropertyName("counters")] FrameCounters Counters,
        [property: JsonPropertyName("content_id")] string? ContentId,
        [property: JsonPropertyName("burst_id")] string? BurstId,
        [property: JsonPropertyName("serial")] string? Serial,
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("exposure")] CaptureExposure? Exposure)
{
  /// <summary>
  /// True when the frame signals show two different frames: content identifiers differ, or, for
  /// the same camera model, an image, file or shutter counter differs.
  /// </summary>
  public bool CountersDiffer(FrameSignals other)
  {
    ArgumentNullException.ThrowIfNull(other);
    if (ContentId is not null && other.ContentId is not null && ContentId != other.ContentId)
    {
      return true;
    }

    if ((Model ?? string.Empty) != (other.Model ?? string.Empty))
    {
      return false;
    }

    static bool Differs(string? first, string? second) => first is not null && second is not null && first != second;
    return Differs(Counters.ImageNumber, other.Counters.ImageNumber)
            || Differs(Counters.FileNumber, other.Counters.FileNumber)
            || Differs(Counters.ShutterCount, other.Counters.ShutterCount);
  }
}

/// <summary>Reads the frame signals of a file copy from its exiftool evidence.</summary>
public static class FrameSignalReader
{
  private static readonly JsonSerializerOptions DocumentOptions = new()
  {
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  /// <summary>The signals as the stored JSON document.</summary>
  public static string Serialize(FrameSignals signals) => JsonSerializer.Serialize(signals, DocumentOptions);

  /// <summary>
  /// The frame signals of a file. Each tag is read by name from any group, as exiftool reads it
  /// without group names: the main EXIF and video groups first, then maker notes, then XMP.
  /// </summary>
  /// <param name="exiftool">The primary occurrence of every exiftool key of the media file.</param>
  /// <param name="captureTime">The file copy's resolved capture time, for files without their own DateTimeOriginal.</param>
  /// <param name="cameraFile">True when the file has a camera model or the camera origin.</param>
  /// <param name="exposure">The file copy's exposure, as its capture profile holds it.</param>
  public static FrameSignals Read(JsonElement exiftool, FileCaptureTime? captureTime, bool cameraFile, CaptureExposure? exposure)
  {
    var tags = new NamedTags(exiftool);
    var serial = tags.Text("SerialNumber") ?? tags.Text("InternalSerialNumber");
    return new FrameSignals(
            MomentOf(tags, captureTime, cameraFile),
            new FrameCounters(tags.Text("ImageNumber"), tags.Text("FileNumber"), tags.Text("ShutterCount")),
            tags.Text("ContentIdentifier") ?? tags.Text("MediaGroupUUID"),
            tags.Text("BurstUUID"),
            serial is "0" ? null : serial,
            tags.Text("Model"),
            exposure);
  }

  /// <summary>
  /// The second from the file's own DateTimeOriginal as written, when it is not a stand-in; else
  /// from the resolved capture time when the camera recorded it in a camera file and it is a real
  /// moment. The fraction comes from SubSecTimeOriginal, else from the composite with the
  /// fraction; a fraction of zeros is none.
  /// </summary>
  private static FrameMoment? MomentOf(NamedTags tags, FileCaptureTime? captureTime, bool cameraFile)
  {
    var digits = tags.Text("SubSecTimeOriginal") ?? StandInTimes.FractionOf(tags.Text("SubSecDateTimeOriginal"));
    var fraction = StandInTimes.RealFraction(digits);
    if (tags.Text("DateTimeOriginal") is { } written && Clock(written) is { } second
            && !StandInTimes.IsStandIn(second, digits is null ? written : $"{written[..19]}.{digits}"))
    {
      return new FrameMoment(second, fraction);
    }

    if (cameraFile && captureTime is { IsCameraMoment: true, Local: { Length: >= 19 } local })
    {
      return new FrameMoment(local[..19], captureTime.Subsecond ?? fraction);
    }

    return null;
  }

  /// <summary>The clock time of an exiftool date ("2019:05:04 14:03:22", with or without more after it).</summary>
  private static string? Clock(string value)
  {
    if (value.Length < 19 || value.StartsWith("0000", StringComparison.Ordinal))
    {
      return null;
    }

    var text = $"{value[..4]}-{value.Substring(5, 2)}-{value.Substring(8, 2)}T{value.Substring(11, 8)}";
    return DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : null;
  }

  /// <summary>Tags by name in any group, the best group winning.</summary>
  private sealed class NamedTags
  {
    private static readonly string[] MainGroups = { "ExifIFD", "IFD0", "Composite", "Keys", "QuickTime", "UserData" };
    private readonly Dictionary<string, (int Rank, JsonElement Value)> byName = new(StringComparer.Ordinal);

    public NamedTags(JsonElement output)
    {
      if (output.ValueKind != JsonValueKind.Object)
      {
        return;
      }

      foreach (var property in output.EnumerateObject())
      {
        var key = ExiftoolKeys.WithoutCopy(property.Name, out var copy);
        var separator = key.LastIndexOf(':');
        if (separator <= 0 || copy > 0)
        {
          continue;
        }

        var group = key[..separator];
        var rank = Array.IndexOf(MainGroups, group) is var main and >= 0 ? main
                : group.StartsWith("XMP", StringComparison.Ordinal) ? MainGroups.Length + 1
                : MainGroups.Length;
        var name = key[(separator + 1)..];
        if (!byName.TryGetValue(name, out var existing) || rank < existing.Rank)
        {
          byName[name] = (rank, property.Value);
        }
      }
    }

    public string? Text(string name) => byName.TryGetValue(name, out var entry)
        ? entry.Value.ValueKind switch
        {
          JsonValueKind.String => string.IsNullOrWhiteSpace(entry.Value.GetString()) ? null : entry.Value.GetString()!.Trim(),
          JsonValueKind.Number => entry.Value.GetRawText(),
          _ => null,
        }
        : null;
  }
}
