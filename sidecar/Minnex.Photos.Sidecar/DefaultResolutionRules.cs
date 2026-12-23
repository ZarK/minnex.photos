namespace Minnex.Photos.Sidecar;

/// <summary>
/// The default resolution rules: for each library field, the sources to prefer, first to last. Each
/// rule names a category and an exact source, or <c>*</c> for any source of that category. Rule ids
/// are <c>{field}_{priority}</c>, and priority 0 is tried first. The database migration replaces the
/// stored default rules with this table on every start; user rules are never touched.
/// </summary>
public static class DefaultResolutionRules
{
  public static IReadOnlyList<ResolutionRule> All { get; } = Build(
          // The file's own capture dates, the most precise form first; then sidecar capture dates;
          // then a capture day without a time; then creation dates; then names and paths; then the
          // GPS time; then modify dates; then the file times.
          ("captured_at", new[]
          {
            // An explicit date edit in Apple Photos beats what the file says; an unchanged Apple Photos date can be an import timestamp and ranks below embedded creation tags and file names.
            ("osxphotos", "osxphotos:date_changed"),
            ("composite", "Composite:SubSecDateTimeOriginal"),
            ("exif", "ExifIFD:DateTimeOriginal"),
            ("exif", "IFD0:DateTimeOriginal"),
            ("makernotes", "CanonRaw:DateTimeOriginal"),
            ("exif", "ExifIFD:CreateDate"),
            ("xmp", "XMP-photoshop:DateCreated"),
            ("xmp", "XMP-exif:DateTimeOriginal"),
            ("composite", "Composite:DateTimeCreated"),
            ("composite", "Composite:DateTimeOriginal"),
            ("xmp", "XMP-exif:DateTimeDigitized"),
            ("quicktime", "Keys:CreationDate"),
            ("quicktime", "H264:DateTimeOriginal"),
            ("quicktime", "QuickTime:CreateDate"),
            ("riff", "RIFF:DateTimeOriginal"),
            ("matroska", "Matroska:DateTimeOriginal"),
            ("asf", "ASF:CreationDate"),
            ("flashpix", "FlashPix:CreateDate"),
            ("xmp_sidecar", "XMP-exif:DateTimeOriginal"),
            ("xmp_sidecar", "XMP-photoshop:DateCreated"),
            ("xmp_sidecar", "XMP-exif:DateTimeDigitized"),
            ("video_thm_sidecar", "*"),
            ("takeout", "*"),
            ("apple_plist", "*"),
            ("apple_aae", "*"),
            ("iptc", "IPTC:DateCreated"),
            ("xmp", "XMP-xmp:CreateDate"),
            ("xmp_sidecar", "XMP-xmp:CreateDate"),
            ("exiftool_json", "*"),
            ("filename", "*"),
            // Unchanged Apple Photos dates (and standalone osxphotos XMP sidecars) often fall back to import time
            // when embedded EXIF is missing, so embedded creation dates and filename dates outrank them.
            ("osxphotos", "osxphotos:date"),
            ("osxphotos", "*"),
            ("folder", "*"),
            ("composite", "Composite:GPSDateTime"),
            ("exif", "IFD0:ModifyDate"),
            ("xmp", "XMP-xmp:ModifyDate"),
            ("xmp_sidecar", "XMP-xmp:ModifyDate"),
            ("aperture_library", "*"),
            ("filesystem", "filesystem:modified"),
            ("filesystem", "filesystem:created"),
          }),
          ("latitude", Coordinate("Latitude", "latitude")),
          ("longitude", Coordinate("Longitude", "longitude")),
          ("altitude", new[]
          {
            ("composite", "Composite:GPSAltitude"),
            ("xmp_sidecar", "Composite:GPSAltitude"),
            ("video_thm_sidecar", "Composite:GPSAltitude"),
          }),
          ("camera_make", Camera("Make")),
          ("camera_model", Camera("Model")),
          ("lens_model", new[]
          {
            ("exif", "ExifIFD:LensModel"),
            ("xmp", "XMP-exifEX:LensModel"),
            ("xmp", "XMP-aux:Lens"),
            ("makernotes", "Canon:LensModel"),
            ("xmp_sidecar", "XMP-exifEX:LensModel"),
            ("xmp_sidecar", "XMP-aux:Lens"),
            ("video_thm_sidecar", "*"),
          }),
          ("aperture", new[]
          {
            ("exif", "ExifIFD:FNumber"),
            ("exif", "IFD0:FNumber"),
            ("composite", "Composite:Aperture"),
            ("xmp", "XMP-exif:FNumber"),
            ("xmp_sidecar", "XMP-exif:FNumber"),
            ("video_thm_sidecar", "*"),
          }),
          ("exposure_time", new[]
          {
            ("exif", "ExifIFD:ExposureTime"),
            ("exif", "IFD0:ExposureTime"),
            ("composite", "Composite:ShutterSpeed"),
            ("xmp", "XMP-exif:ExposureTime"),
            ("xmp_sidecar", "XMP-exif:ExposureTime"),
            ("video_thm_sidecar", "*"),
          }),
          // exiftool computes Composite:ISO, often from maker notes and often not a whole number: last.
          ("iso", new[]
          {
            ("exif", "ExifIFD:ISO"),
            ("exif", "IFD0:ISO"),
            ("xmp", "XMP-exif:ISO"),
            ("xmp_sidecar", "XMP-exif:ISO"),
            ("video_thm_sidecar", "*"),
            ("composite", "Composite:ISO"),
          }),
          ("focal_length", new[]
          {
            ("exif", "ExifIFD:FocalLength"),
            ("exif", "IFD0:FocalLength"),
            ("xmp", "XMP-exif:FocalLength"),
            ("xmp_sidecar", "XMP-exif:FocalLength"),
            ("video_thm_sidecar", "*"),
          }),
          ("flash_fired", new[]
          {
            ("exif", "ExifIFD:Flash"),
            ("exif", "IFD0:Flash"),
            ("xmp", "XMP-exif:FlashFired"),
            ("xmp_sidecar", "XMP-exif:FlashFired"),
            ("video_thm_sidecar", "*"),
          }),
          ("orientation", new[]
          {
            ("exif", "IFD0:Orientation"),
            ("apple_aae", "*"),
            ("apple_plist", "*"),
          }),
          ("width", Dimension("Width", "width")),
          ("height", Dimension("Height", "height")),
          ("mime_type", new[] { ("file", "File:MIMEType") }),
          ("media_type", new[] { ("file", "File:FileType") }),
          // ffprobe decodes the video; exiftool's QuickTime duration can differ by a fraction of a second.
          ("duration_seconds", new[]
          {
            ("container", "ffprobe:format.duration"),
            ("quicktime", "QuickTime:Duration"),
          }),
          // Users edit sidecar files, so their title, description and keywords come first.
          ("title", new[]
          {
            ("xmp_sidecar", "XMP-dc:Title"),
            ("osxphotos", "osxphotos:title"),
            ("xmp", "XMP-dc:Title"),
            ("iptc", "IPTC:ObjectName"),
            ("takeout", "takeout:title"),
            ("exiftool_json", "*"),
            ("aperture_library", "*"),
          }),
          ("description", new[]
          {
            ("xmp_sidecar", "XMP-dc:Description"),
            ("osxphotos", "osxphotos:description"),
            ("xmp", "XMP-dc:Description"),
            ("iptc", "IPTC:Caption-Abstract"),
            ("takeout", "takeout:description"),
            ("exiftool_json", "*"),
            ("aperture_library", "*"),
          }),
          ("keywords", new[]
          {
            // The keywords the person set in Apple Photos come before an XMP file beside the photo: an exporter's XMP file mixes
            // Apple's own labels into its keywords.
            ("osxphotos", "osxphotos:keywords"),
            ("xmp_sidecar", "XMP-dc:Subject"),
            ("xmp", "XMP-dc:Subject"),
            ("iptc", "IPTC:Keywords"),
            ("exiftool_json", "*"),
            ("aperture_library", "*"),
          }));

