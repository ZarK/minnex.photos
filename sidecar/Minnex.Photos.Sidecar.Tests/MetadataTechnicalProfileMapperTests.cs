using System.Text.Json;
using Minnex.Photos.Sidecar;

internal static class MetadataTechnicalProfileMapperTests
{
  public static void Run()
  {
    MapsExiftoolTechnicalEvidenceWithCorrectedDimensions();
    MapsAnimationPreviewAndAlphaSignals();
    WarnsOnExtensionEvidenceMismatchButNotOnSpellingAliases();
    MapsFfprobeStreamAndContainerEvidence();
    LeavesMissingTechnicalValuesAbsent();
    NormalizesMultiChannelBitDepthAndUnavailableNumbers();
  }

  private static void NormalizesMultiChannelBitDepthAndUnavailableNumbers()
  {
    using var multiChannel = JsonDocument.Parse("""
                { "File:FileType": "PNG", "File:FileTypeExtension": "PNG", "File:BitsPerSample": "8 8 8" }
                """);
    var mapped = MapExiftool(DiscoveredFile("a.png", "png", 1000), multiChannel.RootElement);
    var bitDepth = mapped.Evidence.Single(row => row.PropertyName == "bits_per_sample");
    Require(bitDepth.PropertyValue == "8" && bitDepth.RawValue == "8 8 8", "Per-channel bit depth tuples should normalize to the channel value while keeping the raw tuple.");

    using var unavailable = JsonDocument.Parse("""
                { "format": { "format_name": "avi", "duration": "N/A" }, "streams": [] }
                """);
    var probed = MetadataTechnicalProfileMapper.MapFfprobe(DiscoveredFile("clip.avi", "avi", 1000), unavailable.RootElement);
    var duration = probed.Evidence.Single(row => row.PropertyName == "duration_seconds");
    Require(duration.PropertyValue is null && duration.RawValue == "N/A", "Unavailable ffprobe numbers should keep the raw marker with no normalized value.");
  }

  private static void MapsExiftoolTechnicalEvidenceWithCorrectedDimensions()
  {
    using var document = JsonDocument.Parse("""
                {
                  "SourceFile": "photos/a.jpg",
                  "File:FileType": "JPEG",
                  "File:FileTypeExtension": "JPG",
                  "File:MIMEType": "image/jpeg",
                  "File:ImageWidth": 4032,
                  "File:ImageHeight": 3024,
                  "IFD0:Orientation": 6,
                  "File:BitsPerSample": 8,
                  "File:ColorComponents": 3,
                  "File:YCbCrSubSampling": "2 2",
                  "ExifIFD:ColorSpace": 1,
                  "ICC_Profile:ProfileDescription": "Display P3",
                  "ICC-header:ColorSpaceData": "RGB"
                }
                """);

    var mapped = MapExiftool(DiscoveredJpeg(fileSize: 2_438_553), document.RootElement);

    Require(mapped.Warnings.Count == 0, "Matching extensions should not warn.");
    Require(Value(mapped, "mime_type") == "image/jpeg", "MIME evidence should map from exiftool.");
    Require(Value(mapped, "corrected_width") == "3024" && Value(mapped, "corrected_height") == "4032", "Orientation 6 should swap display dimensions.");
    Require(Value(mapped, "orientation") == "6", "Orientation should persist as evidence.");
    Require(Value(mapped, "bits_per_sample") == "8" && Value(mapped, "chroma_subsampling") == "2 2", "Bit depth and chroma subsampling should persist where exposed.");
    Require(Value(mapped, "icc_profile_present") == "true" && Value(mapped, "icc_profile_description") == "Display P3", "ICC presence and description should persist.");
    var bytesPerPixel = double.Parse(Value(mapped, "bytes_per_corrected_pixel")!, System.Globalization.CultureInfo.InvariantCulture);
    Require(Math.Abs(bytesPerPixel - 0.2) < 0.01, $"Bytes per corrected pixel should derive from file size and corrected area, got {bytesPerPixel}.");
    Require(mapped.Evidence.All(row => row.ExtractedByAdapter is "exiftool"), "Exiftool evidence should carry tool provenance.");
  }

