using System.Text.Json;
using Minnex.Photos.Sidecar;

internal static partial class MetadataToolFieldMapperTests
{
  public static void Run()
  {
    MapsExiftoolTagsToNormalizedFieldsWithProvenance();
    NormalizesExiftoolDateTimeVariants();
    FlagsInvalidDateTimeValuesWithoutDroppingRawValues();
    MapsFfprobeFormatAndVideoStreamFields();
    MapsPngGifAndWebpDimensionTags();
    RunEvidenceMapping();
  }

  private static void MapsPngGifAndWebpDimensionTags()
  {
    // Tag names as exiftool -json -a -G1 -n reports them for PNG, GIF and WEBP files.
    foreach (var (group, fileType) in new[] { ("PNG", "PNG"), ("GIF", "GIF"), ("RIFF", "WEBP") })
    {
      var mapped = MapExiftoolOutput("image", $$"""
                  {
                    "SourceFile": "photos/image",
                    "File:FileType": "{{fileType}}",
                    "{{group}}:ImageWidth": 37,
                    "{{group}}:ImageHeight": 21
                  }
                  """);

      var width = mapped.Candidates.Single(field => field.NormalizedName == "image_width");
      var height = mapped.Candidates.Single(field => field.NormalizedName == "image_height");
      Require(width.NormalizedValue == "37" && width.Source == $"{group}:ImageWidth", $"{fileType} files should map {group}:ImageWidth to image_width.");
      Require(height.NormalizedValue == "21" && height.Source == $"{group}:ImageHeight", $"{fileType} files should map {group}:ImageHeight to image_height.");
      Require(width.SourceCategory == group.ToLowerInvariant() && height.SourceCategory == width.SourceCategory, $"{fileType} dimensions should carry the {group} source category that the resolution rules match.");
    }
  }

  private static void MapsExiftoolTagsToNormalizedFieldsWithProvenance()
  {
    var mapped = MapExiftoolOutput("a.jpg", """
                {
                  "SourceFile": "photos/a.jpg",
                  "ExifIFD:DateTimeOriginal": "2019:06:15 14:32:00",
                  "Composite:GPSLatitude": 59.9127055555556,
                  "Composite:GPSLongitude": 10.7460923,
                  "IFD0:Make": "  Canon  ",
                  "File:MIMEType": "image/jpeg",
                  "File:ImageWidth": 1076
                }
                """);

    Require(mapped.Warnings.Count == 0, "Healthy exiftool output should map without warnings.");
    var timestamp = mapped.Candidates.Single(field => field.Source == "ExifIFD:DateTimeOriginal");
    Require(timestamp.NormalizedName == "timestamp" && timestamp.NormalizedValue == "2019-06-15T14:32:00", "EXIF timestamps should normalize to ISO-8601.");
    Require(timestamp.RawValue == "2019:06:15 14:32:00", "Raw exiftool values should be preserved for audit.");
    Require(timestamp.SourceCategory == "exif" && timestamp.ExtractedByAdapter == "exiftool", "Mapped fields should carry full source provenance.");
    Require(timestamp.SourceFile == "a.jpg", "Mapped fields should name the file the value was read from, without its folder.");
    var latitude = mapped.Candidates.Single(field => field.NormalizedName == "latitude");
    Require(latitude.SourceCategory == "composite" && latitude.ValueType == "coordinate", "GPS fields should map from Composite tags as coordinates.");
    Require(latitude.NormalizedValue!.StartsWith("59.9127", StringComparison.Ordinal), "GPS coordinates should keep numeric decimal-degree values.");
    var make = mapped.Candidates.Single(field => field.NormalizedName == "camera_make");
    Require(make.NormalizedValue == "Canon", "String values should trim surrounding whitespace.");
    Require(mapped.Candidates.Single(field => field.NormalizedName == "image_width").NormalizedValue == "1076", "Numeric tag values should normalize through invariant formatting.");
  }

  private static void NormalizesExiftoolDateTimeVariants()
  {
    Require(Normalize("datetime", "\"2019:06:15 14:32:00+02:00\"") == "2019-06-15T14:32:00+02:00", "Offset-carrying EXIF timestamps should preserve the offset.");
    Require(Normalize("datetime", "\"2019:06:15 14:32:00.123\"") == "2019-06-15T14:32:00", "Sub-second EXIF timestamps should normalize to whole seconds.");
    Require(Normalize("datetime", "\"2019:06:15\"") == "2019-06-15T00:00:00", "Date-only EXIF values should normalize to midnight.");
  }

  private static void FlagsInvalidDateTimeValuesWithoutDroppingRawValues()
  {
    var mapped = MapExiftoolOutput("reset.jpg", """
                {
                  "SourceFile": "photos/reset.jpg",
                  "ExifIFD:DateTimeOriginal": "0000:00:00 00:00:00"
                }
                """);

    var timestamp = mapped.Candidates.Single(field => field.Source == "ExifIFD:DateTimeOriginal");
    Require(timestamp.NormalizedValue is null, "Camera-reset zero dates should not produce a normalized value.");
    Require(timestamp.RawValue == "0000:00:00 00:00:00", "Unparseable values should keep the raw value for resolution-stage visibility.");
    Require(timestamp.ConfidenceHint == 0.0, "Unparseable values should carry zero confidence.");
    Require(mapped.Warnings.Single().WarningType == "invalid_datetime_value", "Invalid datetimes should emit a normalization warning.");
  }

  private static void MapsFfprobeFormatAndVideoStreamFields()
  {
    using var document = JsonDocument.Parse("""
                {
                  "format": { "format_name": "avi", "duration": "6.360000", "bit_rate": "794296" },
                  "streams": [
                    { "codec_type": "audio", "codec_name": "mp3" },
                    { "codec_type": "video", "codec_name": "mpeg4", "width": 320, "height": 240 }
                  ]
                }
                """);

    var mapped = FfprobeRawMetadataMapper.Map("C:/videos/clip.avi", document.RootElement);

    Require(mapped.Warnings.Count == 0, "Healthy ffprobe output should map without warnings.");
    var duration = mapped.Fields.Single(field => field.NormalizedName == "duration");
    Require(duration.NormalizedValue == "6.36" && duration.RawValue == "6.360000", "Container duration should normalize numerically while keeping the raw value.");
    Require(duration.Source == "ffprobe:format.duration" && duration.ExtractedByAdapter == "ffprobe", "Ffprobe fields should carry ffprobe source provenance.");
    Require(mapped.Fields.Single(field => field.NormalizedName == "container_format").NormalizedValue == "avi", "Container format should map from format_name.");
    Require(mapped.Fields.Single(field => field.NormalizedName == "video_codec").NormalizedValue == "mpeg4", "The first video stream should contribute codec fields.");
    Require(mapped.Fields.Single(field => field.NormalizedName == "image_width").NormalizedValue == "320", "Video stream dimensions should map to image width and height.");
    Require(mapped.Fields.All(field => field.SourceCategory == "container"), "Ffprobe fields should use the container source category.");
  }

  private static string? Normalize(string valueType, string jsonValue)
  {
    using var document = JsonDocument.Parse(jsonValue);
    var rawValue = document.RootElement.ValueKind == JsonValueKind.String ? document.RootElement.GetString()! : document.RootElement.GetRawText();
    var (normalized, warning) = MetadataValueNormalization.Normalize(valueType, document.RootElement, rawValue);
    Require(warning is null, $"Value '{rawValue}' should normalize without warnings.");
    return normalized;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
