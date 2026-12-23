using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>One candidate as a mapper or parser produces it, before the mapping gives it its address.</summary>
public sealed record RawMetadataFieldWrite(
        string NormalizedName,
        string? NormalizedValue,
        string ValueType,
        string RawValue,
        string Source,
        string SourceCategory,
        string ExtractedByAdapter,
        string SourceFile,
        double? ConfidenceHint,
        string RecordRelationship);

/// <summary>One extraction warning: a stored note, or a warning the mapping derives from the evidence.</summary>
public sealed record RawMetadataWarningWrite(
        string WarningType,
        string Severity,
        string Message,
        string Source,
        string SourceCategory,
        string ExtractedByAdapter,
        string SourceFile,
        string? ContextJson = null);

/// <summary>One detected sidecar file of a media file, by name.</summary>
public sealed record DetectedSidecarWrite(
        string SidecarPath,
        string SidecarType,
        string SourceCategory,
        string DetectedByAdapter,
        string Relationship,
        string Status);

/// <summary>One technical media profile property of a file.</summary>
public sealed record TechnicalMediaProfileEvidenceWrite(
        string PropertyName,
        string? PropertyValue,
        string ValueType,
        string RawValue,
        string Source,
        string SourceCategory,
        string ExtractedByAdapter,
        string SourceFile,
        double? ConfidenceHint,
        string EvidenceRelationship);

/// <summary>One (field, category, source) that the mapping can produce; Field is the normalized name.</summary>
public sealed record CatalogSource(string Field, string Category, string Source);

/// <summary>
/// The candidates, warnings, technical profile and sidecar rows of one evidence document. Each
/// candidate's <see cref="RawMetadataFieldRow.FieldId"/> is its evidence address and its
/// <see cref="RawMetadataFieldRow.FieldIndex"/> its order.
/// </summary>
/// <param name="PathTime">What the file's path said about its capture time, as the mapping read it.</param>
public sealed record MappedEvidence(
        IReadOnlyList<RawMetadataFieldRow> Candidates,
        IReadOnlyList<RawMetadataWarningWrite> Warnings,
        IReadOnlyList<TechnicalMediaProfileEvidenceWrite> TechnicalProfile,
        IReadOnlyList<DetectedSidecarWrite> Sidecars,
        PathTimeReading? PathTime = null);

/// <summary>One image of a TIFF-based file: its exiftool group, its width and height values as exiftool gave them, and its size.</summary>
public readonly record struct TiffImage(string Group, JsonElement Width, JsonElement Height, int PixelWidth, int PixelHeight)
{
  public long Pixels => (long)PixelWidth * PixelHeight;
}

/// <summary>
/// Turns an evidence document into metadata candidates. It is the one mapping from tool output to
/// candidates; candidates are never stored. Candidate order: the media file's exiftool rows in
/// table order, its ffprobe rows, the sidecar files in detection order, the file-name date, the
/// folder date, and the file's modified and created times.
/// </summary>
public static class MetadataEvidenceMapper
{
  /// <summary>Changes whenever the mapping changes what it produces.</summary>
  public const int Version = 10;

  private const string ExiftoolAdapter = "exiftool";
  private const string FilesystemAdapter = "filesystem";
  private const string FilesystemCategory = "filesystem";
  private const string XmpSidecarCategory = "xmp_sidecar";
  private const string VideoThmSidecarCategory = "video_thm_sidecar";
  private const string PrimaryFileRelationship = "primary_file";
  private const string SidecarRelationship = "sidecar";
  private const string CatalogueRecordRelationship = "catalogue_record";
  private const string SidecarDetector = "sidecar_detector";
  private const string ModifiedTimeSource = "filesystem:modified";
  private const string CreatedTimeSource = "filesystem:created";
  private const double ModifiedTimeConfidence = 0.05;
  private const double CreatedTimeConfidence = 0.04;
  private const string Ifd0Group = "IFD0";
  private const string SubIfdGroup = "SubIFD";
  private const string ImageWidthTag = "ImageWidth";
  private const string ImageHeightTag = "ImageHeight";

  /// <summary>
  /// One exiftool key: the candidate's normalized name, its category, its value type and confidence.
  /// <c>Sidecar</c> rows also run over XMP sidecar files, with category <c>xmp_sidecar</c>.
  /// <c>Pair</c> names the key that completes a width and height or latitude and longitude pair.
  /// <c>SourceOverride</c> replaces <c>Key</c> as the candidate source when set.
  /// </summary>
  private sealed record ExiftoolRow(string Key, string Field, string Category, string ValueType, double Confidence, bool Sidecar = false, string? Pair = null, string? SourceOverride = null);

