using System.Globalization;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

public sealed record MappedTechnicalProfile(
        IReadOnlyList<TechnicalMediaProfileEvidenceWrite> Evidence,
        IReadOnlyList<RawMetadataWarningWrite> Warnings);

/// <summary>
/// Maps tool output to technical media profile evidence: container and codec
/// identity, corrected dimensions, bit depth, color and ICC signals, chroma
/// subsampling, alpha, animation/page/frame semantics, embedded-preview
/// signals, and file-size-derived compression heuristics. Values a tool does
/// not expose are simply absent; contradictory extension-versus-detected-type
/// evidence produces a detailed warning for downstream fallback decisions
/// rather than a failure.
/// </summary>
public static class MetadataTechnicalProfileMapper
{
  private const string PrimaryFileRelationship = "primary_file";

  // Spelling-level extension aliases that carry no container information and
  // must not produce mismatch warnings.
  private static readonly string[][] ExtensionAliasGroups =
  {
        new[] { "jpg", "jpeg", "jpe", "jfif" },
        new[] { "tif", "tiff" },
        new[] { "bmp", "dib" },
        new[] { "heic", "heif", "hif" },
        new[] { "pct", "pict" },
        new[] { "pnm", "ppm", "pgm", "pbm", "pam" },
        new[] { "j2k", "j2c", "jpc" },
        new[] { "farbfeld", "ff" },
        new[] { "orf", "ori" },
        new[] { "mov", "qt" },
        new[] { "mp4", "m4v", "mp4v", "ismv" },
        new[] { "mpg", "mpeg" },
        new[] { "asf", "wmv", "dvr-ms" },
        new[] { "ogv", "ogm" },
        new[] { "dv", "dif" },
        new[] { "png", "apng" },
    };

  private sealed record EvidenceTagMapping(string Tag, string PropertyName, string ValueType, double Confidence);

  // Rows over exiftool output with precise groups (-a -G1): orientation, color space and
  // compression come from the main image (IFD0, ExifIFD), never from the thumbnail IFD.
  private static readonly EvidenceTagMapping[] ExiftoolGroupMappings =
  {
        new("File:FileType", "detected_file_type", "string", 0.9),
        new("File:FileTypeExtension", "detected_file_type_extension", "string", 0.9),
        new("File:MIMEType", "mime_type", "string", 0.9),
        new("QuickTime:MajorBrand", "container_brand", "string", 0.85),
        new("File:ImageWidth", "image_width", "number", 0.85),
        new("File:ImageHeight", "image_height", "number", 0.85),
        new("IFD0:Orientation", "orientation", "number", 0.85),
        new("XMP-tiff:Orientation", "orientation", "number", 0.75),
        new("File:BitsPerSample", "bits_per_sample", "number", 0.85),
        new("File:ColorComponents", "color_components", "number", 0.85),
        new("File:YCbCrSubSampling", "chroma_subsampling", "string", 0.85),
        new("ExifIFD:ColorSpace", "color_space", "string", 0.8),
        new("XMP-exif:ColorSpace", "color_space", "string", 0.7),
        new("ICC-header:ColorSpaceData", "icc_color_space", "string", 0.8),
        new("ICC_Profile:ProfileDescription", "icc_profile_description", "string", 0.8),
        new("IFD0:Compression", "compression_method", "string", 0.75),
        new("PNG:Compression", "compression_method", "string", 0.75),
        new("PNG:ColorType", "png_color_type", "number", 0.8),
        new("GIF:FrameCount", "animation_frame_count", "number", 0.85),
        new("PNG:AnimationFrames", "animation_frame_count", "number", 0.85),
        new("GIF:AnimationIterations", "animation_loop_count", "number", 0.8),
        new("PNG:AnimationPlays", "animation_loop_count", "number", 0.8),
        new("RIFF:AnimationLoopCount", "animation_loop_count", "number", 0.8),
        new("PostScript:Pages", "page_count", "number", 0.8),
    };

