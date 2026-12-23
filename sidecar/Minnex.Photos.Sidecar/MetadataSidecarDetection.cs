using System.Text.Json;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

public enum SidecarForm
{
  SameStem,
  FullFilename,
  Supplemental,

  /// <summary>A file of the same stem in a <c>meta</c> folder beside the media file.</summary>
  MetaFolder,
}

public sealed record DetectedSidecarCandidate(
        string SidecarPath,
        string SidecarType,
        SidecarForm Form)
{
  public string Relationship => Form switch
  {
    SidecarForm.SameStem => "companion_same_stem",
    SidecarForm.FullFilename => "companion_full_filename",
    SidecarForm.MetaFolder => "companion_meta_folder",
    _ => "companion_supplemental",
  };
}

/// <summary>
/// One name of a file beside a media file that the metadata reader takes values from. <see cref="NameOf"/> gives the
/// file name from the media file's stem and full name, or null when the row does not apply to that media file;
/// <see cref="InMetaFolder"/> puts it in the <c>meta</c> folder beside the media file. <see cref="Tag"/> names the file
/// in the scan's stamp.
/// </summary>
public sealed record CompanionFileName(string Tag, string SidecarType, SidecarForm Form, bool InMetaFolder, Func<string, string, string?> NameOf);

/// <summary>
/// Detects companion sidecar files adjacent to a media file. Association is
/// same-directory: XMP by stem and full-filename forms, Google Takeout JSON by
/// adjacent name plus schema signature, and Apple plist/AAE by stem; the one
/// exception is a lifelogging uploader's <c>meta/&lt;stem&gt;.json</c>, detected
/// in the <c>meta</c> folder beside the media file. Sidecars elsewhere on disk
/// stay orphaned and contribute nothing.
/// </summary>
public sealed class MetadataSidecarDetector
{
  public const string XmpSidecarType = "xmp";
  public const string TakeoutJsonSidecarType = "takeout_json";
  public const string TakeoutOriginalJsonSidecarType = "takeout_original_json";
  public const string ApplePlistSidecarType = "apple_plist";
  public const string AppleAaeSidecarType = "apple_aae";

  /// <summary>A camera-written JPEG thumbnail sidecar (<c>&lt;stem&gt;.thm</c> / <c>.THM</c>) beside a video, carrying EXIF camera/date/exposure tags.</summary>
  public const string VideoThmSidecarType = "video_thm";

  private static readonly MediaFormatCatalog FormatCatalog = MediaFormatCatalog.CreateDefault();

  /// <summary>The <c>&lt;file&gt;.osxphotos.json</c> that an export of Apple Photos with osxphotos writes (<see cref="OsxPhotosJson"/>).</summary>
  public const string OsxPhotosSidecarType = OsxPhotosJson.SidecarType;

  /// <summary>
  /// A <c>&lt;file&gt;.json</c> that holds an ExifTool listing (a list of one object with <c>SourceFile</c>) instead of a Google
  /// Takeout file. It is found by reading the file, so it is only ever the type of a captured sidecar, never of a detected one.
  /// </summary>
  public const string ExiftoolJsonSidecarType = "exiftool_json";

  /// <summary>
  /// The per-photo metadata file a lifelogging camera's uploader keeps in a <c>meta</c> folder beside
  /// the photos (<c>meta/&lt;name&gt;.json</c>): it marks the uploader's layout, whose names are UTC.
  /// It is detected, not read.
  /// </summary>
  public const string LifelogMetaSidecarType = "lifelog_meta";

  /// <summary>The folder beside a media file that holds a lifelogging uploader's <c>meta/&lt;stem&gt;.json</c>.</summary>
  public const string MetaFolderName = "meta";

  private readonly Func<string, bool> fileExists;

  public MetadataSidecarDetector(Func<string, bool>? fileExists = null)
  {
    this.fileExists = fileExists ?? File.Exists;
  }