  private static readonly ExiftoolRow[] ExiftoolRows =
  {
        new("Composite:SubSecDateTimeOriginal", "timestamp", "composite", "datetime", 0.95),
        new("ExifIFD:DateTimeOriginal", "timestamp", "exif", "datetime", 0.95),
        new("IFD0:DateTimeOriginal", "timestamp", "exif", "datetime", 0.95),
        new("CanonRaw:DateTimeOriginal", "timestamp", "makernotes", "datetime", 0.9),
        new("ExifIFD:CreateDate", "timestamp", "exif", "datetime", 0.9),
        new("XMP-photoshop:DateCreated", "timestamp", "xmp", "datetime", 0.85, Sidecar: true),
        new("XMP-exif:DateTimeOriginal", "timestamp", "xmp", "datetime", 0.85, Sidecar: true),
        // The IPTC date and time created, as exiftool joins them; Composite:DateTimeOriginal is the
        // same join, which exiftool makes only when the file has no DateTimeOriginal.
        new("Composite:DateTimeCreated", "timestamp", "composite", "datetime", 0.85),
        new("Composite:DateTimeOriginal", "timestamp", "composite", "datetime", 0.8),
        new("XMP-exif:DateTimeDigitized", "timestamp", "xmp", "datetime", 0.8, Sidecar: true),
        new("Keys:CreationDate", "timestamp", "quicktime", "datetime", 0.9),
        // The camcorder's recording time in an AVCHD stream (.MTS, .M2TS): local time with its zone.
        new("H264:DateTimeOriginal", "timestamp", "quicktime", "datetime_h264", 0.9),
        new("QuickTime:CreateDate", "timestamp", "quicktime", "datetime_utc", 0.85),
        new("RIFF:DateTimeOriginal", "timestamp", "riff", "datetime", 0.85),
        new("Matroska:DateTimeOriginal", "timestamp", "matroska", "datetime_utc", 0.85),
        new("ASF:CreationDate", "timestamp", "asf", "datetime_utc", 0.85),
        new("FlashPix:CreateDate", "timestamp", "flashpix", "datetime", 0.8),
        // The IPTC date created alone is a day without a time.
        new("IPTC:DateCreated", "timestamp", "iptc", "datetime", 0.75),
        new("XMP-xmp:CreateDate", "timestamp", "xmp", "datetime", 0.8, Sidecar: true),
        // The GPS receiver's time in UTC. A camera can keep a stale fix, so it ranks below names and paths.
        new("Composite:GPSDateTime", "timestamp", "composite", "datetime_utc", 0.5),
        new("IFD0:ModifyDate", "timestamp", "exif", "datetime", 0.7),
        new("XMP-xmp:ModifyDate", "timestamp", "xmp", "datetime", 0.6, Sidecar: true),
        new("Composite:GPSLatitude", "latitude", "composite", "coordinate", 0.95, Pair: "Composite:GPSLongitude"),
        new("Composite:GPSLongitude", "longitude", "composite", "coordinate", 0.95, Pair: "Composite:GPSLatitude"),
        new("XMP-exif:GPSLatitude", "latitude", "xmp", "coordinate", 0.85, Sidecar: true, Pair: "XMP-exif:GPSLongitude"),
        new("XMP-exif:GPSLongitude", "longitude", "xmp", "coordinate", 0.85, Sidecar: true, Pair: "XMP-exif:GPSLatitude"),
        new("Composite:GPSAltitude", "altitude", "composite", "number", 0.9, Sidecar: true),
        new("IFD0:Make", "camera_make", "exif", "string", 0.9),
        new("IFD0:Model", "camera_model", "exif", "string", 0.9),
        new("ExifIFD:Make", "camera_make", "exif", "string", 0.85),
        new("ExifIFD:Model", "camera_model", "exif", "string", 0.85),
        new("CanonRaw:Make", "camera_make", "makernotes", "string", 0.85),
        new("CanonRaw:Model", "camera_model", "makernotes", "string", 0.85),
        new("XMP-tiff:Make", "camera_make", "xmp", "string", 0.8, Sidecar: true),
        new("XMP-tiff:Model", "camera_model", "xmp", "string", 0.8, Sidecar: true),
        new("Keys:Make", "camera_make", "quicktime", "string", 0.85),
        new("Keys:Model", "camera_model", "quicktime", "string", 0.85),
        new("UserData:Make", "camera_make", "quicktime", "string", 0.8),
        new("UserData:Model", "camera_model", "quicktime", "string", 0.8),
        new("H264:Make", "camera_make", "quicktime", "h264_make", 0.8),
        new("H264:Model", "camera_model", "quicktime", "string", 0.8),
        new("ExifIFD:LensModel", "lens_model", "exif", "string", 0.9),
        new("XMP-exifEX:LensModel", "lens_model", "xmp", "string", 0.85, Sidecar: true),
        new("XMP-aux:Lens", "lens_model", "xmp", "string", 0.8, Sidecar: true),
        new("Canon:LensModel", "lens_model", "makernotes", "string", 0.8),
        new("ExifIFD:FNumber", "aperture", "exif", "number", 0.9),
        new("IFD0:FNumber", "aperture", "exif", "number", 0.85),
        new("Composite:Aperture", "aperture", "composite", "number", 0.85),
        new("XMP-exif:FNumber", "aperture", "xmp", "number", 0.8, Sidecar: true),
        new("ExifIFD:ExposureTime", "exposure_time", "exif", "number", 0.9),
        new("IFD0:ExposureTime", "exposure_time", "exif", "number", 0.85),
        new("Composite:ShutterSpeed", "exposure_time", "composite", "number", 0.85),
        new("XMP-exif:ExposureTime", "exposure_time", "xmp", "number", 0.8, Sidecar: true),
        new("ExifIFD:ISO", "iso", "exif", "integer", 0.9),
        new("IFD0:ISO", "iso", "exif", "integer", 0.85),
        new("XMP-exif:ISO", "iso", "xmp", "integer", 0.8, Sidecar: true),
        // A value exiftool computes, often from maker notes and often not a whole number: the last ISO source.
        new("Composite:ISO", "iso", "composite", "integer", 0.75),
        new("ExifIFD:FocalLength", "focal_length", "exif", "number", 0.9),
        new("IFD0:FocalLength", "focal_length", "exif", "number", 0.85),
        new("XMP-exif:FocalLength", "focal_length", "xmp", "number", 0.8, Sidecar: true),
        new("ExifIFD:Flash", "flash_fired", "exif", "flash", 0.9),
        new("IFD0:Flash", "flash_fired", "exif", "flash", 0.85),
        new("XMP-exif:FlashFired", "flash_fired", "xmp", "boolean", 0.8, Sidecar: true),
        new("XMP-xmp:Rating", "rating", "xmp", "integer", 0.85, Sidecar: true),
        new("IFD0:Orientation", "orientation", "exif", "number", 0.9),
        new("File:ImageWidth", "image_width", "file", "number", 0.8, Pair: "File:ImageHeight"),
        new("File:ImageHeight", "image_height", "file", "number", 0.8, Pair: "File:ImageWidth"),
        new("ExifIFD:ExifImageWidth", "image_width", "exif", "number", 0.7, Pair: "ExifIFD:ExifImageHeight"),
        new("ExifIFD:ExifImageHeight", "image_height", "exif", "number", 0.7, Pair: "ExifIFD:ExifImageWidth"),
        new("PNG:ImageWidth", "image_width", "png", "number", 0.8, Pair: "PNG:ImageHeight"),
        new("PNG:ImageHeight", "image_height", "png", "number", 0.8, Pair: "PNG:ImageWidth"),
        new("GIF:ImageWidth", "image_width", "gif", "number", 0.8, Pair: "GIF:ImageHeight"),
        new("GIF:ImageHeight", "image_height", "gif", "number", 0.8, Pair: "GIF:ImageWidth"),
        new("RIFF:ImageWidth", "image_width", "riff", "number", 0.8, Pair: "RIFF:ImageHeight"),
        new("RIFF:ImageHeight", "image_height", "riff", "number", 0.8, Pair: "RIFF:ImageWidth"),
        // The main image size of TIFF and RAW files that carry no other size: the largest of the IFD0
        // image and the SubIFD images (see TiffMainImage). Only the larger one is a candidate, because
        // in RAW files IFD0 often holds a preview and the full image is in a SubIFD. The SubIFD rows
        // read the largest SubIFD image, whichever group (SubIFD, SubIFD1, SubIFD2...) holds it.
        new("SubIFD:ImageWidth", "image_width", "exif", "number", 0.7, Pair: "SubIFD:ImageHeight"),
        new("SubIFD:ImageHeight", "image_height", "exif", "number", 0.7, Pair: "SubIFD:ImageWidth"),
        new("IFD0:ImageWidth", "image_width", "exif", "number", 0.7, Pair: "IFD0:ImageHeight"),
        new("IFD0:ImageHeight", "image_height", "exif", "number", 0.7, Pair: "IFD0:ImageWidth"),
        new("File:MIMEType", "mime_type", "file", "string", 0.9),
        new("File:FileType", "file_type", "file", "string", 0.9),
        new("QuickTime:Duration", "duration", "quicktime", "number", 0.9),
        new("XMP-dc:Title", "title", "xmp", "string", 0.85, Sidecar: true),
        new("IPTC:ObjectName", "title", "iptc", "string", 0.8),
        new("XMP-dc:Description", "description", "xmp", "string", 0.85, Sidecar: true),
        new("IPTC:Caption-Abstract", "description", "iptc", "string", 0.8),
        new("XMP-dc:Subject", "keywords", "xmp", "list", 0.85, Sidecar: true),
        new("IPTC:Keywords", "keywords", "iptc", "list", 0.8),
    };