  /// <summary>Embedded composite, embedded XMP, sidecar XMP, video THM sidecar, the Takeout EXIF copy, Takeout, Apple.</summary>
  private static (string Category, string Pattern)[] Coordinate(string exiftoolName, string takeoutName) => new[]
  {
    ("composite", $"Composite:GPS{exiftoolName}"),
    ("xmp", $"XMP-exif:GPS{exiftoolName}"),
    ("xmp_sidecar", $"XMP-exif:GPS{exiftoolName}"),
    ("video_thm_sidecar", $"Composite:GPS{exiftoolName}"),
    ("takeout", $"takeout:geoDataExif.{takeoutName}"),
    ("takeout", $"takeout:geoData.{takeoutName}"),
    ("osxphotos", $"osxphotos:{takeoutName}"),
    ("exiftool_json", $"Composite:GPS{exiftoolName}"),
    ("apple_plist", "*"),
    ("apple_aae", "*"),
    ("aperture_library", "*"),
  };

  /// <summary>The main image IFD first, then other embedded groups, then video keys, then sidecar XMP and video THM sidecar.</summary>
  private static (string Category, string Pattern)[] Camera(string tag) => new[]
  {
    ("exif", $"IFD0:{tag}"),
    ("exif", $"ExifIFD:{tag}"),
    ("makernotes", $"CanonRaw:{tag}"),
    ("xmp", $"XMP-tiff:{tag}"),
    ("quicktime", $"Keys:{tag}"),
    ("quicktime", $"UserData:{tag}"),
    ("quicktime", $"H264:{tag}"),
    ("xmp_sidecar", $"XMP-tiff:{tag}"),
    ("video_thm_sidecar", "*"),
  };

  /// <summary>
  /// The decoded video stream first, then the image sizes; the TIFF main image comes last, the
  /// largest SubIFD image before IFD0, because in RAW files IFD0 is often the preview. The mapping
  /// gives only the larger of the two as a candidate.
  /// </summary>
  private static (string Category, string Pattern)[] Dimension(string tag, string streamName) => new[]
  {
    ("container", $"ffprobe:streams.video.{streamName}"),
    ("file", $"File:Image{tag}"),
    ("exif", $"ExifIFD:ExifImage{tag}"),
    ("png", $"PNG:Image{tag}"),
    ("gif", $"GIF:Image{tag}"),
    ("riff", $"RIFF:Image{tag}"),
    ("exif", $"SubIFD:Image{tag}"),
    ("exif", $"IFD0:Image{tag}"),
    ("aperture_library", "*"),
  };

  private static IReadOnlyList<ResolutionRule> Build(params (string Field, (string Category, string Pattern)[] Sources)[] fields) =>
          fields
                  .SelectMany(field => field.Sources.Select((source, priority) =>
                          new ResolutionRule($"{field.Field}_{priority}", field.Field, priority, source.Category, source.Pattern)))
                  .ToArray();
}