  // Tag names that mark an embedded preview, in any group.
  private static readonly HashSet<string> EmbeddedPreviewTagNames = new(StringComparer.Ordinal)
  {
        "ThumbnailImage", "ThumbnailLength", "PreviewImage", "PreviewTIFF", "PhotoshopThumbnail",
  };

  // Width and height pairs for the corrected dimensions of -a -G1 output, in the order the
  // mapping ranks them; after them comes the TIFF main image (IFD0 or the largest SubIFD image).
  private static readonly (string Width, string Height)[] DimensionPairs =
  {
        ("File:ImageWidth", "File:ImageHeight"),
        ("ExifIFD:ExifImageWidth", "ExifIFD:ExifImageHeight"),
        ("PNG:ImageWidth", "PNG:ImageHeight"),
        ("GIF:ImageWidth", "GIF:ImageHeight"),
        ("RIFF:ImageWidth", "RIFF:ImageHeight"),
    };

  /// <summary>
  /// Maps exiftool output with precise groups (<c>-a -G1</c>). Rows name precise keys; the
  /// embedded-preview signal matches its tag names in any group, the ICC signal any group that
  /// starts with <c>ICC</c>, and the HDR indicator a tag named <c>HDR</c> (only maker notes define
  /// one). <paramref name="sourceFile"/> names the file in rows and warnings. Without
  /// <paramref name="includeCorrectedDimensions"/> no corrected dimensions are added: a video's
  /// corrected dimensions come from ffprobe, which decodes it.
  /// </summary>
  public static MappedTechnicalProfile MapExiftool(
          DiscoveredFileRow discoveredFile,
          JsonElement toolOutput,
          string sourceFile,
          bool includeCorrectedDimensions)
  {
    ArgumentNullException.ThrowIfNull(discoveredFile);
    var evidence = new List<TechnicalMediaProfileEvidenceWrite>();
    var warnings = new List<RawMetadataWarningWrite>();
    if (toolOutput.ValueKind != JsonValueKind.Object)
    {
      return new MappedTechnicalProfile(evidence, warnings);
    }

    var seenProperties = new HashSet<string>(StringComparer.Ordinal);
    foreach (var mapping in ExiftoolGroupMappings)
    {
      if (!seenProperties.Contains(mapping.PropertyName)
              && TryScalarText(toolOutput, mapping.Tag, out var rawValue))
      {
        evidence.Add(Row(sourceFile, mapping.PropertyName, mapping.ValueType, rawValue, mapping.Tag, GroupCategory(mapping.Tag), "exiftool", mapping.Confidence));
        seenProperties.Add(mapping.PropertyName);
      }
    }

    var hasIccGroup = false;
    string? previewKey = null;
    string? hdrKey = null;
    string? hdrValue = null;
    foreach (var property in toolOutput.EnumerateObject())
    {
      var separator = property.Name.IndexOf(':', StringComparison.Ordinal);
      if (separator <= 0)
      {
        continue;
      }

      var tagName = property.Name[(separator + 1)..];
      hasIccGroup |= property.Name.StartsWith("ICC", StringComparison.Ordinal);

      if (previewKey is null && EmbeddedPreviewTagNames.Contains(tagName))
      {
        previewKey = property.Name;
      }

      if (hdrKey is null && tagName == "HDR" && ScalarText(property.Value) is { Length: > 0 } text)
      {
        hdrKey = property.Name;
        hdrValue = text;
      }
    }

    if (hdrKey is not null)
    {
      evidence.Add(Row(sourceFile, "hdr_indicator", "string", hdrValue!, hdrKey, GroupCategory(hdrKey), "exiftool", 0.7));
    }

    if (hasIccGroup)
    {
      evidence.Add(Row(sourceFile, "icc_profile_present", "boolean", "true", "computed:icc_profile_group", "icc_profile", "exiftool", 0.85));
    }

    if (previewKey is not null)
    {
      evidence.Add(Row(sourceFile, "embedded_preview_present", "boolean", "true", previewKey, GroupCategory(previewKey), "exiftool", 0.8));
    }

    if (TryReadInt(toolOutput, "PNG:ColorType", out var pngColorType))
    {
      evidence.Add(Row(sourceFile, "has_alpha", "boolean", pngColorType is 4 or 6 ? "true" : "false", "PNG:ColorType", "png", "exiftool", 0.8));
    }

    if (includeCorrectedDimensions)
    {
      var (width, height) = ReadDimensionPair(toolOutput);
      var orientation = TryReadInt(toolOutput, "IFD0:Orientation", out var mainOrientation)
              ? mainOrientation
              : TryReadInt(toolOutput, "XMP-tiff:Orientation", out var xmpOrientation) ? xmpOrientation : (int?)null;
      AddCorrectedDimensionsAndCompression(discoveredFile, sourceFile, evidence, width, height, orientation, "exiftool");
    }

    AddExtensionMismatchWarning(discoveredFile, sourceFile, toolOutput, warnings);
    return new MappedTechnicalProfile(evidence, warnings);
  }