  private static readonly ExiftoolRow[] SidecarRows = ExiftoolRows
          .Where(row => row.Sidecar)
          .Select(row => row with { Category = XmpSidecarCategory })
          .ToArray();

  /// <summary>
  /// Standalone XMP sidecars written by <c>osxphotos</c> (without an accompanying <c>.osxphotos.json</c>):
  /// capture timestamps are tagged under <c>osxphotos</c> so they rank alongside unchanged <c>osxphotos:date</c>
  /// (below filename dates) rather than at third-party XMP sidecar priority. ModifyDate stays at modify-date priority.
  /// </summary>
  private static readonly ExiftoolRow[] OsxPhotosXmpSidecarRows = SidecarRows
          .Select(row => row.Field == "timestamp" && row.Key != "XMP-xmp:ModifyDate"
              ? row with { Category = OsxPhotosJson.SourceCategory, Confidence = Math.Min(row.Confidence, 0.75), SourceOverride = $"{OsxPhotosJson.SourceCategory}:{row.Key}" }
              : row)
          .ToArray();

  /// <summary>
  /// EXIF camera, date, exposure, and GPS tags read from a companion video <c>.thm</c> JPEG thumbnail.
  /// Ranks below the video's own embedded metadata (and explicit user overrides) so it fills gaps without
  /// overwriting tags present in the video container. Thumbnail dimensions and MIME type are excluded.
  /// </summary>
  private static readonly HashSet<string> VideoThmFields = new(StringComparer.Ordinal)
  {
    "timestamp", "latitude", "longitude", "altitude",
    "camera_make", "camera_model", "lens_model",
    "aperture", "exposure_time", "iso", "focal_length", "flash_fired",
  };

  private static readonly ExiftoolRow[] VideoThmRows = ExiftoolRows
          .Where(row => VideoThmFields.Contains(row.Field) && row.Category is "exif" or "composite" or "makernotes")
          .Select(row => row with { Category = VideoThmSidecarCategory, Confidence = Math.Min(row.Confidence, 0.75) })
          .ToArray();

  /// <summary>
  /// What an ExifTool listing kept beside a photo (<c>&lt;file&gt;.json</c>, keys as <c>exiftool -json -G -n</c> names them) can
  /// add: it ranks below the photo's own metadata, so it fills only what the photo and the other files lack.
  /// </summary>
  private static readonly ExiftoolRow[] ExiftoolJsonRows =
  {
        new("EXIF:DateTimeOriginal", "timestamp", "exiftool_json", "datetime", 0.6),
        new("EXIF:CreateDate", "timestamp", "exiftool_json", "datetime", 0.55),
        new("XMP:DateCreated", "timestamp", "exiftool_json", "datetime", 0.55),
        new("Composite:GPSLatitude", "latitude", "exiftool_json", "coordinate", 0.6, Pair: "Composite:GPSLongitude"),
        new("Composite:GPSLongitude", "longitude", "exiftool_json", "coordinate", 0.6, Pair: "Composite:GPSLatitude"),
        new("XMP:Title", "title", "exiftool_json", "string", 0.6),
        new("IPTC:ObjectName", "title", "exiftool_json", "string", 0.55),
        new("XMP:Description", "description", "exiftool_json", "string", 0.6),
        new("IPTC:Caption-Abstract", "description", "exiftool_json", "string", 0.55),
        new("XMP:Subject", "keywords", "exiftool_json", "list", 0.6),
        new("IPTC:Keywords", "keywords", "exiftool_json", "list", 0.55),
        new("XMP:Rating", "rating", "exiftool_json", "integer", 0.6),
    };

  private static readonly Dictionary<string, int> ExiftoolJsonRowIndex = IndexRows(ExiftoolJsonRows);
  private static readonly Dictionary<string, int> MediaRowIndex = IndexRows(ExiftoolRows);
  private static readonly Dictionary<string, int> SidecarRowIndex = IndexRows(SidecarRows);
  private static readonly Dictionary<string, int> OsxPhotosXmpSidecarRowIndex = IndexRows(OsxPhotosXmpSidecarRows);
  private static readonly Dictionary<string, int> VideoThmRowIndex = IndexRows(VideoThmRows);