  private static void MapsAnimationPreviewAndAlphaSignals()
  {
    using var document = JsonDocument.Parse("""
                {
                  "SourceFile": "photos/a.png",
                  "File:FileType": "PNG",
                  "File:FileTypeExtension": "PNG",
                  "PNG:ColorType": 6,
                  "PNG:AnimationFrames": 12,
                  "PNG:AnimationPlays": 0,
                  "IFD1:ThumbnailImage": "(Binary data 4859 bytes, use -b option to extract)"
                }
                """);

    var mapped = MapExiftool(DiscoveredFile("a.png", "png", 1000), document.RootElement);

    Require(Value(mapped, "has_alpha") == "true", "PNG color type 6 should record alpha capability.");
    Require(Value(mapped, "animation_frame_count") == "12" && Value(mapped, "animation_loop_count") == "0", "Animation semantics should persist where exposed.");
    Require(Value(mapped, "embedded_preview_present") == "true", "Embedded preview signals should persist.");
  }

  private static void WarnsOnExtensionEvidenceMismatchButNotOnSpellingAliases()
  {
    using var mismatch = JsonDocument.Parse("""
                { "File:FileType": "TXT", "File:FileTypeExtension": "TXT", "File:MIMEType": "text/plain" }
                """);
    var warned = MapExiftool(DiscoveredFile("plain_text.jpg", "jpg", 100), mismatch.RootElement);
    var warning = warned.Warnings.Single();
    Require(warning.WarningType == "format_evidence_mismatch", "Extension-versus-detected-type contradictions should warn.");
    Require(warning.Message.Contains("'jpg'", StringComparison.Ordinal) && warning.Message.Contains("TXT", StringComparison.Ordinal), "Mismatch warnings should carry both sides of the evidence.");
    Require(warning.ContextJson is not null && warning.ContextJson.Contains("detectedExtension", StringComparison.Ordinal), "Mismatch warnings should carry structured detail for downstream fallback decisions.");

    using var alias = JsonDocument.Parse("""
                { "File:FileType": "JPEG", "File:FileTypeExtension": "JPG" }
                """);
    var aliased = MapExiftool(DiscoveredFile("photo.jpeg", "jpeg", 100), alias.RootElement);
    Require(aliased.Warnings.Count == 0, "Spelling-level extension aliases must not warn.");

    foreach (var (fileName, format, detectedType, detectedExtension) in new[]
    {
      ("photo.jfif", "jfif", "JPEG", "JPG"),
      ("photo.hif", "hif", "HEIC", "HEIC"),
      ("clip.mpeg", "mpeg", "MPEG", "MPG"),
      ("clip.mp4v", "mp4v", "MP4", "MP4"),
      ("clip.dif", "dif", "DV", "DV"),
      ("shot.ori", "ori", "ORF", "ORF"),
      ("img.ff", "ff", "FARBFELD", "FARBFELD"),
      ("img.j2c", "j2c", "J2C", "J2K"),
      ("clip.dvr-ms", "dvr-ms", "ASF", "ASF"),
      ("clip.ismv", "ismv", "MP4", "MP4"),
      ("clip.ogm", "ogm", "OGG", "OGV"),
    })
    {
      using var spellingAlias = JsonDocument.Parse($$"""
                  { "File:FileType": "{{detectedType}}", "File:FileTypeExtension": "{{detectedExtension}}" }
                  """);
      var mappedAlias = MapExiftool(DiscoveredFile(fileName, format, 100), spellingAlias.RootElement);
      Require(mappedAlias.Warnings.Count == 0, $"{fileName} read as {detectedExtension} must not emit format_evidence_mismatch.");
    }

    using var mp4Detected = JsonDocument.Parse("""
                { "File:FileType": "MP4", "File:FileTypeExtension": "MP4" }
                """);
    var insvWarned = MapExiftool(DiscoveredFile("clip.insv", "insv", 100), mp4Detected.RootElement);
    Require(insvWarned.Warnings.Single().WarningType == "format_evidence_mismatch", ".insv read as MP4 must emit format_evidence_mismatch.");
  }