  /// <summary>
  /// The files beside a media file that the metadata reader takes values from, in the order they are detected. The
  /// detector and the scan's stamp of those files (<see cref="CompanionStamps"/>) both read this table.
  /// </summary>
  public static IReadOnlyList<CompanionFileName> CompanionFileNames { get; } = new CompanionFileName[]
  {
    new("xmp_stem", XmpSidecarType, SidecarForm.SameStem, false, (stem, _) => $"{stem}.xmp"),
    new("xmp_name", XmpSidecarType, SidecarForm.FullFilename, false, (_, fullName) => $"{fullName}.xmp"),
    new("json_stem", TakeoutJsonSidecarType, SidecarForm.SameStem, false, (stem, _) => $"{stem}.json"),
    new("json_name", TakeoutJsonSidecarType, SidecarForm.FullFilename, false, (_, fullName) => $"{fullName}.json"),
    new("supplemental_stem", TakeoutJsonSidecarType, SidecarForm.Supplemental, false, (stem, _) => $"{stem}.supplemental-metadata.json"),
    new("supplemental_name", TakeoutJsonSidecarType, SidecarForm.Supplemental, false, (_, fullName) => $"{fullName}.supplemental-metadata.json"),
    new("edited_json_stem", TakeoutOriginalJsonSidecarType, SidecarForm.SameStem, false, (stem, fullName) => TakeoutOriginalParts(stem, fullName) is { } parts ? $"{parts.OriginalStem}.json" : null),
    new("edited_json_name", TakeoutOriginalJsonSidecarType, SidecarForm.FullFilename, false, (stem, fullName) => TakeoutOriginalParts(stem, fullName) is { } parts ? $"{parts.OriginalName}.json" : null),
    new("edited_supplemental_stem", TakeoutOriginalJsonSidecarType, SidecarForm.Supplemental, false, (stem, fullName) => TakeoutOriginalParts(stem, fullName) is { } parts ? $"{parts.OriginalStem}.supplemental-metadata.json" : null),
    new("edited_supplemental_name", TakeoutOriginalJsonSidecarType, SidecarForm.Supplemental, false, (stem, fullName) => TakeoutOriginalParts(stem, fullName) is { } parts ? $"{parts.OriginalName}.supplemental-metadata.json" : null),
    new("osxphotos", OsxPhotosSidecarType, SidecarForm.FullFilename, false, (_, fullName) => $"{fullName}.osxphotos.json"),
    new("plist", ApplePlistSidecarType, SidecarForm.SameStem, false, (stem, _) => $"{stem}.plist"),
    new("aae", AppleAaeSidecarType, SidecarForm.SameStem, false, (stem, _) => $"{stem}.aae"),
    new("edited_aae", AppleAaeSidecarType, SidecarForm.SameStem, false, (stem, _) => AppleOriginalStem(stem) is { } orig ? $"{orig}.aae" : null),
    new("edited_aae_o", AppleAaeSidecarType, SidecarForm.SameStem, false, (stem, _) => AppleOriginalOStem(stem) is { } origO ? $"{origO}.aae" : null),
    new("thm_stem", VideoThmSidecarType, SidecarForm.SameStem, false, (stem, _) => $"{stem}.thm"),
    new("meta", LifelogMetaSidecarType, SidecarForm.MetaFolder, true, (stem, _) => $"{stem}.json"),
  };

  public IReadOnlyList<DetectedSidecarCandidate> Detect(string mediaFilePath)
  {
    if (string.IsNullOrWhiteSpace(mediaFilePath))
    {
      throw new ArgumentException("Media file path must be non-empty.", nameof(mediaFilePath));
    }

    var directory = Path.GetDirectoryName(mediaFilePath) ?? string.Empty;
    var stem = Path.GetFileNameWithoutExtension(mediaFilePath);
    var fullName = Path.GetFileName(mediaFilePath);
    var isVideo = IsVideoPath(mediaFilePath);
    var candidates = new List<DetectedSidecarCandidate>();
    foreach (var companion in CompanionFileNames)
    {
      if (string.Equals(companion.SidecarType, VideoThmSidecarType, StringComparison.Ordinal) && !isVideo)
      {
        continue;
      }

      foreach (var name in CandidateNames(companion, stem, fullName))
      {
        var path = companion.InMetaFolder ? Path.Combine(directory, MetaFolderName, name) : Path.Combine(directory, name);
        if (AddIfExists(candidates, path, companion.SidecarType, companion.Form, mediaFilePath))
        {
          break;
        }
      }
    }

    return candidates;
  }

  /// <summary>
  /// The file names to check for one companion table entry. Apple <c>.AAE</c> files are commonly written with an
  /// uppercase extension on iOS and macOS exports, so both <c>.aae</c> and <c>.AAE</c> are checked on case-sensitive
  /// volumes without producing duplicate candidates on case-insensitive volumes.
  /// </summary>
  internal static IReadOnlyList<string> CandidateNames(CompanionFileName companion, string stem, string fullName)
  {
    if (companion.NameOf(stem, fullName) is not { } name)
    {
      return Array.Empty<string>();
    }

    if (string.Equals(companion.SidecarType, AppleAaeSidecarType, StringComparison.Ordinal)
        && name.EndsWith(".aae", StringComparison.Ordinal))
    {
      return new[] { name, name[..^4] + ".AAE" };
    }

    if (string.Equals(companion.SidecarType, VideoThmSidecarType, StringComparison.Ordinal)
        && name.EndsWith(".thm", StringComparison.Ordinal))
    {
      return new[] { name, name[..^4] + ".THM" };
    }

    return new[] { name };
  }