  // Pairs outside the exiftool rows: the ffprobe stream size and the parsers' coordinates.
  private static readonly (string First, string Second)[] ParserPairs =
  {
        ("ffprobe:streams.video.width", "ffprobe:streams.video.height"),
        ("takeout:geoDataExif.latitude", "takeout:geoDataExif.longitude"),
        ("takeout:geoData.latitude", "takeout:geoData.longitude"),
        ("osxphotos:latitude", "osxphotos:longitude"),
        ("apple_plist:latitude", "apple_plist:longitude"),
        ("apple_aae:latitude", "apple_aae:longitude"),
        ("aperture_library:exifLatitude", "aperture_library:exifLongitude"),
        ("aperture_library:masterWidth", "aperture_library:masterHeight"),
    };

  private static readonly Dictionary<string, string> Pairs = ExiftoolRows
          .Where(row => row.Pair is not null)
          .Select(row => KeyValuePair.Create(row.Key, row.Pair!))
          .Concat(ParserPairs.SelectMany(pair => new[] { KeyValuePair.Create(pair.First, pair.Second), KeyValuePair.Create(pair.Second, pair.First) }))
          .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

  /// <summary>Every (field, category, source) that the mapping tables and the parsers can produce.</summary>
  public static IReadOnlyList<CatalogSource> SourceCatalog { get; } = BuildCatalog();

  /// <summary>
  /// The source that completes a width and height or a latitude and longitude pair, so a reader
  /// pairs candidates by source instead of by category; null for any other source.
  /// </summary>
  public static string? PairedSource(string source) => Pairs.TryGetValue(source, out var pair) ? pair : null;

  /// <param name="readPath">
  /// Reads the file's path with the checks of its groups (<see cref="PathTimes.Read"/>), given the
  /// camera and sidecar facts of the evidence; without it the path is read unchecked
  /// (<see cref="PathTimes.Unchecked"/>).
  /// </param>
  public static MappedEvidence Map(MetadataEvidenceDocument document, int evidenceVersion, DiscoveredFileRow file, Func<PathTimeFacts, PathTimeReading>? readPath = null)
  {
    ArgumentNullException.ThrowIfNull(document);
    ArgumentNullException.ThrowIfNull(file);
    var mediaName = Path.GetFileName(file.RelativePath);
    var candidates = new CandidateList(evidenceVersion);
    // Every exiftool reader sees the primary occurrence of each tag; evidence keeps every copy.
    var exiftool = document.MediaOutput(MetadataEvidenceBuilder.ExiftoolTool) is { } exiftoolOutputWithCopies
            ? ExiftoolKeys.Primary(exiftoolOutputWithCopies)
            : (JsonElement?)null;
    var ffprobe = document.MediaOutput(MetadataEvidenceBuilder.FfprobeTool);

    if (exiftool is { ValueKind: JsonValueKind.Object } exiftoolOutput)
    {
      AddExiftoolRows(candidates, exiftoolOutput, ExiftoolRows, MediaRowIndex, string.Empty, mediaName, PrimaryFileRelationship);
      CorrectCountedDates(candidates.Rows);
    }

    if (ffprobe is { } ffprobeOutput)
    {
      var mapped = FfprobeRawMetadataMapper.Map(mediaName, ffprobeOutput);
      candidates.AddRange(string.Empty, mapped.Fields);
      candidates.Normalization.AddRange(mapped.Warnings);
    }

    // When an osxphotos record was read, it is the authority for Apple Photos keywords and timestamps:
    // sibling XMP/ExifTool JSON files from the export mix Apple labels into keywords, and osxphotos-written XMP
    // sidecars (XMPToolkit == "osxphotos") plus sibling ExifTool JSON listings repeat synthetic timestamps.
    // Third-party XMP sidecars (Lightroom, Capture One, etc.) keep their own timestamps.
    var hasOsxPhotosRecord = document.Sidecars.Any(sidecar => sidecar.Type == MetadataSidecarDetector.OsxPhotosSidecarType && sidecar.Status == "read");
    foreach (var sidecar in document.Sidecars)
    {
      var rowsBefore = candidates.Rows.Count;
      var isOsxPhotosXmp = false;
      if (sidecar.Status != "read" || sidecar.Output is not { } output)
      {
        continue;
      }

      switch (sidecar.Type)
      {
        case MetadataSidecarDetector.XmpSidecarType:
          if (output.ValueKind == JsonValueKind.Object)
          {
            var primary = ExiftoolKeys.Primary(output);
            isOsxPhotosXmp = IsOsxPhotosXmpSidecar(primary);
            var rows = !hasOsxPhotosRecord && isOsxPhotosXmp ? OsxPhotosXmpSidecarRows : SidecarRows;
            var rowIndex = !hasOsxPhotosRecord && isOsxPhotosXmp ? OsxPhotosXmpSidecarRowIndex : SidecarRowIndex;
            AddExiftoolRows(candidates, primary, rows, rowIndex, sidecar.Name, sidecar.Name, SidecarRelationship);
          }

          break;
        case MetadataSidecarDetector.VideoThmSidecarType:
          if (output.ValueKind == JsonValueKind.Object)
          {
            AddExiftoolRows(candidates, ExiftoolKeys.Primary(output), VideoThmRows, VideoThmRowIndex, sidecar.Name, sidecar.Name, SidecarRelationship);
          }

          break;
        case MetadataSidecarDetector.ExiftoolJsonSidecarType:
          if (output.ValueKind == JsonValueKind.Object)
          {
            AddExiftoolRows(candidates, ExiftoolKeys.Primary(output), ExiftoolJsonRows, ExiftoolJsonRowIndex, sidecar.Name, sidecar.Name, SidecarRelationship);
          }

          break;
        case MetadataSidecarDetector.OsxPhotosSidecarType:
          var osxphotos = OsxPhotosJson.Parse(sidecar.Name, output);
          candidates.AddRange(sidecar.Name, osxphotos.Fields);
          candidates.Normalization.AddRange(osxphotos.Warnings);
          break;
        case MetadataSidecarDetector.TakeoutJsonSidecarType:
          var takeout = TakeoutJsonParser.Parse(sidecar.Name, output);
          candidates.AddRange(sidecar.Name, takeout.Fields);
          candidates.Normalization.AddRange(takeout.Warnings);
          break;
        case MetadataSidecarDetector.ApplePlistSidecarType or MetadataSidecarDetector.AppleAaeSidecarType:
          candidates.AddRange(sidecar.Name, ApplePlistParser.Map(sidecar.Name, sidecar.Type, ApplePlistParser.FromPayload(output)).Fields);
          break;
      }

      if (hasOsxPhotosRecord && sidecar.Type is MetadataSidecarDetector.XmpSidecarType or MetadataSidecarDetector.ExiftoolJsonSidecarType)
      {
        var suppressTimestamps = sidecar.Type == MetadataSidecarDetector.ExiftoolJsonSidecarType || isOsxPhotosXmp;
        candidates.Rows.RemoveAll(row =>
            row.FieldIndex >= rowsBefore
            && (row.NormalizedName == "keywords" || (suppressTimestamps && row.NormalizedName == "timestamp")));
        for (var index = rowsBefore; index < candidates.Rows.Count; index++)
        {
          candidates.Rows[index] = candidates.Rows[index] with { FieldIndex = index };
        }
      }
    }

    foreach (var catalogue in document.Catalogues)
    {
      if (catalogue.Status != "read" || catalogue.Values is not { } values)
      {
        continue;
      }

      if (string.Equals(catalogue.Kind, "aperture", StringComparison.Ordinal))
      {
        foreach (var candidate in ApertureLibraryReader.Candidates(values))
        {
          candidates.Add(
              catalogue.Name,
              new RawMetadataFieldWrite(
                  candidate.Field,
                  candidate.NormalizedValue,
                  candidate.ValueType,
                  candidate.RawValue,
                  candidate.Source,
                  ApertureLibraryReader.SourceCategory,
                  ApertureLibraryReader.AdapterName,
                  catalogue.Name,
                  null,
                  CatalogueRecordRelationship));
        }
      }
    }

    var sidecarTypes = document.Sidecars.Select(sidecar => sidecar.Type).Distinct(StringComparer.Ordinal).ToArray();
    var facts = new PathTimeFacts(string.Empty, string.Empty, Make(candidates.Rows), CameraQuirks.CameraKey(candidates.Rows), sidecarTypes);
    var pathTime = readPath?.Invoke(facts) ?? PathTimes.Unchecked(file.EvidencePath, facts);
    candidates.AddRange(string.Empty, StartOfRecording(pathTime.Candidates(file.EvidencePath, sidecarTypes), candidates.Rows).Select(field => field with { SourceFile = mediaName }));
    AddFileTime(candidates, file.FileModifiedDate, ModifiedTimeSource, ModifiedTimeConfidence, mediaName);
    AddFileTime(candidates, document.FilesystemCreated, CreatedTimeSource, CreatedTimeConfidence, mediaName);

    var (technicalProfile, profileWarnings) = MapTechnicalProfile(exiftool, ffprobe, file, mediaName);

    var warnings = new List<RawMetadataWarningWrite>();
    warnings.AddRange(document.Notes.Select(note => new RawMetadataWarningWrite(note.Type, note.Severity, note.Message, note.Source, note.Category, note.Adapter, note.File)));
    warnings.AddRange(candidates.Normalization);
    AddToolWarning(warnings, exiftool, $"exiftool reported a warning for '{mediaName}'", "tool", mediaName);
    foreach (var sidecar in document.Sidecars.Where(sidecar => sidecar.Type == MetadataSidecarDetector.XmpSidecarType && sidecar.Status == "read"))
    {
      AddToolWarning(warnings, sidecar.Output is { } output ? ExiftoolKeys.Primary(output) : null, $"exiftool reported a warning for sidecar '{sidecar.Name}'", XmpSidecarCategory, sidecar.Name);
    }

    foreach (var sidecar in document.Sidecars.Where(sidecar => sidecar.Type == MetadataSidecarDetector.VideoThmSidecarType && sidecar.Status == "read"))
    {
      AddToolWarning(warnings, sidecar.Output is { } output ? ExiftoolKeys.Primary(output) : null, $"exiftool reported a warning for sidecar '{sidecar.Name}'", VideoThmSidecarCategory, sidecar.Name);
    }

    warnings.AddRange(profileWarnings);
    foreach (var typeGroup in document.Sidecars.GroupBy(sidecar => sidecar.Type, StringComparer.Ordinal).Where(group => group.Count() > 1))
    {
      warnings.Add(new RawMetadataWarningWrite(
              "conflicting_sidecar_forms",
              "warning",
              $"Multiple {typeGroup.Key} sidecar variants exist for '{mediaName}'; all are kept with distinguishing file names.",
              typeGroup.Key,
              "sidecar",
              SidecarDetector,
              mediaName));
    }

    var sidecarRows = document.Sidecars
            .Select(sidecar => new DetectedSidecarWrite(
                    sidecar.Name,
                    sidecar.Type,
                    SidecarCategory(sidecar.Type),
                    SidecarDetector,
                    $"companion_{sidecar.Form}",
                    sidecar.Status))
            .ToArray();
    return new MappedEvidence(candidates.Rows, warnings, technicalProfile, sidecarRows, pathTime);
  }