  private static void MapsFfprobeStreamAndContainerEvidence()
  {
    using var document = JsonDocument.Parse("""
                {
                  "format": { "format_name": "avi", "duration": "6.360000", "bit_rate": "794296" },
                  "streams": [
                    { "codec_type": "video", "codec_name": "mpeg4", "profile": "Advanced Simple Profile", "pix_fmt": "yuv420p", "chroma_location": "left", "nb_frames": "159", "avg_frame_rate": "25/1", "width": 320, "height": 240 },
                    { "codec_type": "audio", "codec_name": "mp3" }
                  ]
                }
                """);

    var mapped = MetadataTechnicalProfileMapper.MapFfprobe(DiscoveredFile("clip.avi", "avi", 631_466), document.RootElement);

    Require(mapped.Warnings.Count == 0, "Healthy ffprobe output should map without warnings.");
    Require(Value(mapped, "container_format") == "avi" && Value(mapped, "video_codec") == "mpeg4", "Container and codec evidence should persist.");
    Require(Value(mapped, "pixel_format") == "yuv420p" && Value(mapped, "frame_count") == "159", "Pixel format and frame semantics should persist.");
    Require(Value(mapped, "video_stream_count") == "1" && Value(mapped, "audio_stream_count") == "1" && Value(mapped, "audio_codec") == "mp3", "Stream counts and audio codec should persist.");
    Require(Value(mapped, "corrected_width") == "320" && Value(mapped, "corrected_height") == "240", "Video display dimensions should persist as corrected dimensions.");
    Require(mapped.Evidence.All(row => row.ExtractedByAdapter == "ffprobe"), "Ffprobe evidence should carry tool provenance.");
  }

  private static void LeavesMissingTechnicalValuesAbsent()
  {
    using var document = JsonDocument.Parse("""
                { "File:FileType": "SVG", "File:FileTypeExtension": "SVG", "File:MIMEType": "image/svg+xml" }
                """);

    var mapped = MapExiftool(DiscoveredFile("chart.svg", "svg", 5000), document.RootElement);

    Require(mapped.Evidence.All(row => row.PropertyName is "detected_file_type" or "detected_file_type_extension" or "mime_type"), "Formats without probeable pixel data should only record identity evidence, with no readiness or dimension claims.");
    Require(!mapped.Evidence.Any(row => row.PropertyName is "corrected_width" or "bytes_per_corrected_pixel"), "Missing dimensions must stay absent instead of blocking extraction.");
  }

  /// <summary>Maps exiftool output with precise groups (<c>-a -G1</c>) as the evidence mapping maps an image.</summary>
  private static MappedTechnicalProfile MapExiftool(DiscoveredFileRow file, JsonElement output) =>
          MetadataTechnicalProfileMapper.MapExiftool(file, output, Path.GetFileName(file.DiscoveredFilePath), includeCorrectedDimensions: true);

  private static string? Value(MappedTechnicalProfile mapped, string propertyName) =>
          mapped.Evidence.SingleOrDefault(row => row.PropertyName == propertyName)?.PropertyValue;

  private static DiscoveredFileRow DiscoveredJpeg(long fileSize) => DiscoveredFile("a.jpg", "jpg", fileSize);

  private static DiscoveredFileRow DiscoveredFile(string fileName, string fileFormat, long fileSize) => new(
          $"discovered_{fileName}",
          "job_technical_profile",
          null,
          $"file_copy_{fileName}",
          $"file_copy_revision_{fileName}",
          $"minnex_item_{fileName}",
          "new",
          Path.Combine("C:", "photos", fileName),
          fileName,
          Path.Combine("C:", "photos"),
          fileSize,
          "2026-01-01T00:00:00.000Z",
          fileFormat,
          "2026-01-01T00:00:00.000Z",
          Path.Combine("C:", "photos", fileName),
          FileCopyRevisions.Active,
          $"file_copy_revision_{fileName}");

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