  internal static bool IsVideoPath(string filePath) =>
      FormatCatalog.Classify(filePath)?.Entry.Kind == MediaFormatKind.Video;

  private const string AppleEditedSuffix = "_edited";

  /// <summary>The original stem named by an Apple edited stem (<c>IMG_E1234</c> or <c>&lt;stem&gt;_edited</c>), or null.</summary>
  internal static string? AppleOriginalStem(string stem)
  {
    ArgumentNullException.ThrowIfNull(stem);
    if (stem.Length == 9 && stem.StartsWith("IMG_E", StringComparison.Ordinal) && HasFourAsciiDigits(stem, 5))
    {
      return "IMG_" + stem[5..];
    }

    if (stem.Length > AppleEditedSuffix.Length && stem.EndsWith(AppleEditedSuffix, StringComparison.Ordinal))
    {
      return stem[..^AppleEditedSuffix.Length];
    }

    return null;
  }

  /// <summary>The Apple edited stems that could name <paramref name="stem"/> as their original.</summary>
  internal static IReadOnlyList<string> AppleEditedStems(string stem)
  {
    ArgumentNullException.ThrowIfNull(stem);
    if (stem.Length == 0)
    {
      return Array.Empty<string>();
    }

    if (stem.Length == 8 && stem.StartsWith("IMG_", StringComparison.Ordinal) && HasFourAsciiDigits(stem, 4))
    {
      return new[] { "IMG_E" + stem[4..], stem + AppleEditedSuffix };
    }

    return new[] { stem + AppleEditedSuffix };
  }

  /// <summary>The <c>IMG_O1234</c> adjustment sidecar stem for an Apple edited <c>IMG_E1234</c> or <c>IMG_1234_edited</c> file, or null.</summary>
  internal static string? AppleOriginalOStem(string stem)
  {
    if (AppleOriginalStem(stem) is { Length: 8 } original
        && original.StartsWith("IMG_", StringComparison.Ordinal)
        && HasFourAsciiDigits(original, 4))
    {
      return "IMG_O" + original[4..];
    }

    return null;
  }

  private static bool HasFourAsciiDigits(string text, int start) =>
      char.IsAsciiDigit(text[start])
      && char.IsAsciiDigit(text[start + 1])
      && char.IsAsciiDigit(text[start + 2])
      && char.IsAsciiDigit(text[start + 3]);

  /// <summary>
  /// The original stem and full file name of a Google Takeout edited file named <c>&lt;stem&gt;-edited.&lt;ext&gt;</c>
  /// (case-insensitive <c>-edited</c> directly before the extension), or null for any other file name.
  /// </summary>
  internal static (string OriginalStem, string OriginalName)? TakeoutOriginalParts(string stem, string fullName)
  {
    const string suffix = "-edited";
    if (stem.Length <= suffix.Length || !stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
    {
      return null;
    }

    var extension = Path.GetExtension(fullName);
    if (extension.Length == 0)
    {
      return null;
    }

    var originalStem = stem[..^suffix.Length];
    return (originalStem, originalStem + extension);
  }

  public static bool HasTakeoutSignature(JsonElement root) =>
          root.ValueKind == JsonValueKind.Object
          && (root.TryGetProperty("photoTakenTime", out _)
                  || root.TryGetProperty("geoDataExif", out _)
                  || root.TryGetProperty("geoData", out _)
                  || root.TryGetProperty("googlePhotosOrigin", out _));

  private bool AddIfExists(List<DetectedSidecarCandidate> candidates, string candidatePath, string sidecarType, SidecarForm form, string mediaFilePath)
  {
    // A media file whose own name already carries the sidecar extension must
    // not associate with itself.
    if (string.Equals(Path.GetFullPath(candidatePath), Path.GetFullPath(mediaFilePath), StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    if (fileExists(candidatePath))
    {
      candidates.Add(new DetectedSidecarCandidate(candidatePath, sidecarType, form));
      return true;
    }

    return false;
  }
}