  /// <summary>The camera make of the candidates with the highest confidence (the first on a tie); null without one.</summary>
  /// <summary>How long after its GPS fix a phone may save a photo for the save time to count as the shot.</summary>
  private const int SavedAfterFixSeconds = 300;

  private static readonly Regex ExiftoolDateTime = new(@"^(\d{4}):(\d{2}):(\d{2}) (\d{2}):(\d{2}):(\d{2})", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  /// <summary>
  /// Some phones (early Samsung Galaxy S II firmware among them) wrote the time as the C library counts
  /// it: the year from 1900 and the month from 0. Their GPS date reads <c>0111:06:13</c> for 13 July
  /// 2011, and their camera dates hold the same UTC day and time with the year fixed but the month one
  /// early. Their camera dates are also the time of the last GPS fix rather than of the shot; the time
  /// the phone saved the file (IFD0 modify date, local time, right month) is the shot, seconds later.
  /// When the GPS date has such a year, it is read again as UTC, and each camera date of the file that
  /// equals it, day and time, becomes the save time when that is the same moment in a whole-hour zone,
  /// and the corrected UTC time otherwise.
  /// </summary>
  private static void CorrectCountedDates(List<RawMetadataFieldRow> rows)
  {
    var gps = rows.FindIndex(row => row.Source == "Composite:GPSDateTime");
    if (gps < 0 || ExiftoolDateTime.Match(rows[gps].RawValue.Trim()) is not { Success: true } match)
    {
      return;
    }

    int Part(int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
    var (year, month, day) = (Part(1), Part(2), Part(3));
    if (year is < 70 or >= 1900 || month > 11 || day is < 1 or > 31)
    {
      return;
    }

    DateTime utc;
    try
    {
      utc = new DateTime(year + 1900, month + 1, day, Part(4), Part(5), Part(6), DateTimeKind.Utc);
    }
    catch (ArgumentOutOfRangeException)
    {
      return;
    }

    var corrected = utc.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);
    var shot = corrected;
    if (rows.Find(row => row.Source == "IFD0:ModifyDate") is { NormalizedValue: { } saved }
        && DateTime.TryParseExact(saved, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var savedAt))
    {
      var apart = (savedAt - utc.ToUniversalTime()).TotalSeconds;
      var zone = Math.Round(apart / 3600);
      if (Math.Abs(zone) <= 14 && apart - (zone * 3600) is >= 0 and <= SavedAfterFixSeconds)
      {
        shot = saved;
      }
    }

    var cameraWrote = string.Create(CultureInfo.InvariantCulture, $"{year + 1900:0000}:{month:00}:{day:00} {match.Groups[4].Value}:{match.Groups[5].Value}:{match.Groups[6].Value}");
    rows[gps] = rows[gps] with { NormalizedValue = corrected };
    for (var i = 0; i < rows.Count; i++)
    {
      if (rows[i].NormalizedName == "timestamp" && i != gps && rows[i].RawValue.Trim().StartsWith(cameraWrote, StringComparison.Ordinal))
      {
        rows[i] = rows[i] with { NormalizedValue = shot };
      }
    }
  }

  private static string? Make(IEnumerable<RawMetadataFieldRow> candidates)
  {
    RawMetadataFieldRow? make = null;
    foreach (var candidate in candidates)
    {
      if (candidate.NormalizedName == "camera_make" && !string.IsNullOrWhiteSpace(candidate.NormalizedValue)
          && (make is null || candidate.ConfidenceHint > make.ConfidenceHint))
      {
        make = candidate;
      }
    }

    return make?.NormalizedValue;
  }

  /// <summary>
  /// A recording named at its end starts its duration earlier: with a known duration the name
  /// gives the start; without one it is only a bound (the recording was made on or before it).
  /// </summary>
  private static IEnumerable<RawMetadataFieldWrite> StartOfRecording(IEnumerable<RawMetadataFieldWrite> fields, IReadOnlyList<RawMetadataFieldRow> mapped)
  {
    foreach (var field in fields)
    {
      if (field.NormalizedName != "timestamp"
          || field.Source != "filename:screen_recording_end"
          || !DateTime.TryParseExact(field.NormalizedValue, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
      {
        yield return field;
        continue;
      }

      var duration = mapped
          .Where(candidate => candidate.NormalizedName == "duration")
          .Select(candidate => double.TryParse(candidate.NormalizedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds > 0 ? seconds : (double?)null)
          .FirstOrDefault(seconds => seconds is not null);
      yield return duration is { } seconds
          ? field with { NormalizedValue = end.AddSeconds(-Math.Round(seconds)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) }
          : FilenameDateParser.Bound(end, false, NameDatePrecision.Datetime, field.RawValue, field.Source, field.SourceCategory, field.ExtractedByAdapter, field.SourceFile);
    }
  }

  private static void AddExiftoolRows(
          CandidateList candidates,
          JsonElement output,
          ExiftoolRow[] rows,
          Dictionary<string, int> rowIndex,
          string addressFile,
          string sourceFile,
          string relationship)
  {
    // One pass over the output finds every mapped key; the first occurrence of a key counts.
    var found = new JsonElement?[rows.Length];
    foreach (var property in output.EnumerateObject())
    {
      if (rowIndex.TryGetValue(property.Name, out var index) && found[index] is null)
      {
        found[index] = property.Value;
      }
    }

    if (rowIndex.TryGetValue($"{SubIfdGroup}:{ImageWidthTag}", out var subIfdWidth))
    {
      // The SubIFD size rows stand for the largest SubIFD image, and only the main image is a candidate.
      var main = TiffMainImage(output);
      var subIfd = main is { Group: not Ifd0Group } image ? image : (TiffImage?)null;
      found[subIfdWidth] = subIfd?.Width;
      found[rowIndex[$"{SubIfdGroup}:{ImageHeightTag}"]] = subIfd?.Height;
      if (subIfd is not null)
      {
        found[rowIndex[$"{Ifd0Group}:{ImageWidthTag}"]] = null;
        found[rowIndex[$"{Ifd0Group}:{ImageHeightTag}"]] = null;
      }
    }

    for (var index = 0; index < rows.Length; index++)
    {
      if (found[index] is not { } value)
      {
        continue;
      }

      var row = rows[index];
      if (value.ValueKind == JsonValueKind.Array)
      {
        foreach (var item in value.EnumerateArray())
        {
          AddExiftoolValue(candidates, row, item, addressFile, sourceFile, relationship);
        }
      }
      else
      {
        AddExiftoolValue(candidates, row, value, addressFile, sourceFile, relationship);
      }
    }
  }

  private static void AddExiftoolValue(
          CandidateList candidates,
          ExiftoolRow row,
          JsonElement value,
          string addressFile,
          string sourceFile,
          string relationship)
  {
    var rawValue = value.ValueKind switch
    {
      JsonValueKind.String => value.GetString(),
      JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
      _ => null,
    };
    if (string.IsNullOrWhiteSpace(rawValue))
    {
      return;
    }

    var source = row.SourceOverride ?? row.Key;
    var (normalizedValue, warningType) = MetadataValueNormalization.Normalize(row.ValueType, value, rawValue);
    if (warningType is not null)
    {
      candidates.Normalization.Add(new RawMetadataWarningWrite(
              warningType,
              "warning",
              $"Value '{rawValue}' from {source} could not be normalized as {row.ValueType}.",
              source,
              row.Category,
              ExiftoolAdapter,
              sourceFile));
    }

    candidates.Add(addressFile, new RawMetadataFieldWrite(
            row.Field,
            normalizedValue,
            MetadataValueNormalization.ReportedValueType(row.ValueType),
            rawValue,
            source,
            row.Category,
            ExiftoolAdapter,
            sourceFile,
            warningType is null ? row.Confidence : 0.0,
            relationship));
  }

  /// <summary>True when an XMP sidecar declares <c>osxphotos</c> as its <c>XMP-x:XMPToolkit</c>.</summary>
  private static bool IsOsxPhotosXmpSidecar(JsonElement output)
  {
    if (output.ValueKind != JsonValueKind.Object
        || !output.TryGetProperty("XMP-x:XMPToolkit", out var toolkit)
        || toolkit.ValueKind != JsonValueKind.String
        || toolkit.GetString() is not { } raw)
    {
      return false;
    }

    var trimmed = raw.Trim();
    return trimmed.Equals(OsxPhotosJson.SourceCategory, StringComparison.OrdinalIgnoreCase)
        || trimmed.StartsWith($"{OsxPhotosJson.SourceCategory} ", StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>
  /// The main image of a TIFF-based file: the largest image, by pixel count, of IFD0 and the SubIFD
  /// groups (<c>SubIFD</c>, <c>SubIFD1</c>, <c>SubIFD2</c>...), each read from its own width and
  /// height. IFD0 wins a tie. Many RAW files keep a small preview in IFD0 and the full image in a
  /// SubIFD; plain TIFF files keep the full image in IFD0. Null when no group has a positive size.
  /// </summary>
  public static TiffImage? TiffMainImage(JsonElement output)
  {
    if (output.ValueKind != JsonValueKind.Object)
    {
      return null;
    }

    // Groups in output order, each with the first width and height it reports.
    List<(string Group, JsonElement? Width, JsonElement? Height)>? groups = null;
    foreach (var property in output.EnumerateObject())
    {
      var separator = property.Name.IndexOf(':', StringComparison.Ordinal);
      if (separator <= 0 || !IsTiffImageGroup(property.Name.AsSpan(0, separator)))
      {
        continue;
      }

      var tag = property.Name.AsSpan(separator + 1);
      var isWidth = tag.SequenceEqual(ImageWidthTag);
      if (!isWidth && !tag.SequenceEqual(ImageHeightTag))
      {
        continue;
      }

      groups ??= new List<(string, JsonElement?, JsonElement?)>();
      var group = property.Name[..separator];
      var at = groups.FindIndex(entry => entry.Group == group);
      if (at < 0)
      {
        groups.Add((group, null, null));
        at = groups.Count - 1;
      }

      var entry = groups[at];
      groups[at] = isWidth ? entry with { Width = entry.Width ?? property.Value } : entry with { Height = entry.Height ?? property.Value };
    }

    TiffImage? main = null;
    foreach (var (group, width, height) in groups ?? Enumerable.Empty<(string, JsonElement?, JsonElement?)>())
    {
      if (width is { } widthValue && height is { } heightValue
              && TryPositive(widthValue, out var pixelWidth) && TryPositive(heightValue, out var pixelHeight))
      {
        var image = new TiffImage(group, widthValue, heightValue, pixelWidth, pixelHeight);
        if (main is null || image.Pixels > main.Value.Pixels || (group == Ifd0Group && image.Pixels == main.Value.Pixels))
        {
          main = image;
        }
      }
    }

    return main;
  }

  private static bool IsTiffImageGroup(ReadOnlySpan<char> group)
  {
    if (group.SequenceEqual(Ifd0Group))
    {
      return true;
    }

    if (!group.StartsWith(SubIfdGroup, StringComparison.Ordinal))
    {
      return false;
    }

    foreach (var character in group[SubIfdGroup.Length..])
    {
      if (!char.IsAsciiDigit(character))
      {
        return false;
      }
    }

    return true;
  }

  private static bool TryPositive(JsonElement value, out int number)
  {
    number = 0;
    var parsed = value.ValueKind switch
    {
      JsonValueKind.Number => value.TryGetInt32(out number),
      JsonValueKind.String => int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out number),
      _ => false,
    };
    return parsed && number > 0;
  }

  /// <summary>A file time as a UTC capture-date candidate; created times before 1980 are platform placeholders.</summary>
  private static void AddFileTime(CandidateList candidates, string? rawValue, string source, double confidence, string mediaName)
  {
    if (string.IsNullOrWhiteSpace(rawValue)
            || !DateTimeOffset.TryParse(rawValue, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            || (source == CreatedTimeSource && parsed.UtcDateTime.Year < 1980))
    {
      return;
    }

    candidates.Add(string.Empty, new RawMetadataFieldWrite(
            "timestamp",
            parsed.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            "datetime",
            rawValue,
            source,
            FilesystemCategory,
            FilesystemAdapter,
            mediaName,
            confidence,
            PrimaryFileRelationship));
  }

  private static void AddToolWarning(List<RawMetadataWarningWrite> warnings, JsonElement? output, string prefix, string category, string sourceFile)
  {
    if (output is { ValueKind: JsonValueKind.Object } value
            && value.TryGetProperty("ExifTool:Warning", out var warning)
            && warning.ValueKind == JsonValueKind.String
            && warning.GetString() is { Length: > 0 } text)
    {
      warnings.Add(new RawMetadataWarningWrite(
              "tool_reported_warning",
              "warning",
              $"{prefix}: {text}",
              "ExifTool:Warning",
              category,
              ExiftoolAdapter,
              sourceFile));
    }
  }

  private static string SidecarCategory(string sidecarType) => sidecarType switch
  {
    MetadataSidecarDetector.XmpSidecarType => XmpSidecarCategory,
    MetadataSidecarDetector.VideoThmSidecarType => VideoThmSidecarCategory,
    MetadataSidecarDetector.TakeoutJsonSidecarType => TakeoutJsonParser.SourceCategory,
    MetadataSidecarDetector.LifelogMetaSidecarType => "lifelog",
    MetadataSidecarDetector.OsxPhotosSidecarType => OsxPhotosJson.SourceCategory,
    MetadataSidecarDetector.ExiftoolJsonSidecarType => "exiftool_json",
    _ => ApplePlistParser.SourceCategory(sidecarType),
  };

  private static Dictionary<string, int> IndexRows(ExiftoolRow[] rows) =>
          rows.Select((row, index) => (row.Key, index)).ToDictionary(entry => entry.Key, entry => entry.index, StringComparer.Ordinal);

  private static IReadOnlyList<CatalogSource> BuildCatalog()
  {
    var catalog = new List<CatalogSource>();
    catalog.AddRange(ExiftoolRows.Select(row => new CatalogSource(row.Field, row.Category, row.Key)));
    catalog.AddRange(SidecarRows.Select(row => new CatalogSource(row.Field, row.Category, row.Key)));
    catalog.AddRange(OsxPhotosXmpSidecarRows.Where(row => row.SourceOverride is not null).Select(row => new CatalogSource(row.Field, row.Category, row.SourceOverride!)));
    catalog.AddRange(VideoThmRows.Select(row => new CatalogSource(row.Field, row.Category, row.Key)));
    catalog.AddRange(FfprobeRawMetadataMapper.Sources.Select(entry => new CatalogSource(entry.Field, FfprobeRawMetadataMapper.SourceCategory, entry.Source)));
    catalog.AddRange(TakeoutJsonParser.Sources.Select(entry => new CatalogSource(entry.Field, TakeoutJsonParser.SourceCategory, entry.Source)));
    catalog.AddRange(OsxPhotosJson.Sources.Select(entry => new CatalogSource(entry.Field, OsxPhotosJson.SourceCategory, entry.Source)));
    catalog.AddRange(ExiftoolJsonRows.Select(row => new CatalogSource(row.Field, row.Category, row.Key)));
    foreach (var appleType in new[] { MetadataSidecarDetector.ApplePlistSidecarType, MetadataSidecarDetector.AppleAaeSidecarType })
    {
      catalog.AddRange(ApplePlistParser.Sources(appleType).Select(entry => new CatalogSource(entry.Field, ApplePlistParser.SourceCategory(appleType), entry.Source)));
    }

    catalog.AddRange(ApertureLibraryReader.Sources.Select(entry => new CatalogSource(entry.Field, ApertureLibraryReader.SourceCategory, entry.Source)));

    foreach (var (category, sources) in new[] { ("filename", FilenameDateParser.Sources), ("folder", FolderDateParser.Sources) })
    {
      foreach (var (source, _) in sources)
      {
        catalog.Add(new CatalogSource("timestamp", category, source));
        catalog.Add(new CatalogSource(FilenameDateParser.CaptureBoundName, category, source));
        var qualifiers = category == "folder"
            ? new[] { NameDatePrecision.AlbumQualifier, NameDatePrecision.MixedQualifier }
            : new[] { NameDatePrecision.RefutedQualifier };
        catalog.AddRange(qualifiers.Select(qualifier => new CatalogSource("timestamp", category, source + qualifier)));
      }
    }
    catalog.Add(new CatalogSource("timestamp", FilesystemCategory, ModifiedTimeSource));
    catalog.Add(new CatalogSource("timestamp", FilesystemCategory, CreatedTimeSource));
    return catalog;
  }

  /// <summary>Maps only the technical media profile rows of an evidence document.</summary>
  public static IReadOnlyList<TechnicalMediaProfileEvidenceWrite> TechnicalProfile(
      MetadataEvidenceDocument document,
      string relativePath,
      string fileFormat,
      long fileSize)
  {
    ArgumentNullException.ThrowIfNull(document);
    var exiftool = document.MediaOutput(MetadataEvidenceBuilder.ExiftoolTool) is { } exiftoolOutputWithCopies
        ? ExiftoolKeys.Primary(exiftoolOutputWithCopies)
        : (JsonElement?)null;
    var ffprobe = document.MediaOutput(MetadataEvidenceBuilder.FfprobeTool);
    var mediaName = PathKeys.Split(relativePath ?? string.Empty).Name;
    var file = new DiscoveredFileRow(
        string.Empty,
        string.Empty,
        null,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        mediaName,
        relativePath ?? string.Empty,
        string.Empty,
        fileSize,
        string.Empty,
        fileFormat ?? string.Empty,
        string.Empty,
        string.Empty,
        null,
        null);
    return MapTechnicalProfile(exiftool, ffprobe, file, mediaName).Evidence;
  }

  private static (List<TechnicalMediaProfileEvidenceWrite> Evidence, List<RawMetadataWarningWrite> Warnings) MapTechnicalProfile(
      JsonElement? exiftool,
      JsonElement? ffprobe,
      DiscoveredFileRow file,
      string mediaName)
  {
    var technicalProfile = new List<TechnicalMediaProfileEvidenceWrite>();
    var profileWarnings = new List<RawMetadataWarningWrite>();
    if (exiftool is { } exiftoolForProfile)
    {
      var profile = MetadataTechnicalProfileMapper.MapExiftool(file, exiftoolForProfile, mediaName, includeCorrectedDimensions: ffprobe is null);
      technicalProfile.AddRange(profile.Evidence);
      profileWarnings.AddRange(profile.Warnings);
    }

    if (ffprobe is { } ffprobeForProfile)
    {
      var profile = MetadataTechnicalProfileMapper.MapFfprobe(file, ffprobeForProfile, mediaName);
      technicalProfile.AddRange(profile.Evidence);
      profileWarnings.AddRange(profile.Warnings);
    }

    return (technicalProfile, profileWarnings);
  }

  /// <summary>Numbers candidates in order and gives each its address.</summary>
  private sealed class CandidateList
  {
    private readonly int evidenceVersion;
    private readonly Dictionary<(string File, string Source), int> positions = new();

    public CandidateList(int evidenceVersion) => this.evidenceVersion = evidenceVersion;

    public List<RawMetadataFieldRow> Rows { get; } = new();

    public List<RawMetadataWarningWrite> Normalization { get; } = new();

    public void AddRange(string addressFile, IEnumerable<RawMetadataFieldWrite> fields)
    {
      foreach (var field in fields)
      {
        Add(addressFile, field);
      }
    }

    public void Add(string addressFile, RawMetadataFieldWrite field)
    {
      var key = (addressFile, field.Source);
      var position = positions.TryGetValue(key, out var used) ? used : 0;
      positions[key] = position + 1;
      var address = new EvidenceAddress(evidenceVersion, addressFile, field.Source, position);
      Rows.Add(new RawMetadataFieldRow(
              address.Format(),
              field.NormalizedName,
              field.NormalizedValue,
              field.ValueType,
              field.RawValue,
              field.Source,
              field.SourceCategory,
              field.ExtractedByAdapter,
              field.SourceFile,
              field.ConfidenceHint,
              field.RecordRelationship,
              Rows.Count,
              address));
    }
  }
}