  public static MappedTechnicalProfile MapFfprobe(DiscoveredFileRow discoveredFile, JsonElement toolOutput, string? sourceFile = null)
  {
    ArgumentNullException.ThrowIfNull(discoveredFile);
    sourceFile ??= discoveredFile.DiscoveredFilePath;
    var evidence = new List<TechnicalMediaProfileEvidenceWrite>();
    var warnings = new List<RawMetadataWarningWrite>();
    if (toolOutput.ValueKind != JsonValueKind.Object)
    {
      return new MappedTechnicalProfile(evidence, warnings);
    }

    if (toolOutput.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object)
    {
      AddScalar(evidence, sourceFile, format, "format_name", "container_format", "string", "ffprobe:format.format_name", 0.9);
      AddScalar(evidence, sourceFile, format, "duration", "duration_seconds", "number", "ffprobe:format.duration", 0.9);
      AddScalar(evidence, sourceFile, format, "bit_rate", "bit_rate", "number", "ffprobe:format.bit_rate", 0.85);
    }

    var videoStreams = 0;
    var audioStreams = 0;
    JsonElement? firstVideo = null;
    JsonElement? firstAudio = null;
    if (toolOutput.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
    {
      foreach (var stream in streams.EnumerateArray())
      {
        if (stream.ValueKind != JsonValueKind.Object
                || !stream.TryGetProperty("codec_type", out var codecType)
                || codecType.ValueKind != JsonValueKind.String)
        {
          continue;
        }

        if (codecType.GetString() == "video")
        {
          videoStreams++;
          firstVideo ??= stream;
        }
        else if (codecType.GetString() == "audio")
        {
          audioStreams++;
          firstAudio ??= stream;
        }
      }
    }

    evidence.Add(Row(sourceFile, "video_stream_count", "number", videoStreams.ToString(CultureInfo.InvariantCulture), "computed:stream_counts", "container", "ffprobe", 0.9));
    evidence.Add(Row(sourceFile, "audio_stream_count", "number", audioStreams.ToString(CultureInfo.InvariantCulture), "computed:stream_counts", "container", "ffprobe", 0.9));
    if (firstVideo is { } video)
    {
      AddScalar(evidence, sourceFile, video, "codec_name", "video_codec", "string", "ffprobe:streams.video.codec_name", 0.9);
      AddScalar(evidence, sourceFile, video, "profile", "video_codec_profile", "string", "ffprobe:streams.video.profile", 0.8);
      AddScalar(evidence, sourceFile, video, "pix_fmt", "pixel_format", "string", "ffprobe:streams.video.pix_fmt", 0.85);
      AddScalar(evidence, sourceFile, video, "chroma_location", "chroma_location", "string", "ffprobe:streams.video.chroma_location", 0.8);
      AddScalar(evidence, sourceFile, video, "nb_frames", "frame_count", "number", "ffprobe:streams.video.nb_frames", 0.85);
      AddScalar(evidence, sourceFile, video, "avg_frame_rate", "frame_rate", "string", "ffprobe:streams.video.avg_frame_rate", 0.8);
      AddScalar(evidence, sourceFile, video, "width", "image_width", "number", "ffprobe:streams.video.width", 0.9);
      AddScalar(evidence, sourceFile, video, "height", "image_height", "number", "ffprobe:streams.video.height", 0.9);
      if (TryReadInt(video, "width", out var width) && TryReadInt(video, "height", out var height) && width > 0 && height > 0)
      {
        evidence.Add(Row(sourceFile, "corrected_width", "number", width.ToString(CultureInfo.InvariantCulture), "computed:orientation_corrected_dimensions", "container", "ffprobe", 0.85));
        evidence.Add(Row(sourceFile, "corrected_height", "number", height.ToString(CultureInfo.InvariantCulture), "computed:orientation_corrected_dimensions", "container", "ffprobe", 0.85));
      }
    }

    if (firstAudio is { } audio)
    {
      AddScalar(evidence, sourceFile, audio, "codec_name", "audio_codec", "string", "ffprobe:streams.audio.codec_name", 0.85);
    }

    return new MappedTechnicalProfile(evidence, warnings);
  }

  private static void AddCorrectedDimensionsAndCompression(
          DiscoveredFileRow discoveredFile,
          string sourceFile,
          List<TechnicalMediaProfileEvidenceWrite> evidence,
          int? width,
          int? height,
          int? orientation,
          string adapter)
  {
    if (width is not > 0 || height is not > 0)
    {
      return;
    }

    // EXIF orientations 5-8 rotate by 90 degrees, swapping display axes.
    var swap = orientation is >= 5 and <= 8;
    var correctedWidth = swap ? height.Value : width.Value;
    var correctedHeight = swap ? width.Value : height.Value;
    evidence.Add(Row(sourceFile, "corrected_width", "number", correctedWidth.ToString(CultureInfo.InvariantCulture), "computed:orientation_corrected_dimensions", "computed", adapter, 0.85));
    evidence.Add(Row(sourceFile, "corrected_height", "number", correctedHeight.ToString(CultureInfo.InvariantCulture), "computed:orientation_corrected_dimensions", "computed", adapter, 0.85));

    var pixels = (long)correctedWidth * correctedHeight;
    if (pixels > 0 && discoveredFile.FileSize > 0)
    {
      var bytesPerPixel = (double)discoveredFile.FileSize / pixels;
      evidence.Add(Row(
              sourceFile,
              "bytes_per_corrected_pixel",
              "number",
              bytesPerPixel.ToString("0.####", CultureInfo.InvariantCulture),
              "computed:bytes_per_corrected_pixel",
              "computed",
              adapter,
              0.6));
    }
  }

  private static void AddExtensionMismatchWarning(DiscoveredFileRow discoveredFile, string sourceFile, JsonElement toolOutput, List<RawMetadataWarningWrite> warnings)
  {
    if (!TryScalarText(toolOutput, "File:FileTypeExtension", out var detectedExtensionRaw))
    {
      return;
    }

    var detectedExtension = detectedExtensionRaw.Trim().ToLowerInvariant();
    var actualExtension = discoveredFile.FileFormat.Trim().ToLowerInvariant();
    if (detectedExtension.Length == 0
            || actualExtension.Length == 0
            || detectedExtension == actualExtension
            || ExtensionAliasGroups.Any(group => group.Contains(detectedExtension) && group.Contains(actualExtension)))
    {
      return;
    }

    var detectedType = TryScalarText(toolOutput, "File:FileType", out var fileType) ? fileType : detectedExtensionRaw;
    warnings.Add(new RawMetadataWarningWrite(
            "format_evidence_mismatch",
            "warning",
            $"File extension '{actualExtension}' disagrees with tool-detected type '{detectedType}' (extension '{detectedExtension}') for '{sourceFile}'. Downstream decode decisions should trust the detected container evidence.",
            "File:FileTypeExtension",
            "file",
            "exiftool",
            sourceFile,
            ContextJson: JsonSerializer.Serialize(new
            {
              actualExtension,
              detectedExtension,
              detectedType,
            })));
  }

  private static void AddScalar(
          List<TechnicalMediaProfileEvidenceWrite> evidence,
          string sourceFile,
          JsonElement container,
          string propertyName,
          string evidenceProperty,
          string valueType,
          string source,
          double confidence)
  {
    if (container.TryGetProperty(propertyName, out var value)
            && ScalarText(value) is { Length: > 0 } rawValue)
    {
      evidence.Add(Row(sourceFile, evidenceProperty, valueType, rawValue, source, "container", "ffprobe", confidence));
    }
  }

  private static TechnicalMediaProfileEvidenceWrite Row(
          string sourceFile,
          string propertyName,
          string valueType,
          string rawValue,
          string source,
          string sourceCategory,
          string adapter,
          double confidence)
  {
    var normalizedValue = valueType == "number" ? NormalizeNumber(rawValue) : rawValue.Trim();
    return new TechnicalMediaProfileEvidenceWrite(
            propertyName,
            normalizedValue,
            valueType,
            rawValue,
            source,
            sourceCategory,
            adapter,
            sourceFile,
            confidence,
            PrimaryFileRelationship);
  }

  private static string? NormalizeNumber(string rawValue)
  {
    var trimmed = rawValue.Trim();
    if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
    {
      return parsed.ToString("R", CultureInfo.InvariantCulture);
    }

    // Multi-channel tuples such as a per-channel bit depth of "8 8 8"
    // normalize to the leading channel value while the raw tuple is kept.
    var firstToken = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    if (firstToken is not null
            && firstToken != trimmed
            && double.TryParse(firstToken, NumberStyles.Float, CultureInfo.InvariantCulture, out var firstParsed)
            && double.IsFinite(firstParsed))
    {
      return firstParsed.ToString("R", CultureInfo.InvariantCulture);
    }

    return null;
  }

  private static (int? Width, int? Height) ReadDimensionPair(JsonElement toolOutput)
  {
    foreach (var (widthKey, heightKey) in DimensionPairs)
    {
      if (TryReadInt(toolOutput, widthKey, out var width) && width > 0
              && TryReadInt(toolOutput, heightKey, out var height) && height > 0)
      {
        return (width, height);
      }
    }

    return MetadataEvidenceMapper.TiffMainImage(toolOutput) is { } main
            ? (main.PixelWidth, main.PixelHeight)
            : (null, null);
  }

  /// <summary>
  /// The category of a precise exiftool key: the EXIF IFDs are <c>exif</c>, XMP namespaces
  /// <c>xmp</c>, ICC groups <c>icc_profile</c>; any other group is its lower-case name.
  /// </summary>
  private static string GroupCategory(string key)
  {
    var group = key[..key.IndexOf(':', StringComparison.Ordinal)];
    if (group.StartsWith("XMP", StringComparison.Ordinal))
    {
      return "xmp";
    }

    if (group.StartsWith("ICC", StringComparison.Ordinal))
    {
      return "icc_profile";
    }

    return group is "IFD0" or "IFD1" or "ExifIFD" or "GPS" or "InteropIFD" || group.StartsWith("SubIFD", StringComparison.Ordinal)
            ? "exif"
            : group.ToLowerInvariant();
  }

  private static bool TryReadInt(JsonElement container, string propertyName, out int value)
  {
    value = 0;
    if (!container.TryGetProperty(propertyName, out var element))
    {
      return false;
    }

    if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value))
    {
      return true;
    }

    return element.ValueKind == JsonValueKind.String
            && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
  }

  private static bool TryScalarText(JsonElement toolOutput, string tag, out string rawValue)
  {
    rawValue = string.Empty;
    if (toolOutput.TryGetProperty(tag, out var value) && ScalarText(value) is { Length: > 0 } text)
    {
      rawValue = text;
      return true;
    }

    return false;
  }

  private static string? ScalarText(JsonElement value) => value.ValueKind switch
  {
    JsonValueKind.String => value.GetString(),
    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
    _ => null,
  };
}
