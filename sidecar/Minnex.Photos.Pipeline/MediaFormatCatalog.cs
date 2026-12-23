using System.Text.Json.Serialization;

namespace Minnex.Photos.Pipeline;

[JsonConverter(typeof(StrictJsonStringEnumConverter<MediaFormatKind>))]
public enum MediaFormatKind
{
  [JsonStringEnumMemberName("image")]
  Image,

  [JsonStringEnumMemberName("animated_image")]
  AnimatedImage,

  [JsonStringEnumMemberName("video")]
  Video,

  [JsonStringEnumMemberName("sidecar")]
  Sidecar,
}

public sealed record MediaFormatCapabilityMetadata(
    string ContainerFamily,
    IReadOnlyList<string> ExpectedMagicSignatures,
    IReadOnlyList<string> LikelyCodecFamilies,
    bool CanContainAlpha,
    bool CanContainAnimation,
    bool CanContainVideo,
    bool CanHaveCompanionSidecars,
    IReadOnlyList<string> ExpectedProbeStages);

/// <param name="DecodeGaps">
/// Notes on the extensions of this family whose pixels the installed decode tools cannot read, by
/// extension. Such a file is still discovered and gets its metadata; only an embedded preview can
/// show it, and without one its decode fails as an unsupported format with the note as the reason.
/// </param>
public sealed record MediaFormatEntry(
    string Family,
    string Label,
    MediaFormatKind Kind,
    IReadOnlyList<string> IntakeExtensions,
    MediaFormatCapabilityMetadata Capabilities,
    IReadOnlyDictionary<string, string>? DecodeGaps = null)
{
  public bool DiscoverableByDiscovery => Kind != MediaFormatKind.Sidecar;
}

public sealed record MediaFormatClassification(string FileFormat, MediaFormatEntry Entry)
{
  public bool IsDiscoverableMedia => Entry.DiscoverableByDiscovery;

  public bool IsCompanionSidecar => Entry.Kind == MediaFormatKind.Sidecar;
}

public sealed class MediaFormatCatalog
{
  private readonly IReadOnlyDictionary<string, MediaFormatEntry> entriesByExtension;

  public MediaFormatCatalog(IReadOnlyList<MediaFormatEntry> entries)
  {
    ArgumentNullException.ThrowIfNull(entries);
    Entries = entries.ToArray();
    entriesByExtension = BuildLookup(Entries);
  }

  public IReadOnlyList<MediaFormatEntry> Entries { get; }

  public static MediaFormatCatalog CreateDefault() => new(new[]
  {
        Entry(
            "images_raster",
            "Images, raster",
            MediaFormatKind.Image,
            new[]
            {
                ".avif", ".avs", ".bmp", ".cin", ".cur", ".dcm", ".dcx", ".dds", ".dib", ".dpx", ".exr", ".farbfeld",
                ".ff", ".fits", ".fpx", ".hdr", ".heic", ".heif", ".hif", ".icn", ".icns", ".ico", ".j2c", ".j2k",
                ".jbig", ".jfif", ".jng", ".jp2", ".jpc", ".jpe", ".jpeg", ".jpg", ".jps", ".jxl", ".miff", ".mpo",
                ".nar", ".pam", ".pbm", ".pcd", ".pct", ".pcx", ".pfm", ".pgm", ".pict", ".png", ".pnm", ".ppm",
                ".qoi", ".rle", ".sgi", ".tga", ".tif", ".tiff", ".tim", ".viff", ".wbmp", ".wpg", ".xbm", ".xpm",
                ".xwd",
            },
            new MediaFormatCapabilityMetadata(
                "raster-image",
                new[] { "image magic signature", "container brand where applicable" },
                new[] { "bitmap", "heif", "jpeg2000", "jpeg-xl", "webp" },
                CanContainAlpha: true,
                CanContainAnimation: false,
                CanContainVideo: false,
                CanHaveCompanionSidecars: true,
                ExpectedProbeStages: new[] { "metadata_file_magic", "metadata_imagemagick_libvips", "metadata_exiftool" })),
        Entry(
            "images_webp",
            "Images, WebP",
            MediaFormatKind.Image,
            new[] { ".webp" },
            new MediaFormatCapabilityMetadata(
                "webp-image",
                new[] { "RIFF WEBP signature" },
                new[] { "webp" },
                CanContainAlpha: true,
                CanContainAnimation: true,
                CanContainVideo: false,
                CanHaveCompanionSidecars: true,
                ExpectedProbeStages: new[] { "metadata_file_magic", "metadata_imagemagick_libvips", "animated_frame_extraction" })),
        Entry(
            "images_animated",
            "Images, animated",
            MediaFormatKind.AnimatedImage,
            new[] { ".ani", ".apng", ".gif", ".mng" },
            new MediaFormatCapabilityMetadata(
                "animated-image",
                new[] { "animated image signature" },
                new[] { "gif", "png-animation", "mng", "windows-cursor-animation" },
                CanContainAlpha: true,
                CanContainAnimation: true,
                CanContainVideo: false,
                CanHaveCompanionSidecars: true,
                ExpectedProbeStages: new[] { "metadata_file_magic", "metadata_imagemagick_libvips", "animated_frame_extraction" })),
        Entry(
            "images_raw",
            "Images, RAW",
            MediaFormatKind.Image,
            new[]
            {
                ".dng", ".raw", ".3fr", ".ari", ".arw", ".craw", ".cr2", ".cr3", ".crw", ".crm", ".cs1", ".dcr", ".eip",
                ".erf", ".fff", ".iiq", ".kdc", ".mdc", ".mef", ".arq", ".gpr", ".mos", ".mrw", ".nef", ".nrw", ".orf",
                ".ori", ".pef", ".raf", ".rw2", ".rwl", ".sr2", ".sraw", ".srf", ".srw", ".sti", ".x3f",
            },
            new MediaFormatCapabilityMetadata(
                "raw-photo",
                new[] { "raw camera signature", "tiff-based raw structure where applicable" },
                new[] { "camera-raw", "dng", "tiff-raw" },
                CanContainAlpha: false,
                CanContainAnimation: false,
                CanContainVideo: false,
                CanHaveCompanionSidecars: true,
                ExpectedProbeStages: new[] { "metadata_file_magic", "metadata_libraw_preview", "metadata_exiftool" }),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["arq"] = "Sony Pixel Shift ARQ opens in ImageMagick as a TIFF directory missing the required ImageLength field, which the installed decode tools cannot read.",
                ["gpr"] = "GoPro RAW stores its image with the VC-5 codec, which the installed decode tools cannot read.",
            }),
        Entry(
            "images_vector_metafile",
            "Images, vector/metafile",
            MediaFormatKind.Image,
            new[] { ".cgm", ".emf", ".eps", ".ps", ".svg", ".wmf" },
            new MediaFormatCapabilityMetadata(
                "vector-metafile",
                new[] { "vector document signature", "xml or postscript marker where applicable" },
                new[] { "svg", "postscript", "windows-metafile", "cgm" },
                CanContainAlpha: true,
                CanContainAnimation: false,
                CanContainVideo: false,
                CanHaveCompanionSidecars: true,
                ExpectedProbeStages: new[] { "metadata_file_magic", "metadata_exiftool" })),
        Entry(
            "images_editor_authoring",
            "Images, editor/authoring",
            MediaFormatKind.Image,
            new[] { ".abr", ".acdc", ".afphoto", ".cnv", ".cpt", ".cvx", ".gsd", ".jbr", ".kra", ".ora", ".pbr", ".psb", ".psd", ".psp", ".pspimage", ".xcf" },
            new MediaFormatCapabilityMetadata(
                "editor-authoring",
                new[] { "application document signature" },
                new[] { "photoshop", "affinity-photo", "krita", "gimp", "painter", "brush-library" },
                CanContainAlpha: true,
                CanContainAnimation: false,
                CanContainVideo: false,
                CanHaveCompanionSidecars: true,
                ExpectedProbeStages: new[] { "metadata_file_magic", "metadata_exiftool" })),
        Entry(
            "videos",
            "Videos",
            MediaFormatKind.Video,
            new[]
            {
                ".mov", ".qt", ".mp4", ".mp4v", ".m4v", ".ismv", ".avi", ".mpg", ".mpeg", ".wmv", ".asf", ".dvr-ms",
                ".wtv", ".mkv", ".mts", ".m2ts", ".ts", ".m2t", ".tod", ".mod", ".dat", ".dv", ".dif", ".vob", ".webm",
                ".ogv", ".ogm", ".3gp", ".3g2", ".rm", ".rmvb", ".flv", ".f4v", ".f4p", ".mxf", ".lrv", ".lrf", ".insv",
                ".360",
            },
            new MediaFormatCapabilityMetadata(
                "video-container",
                new[] { "video container signature", "container brand where applicable" },
                new[] { "quicktime", "mpeg", "matroska", "webm", "windows-media", "transport-stream", "raw-video-container" },
                CanContainAlpha: true,
                CanContainAnimation: true,
                CanContainVideo: true,
                CanHaveCompanionSidecars: true,
                ExpectedProbeStages: new[] { "metadata_file_magic", "metadata_ffprobe", "video_keyframe_poster" })),
        Entry(
            "companion_sidecars",
            "Companion sidecars",
            MediaFormatKind.Sidecar,
            new[] { ".json", ".xmp", ".thm", ".aae" },
            new MediaFormatCapabilityMetadata(
                "companion-metadata",
                new[] { "metadata sidecar payload" },
                new[] { "json", "xmp", "jpeg-thumbnail", "apple-adjustment" },
                CanContainAlpha: false,
                CanContainAnimation: false,
                CanContainVideo: false,
                CanHaveCompanionSidecars: false,
                ExpectedProbeStages: new[] { "metadata_file_magic", "metadata_exiftool", "sidecar_association" })),
    });

  public MediaFormatClassification? Classify(string extensionOrPath)
  {
    var extension = NormalizeExtension(extensionOrPath);
    return entriesByExtension.TryGetValue(extension, out var entry)
        ? new MediaFormatClassification(extension, entry)
        : null;
  }

  /// <summary>The note on a format whose pixels the installed decode tools cannot read, or null.</summary>
  public string? DecodeGap(string extensionOrPath) =>
      Classify(extensionOrPath) is { } classification
      && classification.Entry.DecodeGaps?.TryGetValue(classification.FileFormat, out var gap) == true
          ? gap
          : null;

  public bool IsDiscoverableMedia(string extensionOrPath) => Classify(extensionOrPath)?.IsDiscoverableMedia == true;

  public bool IsCompanionSidecar(string extensionOrPath) => Classify(extensionOrPath)?.IsCompanionSidecar == true;

  /// <summary>
  /// What the first bytes of a file (<see cref="MediaContentSignatures.HeadLength"/> at most) say about the type of its
  /// extension: the first signature they hold agrees with the extension or names another media type; with no signature,
  /// the file holds no photo or video when its extension needs one, and the name decides when it does not.
  /// </summary>
  public MediaContentVerdict Identify(string extensionOrPath, ReadOnlySpan<byte> head)
  {
    var extension = NormalizeExtension(extensionOrPath);
    var content = MediaContentSignatures.ByExtension.GetValueOrDefault(extension);
    if (MediaContentSignatures.Match(head) is { } signature)
    {
      return content?.SignatureIds.Contains(signature.Id, StringComparer.Ordinal) == true
          ? new MediaContentVerdict(MediaContentMatch.Agrees, null)
          : new MediaContentVerdict(MediaContentMatch.OtherMedia, signature.FileFormat);
    }

    return new MediaContentVerdict(content?.Required == true ? MediaContentMatch.NotMedia : MediaContentMatch.NoSignature, null);
  }

  public static string NormalizeExtension(string extensionOrPath)
  {
    if (string.IsNullOrWhiteSpace(extensionOrPath))
    {
      return string.Empty;
    }

    var token = extensionOrPath.Trim().Replace('\\', '/');
    var slashIndex = token.LastIndexOf('/');
    if (slashIndex >= 0)
    {
      token = token[(slashIndex + 1)..];
    }

    var dotIndex = token.LastIndexOf('.');
    if (dotIndex >= 0)
    {
      token = token[(dotIndex + 1)..];
    }

    return token.TrimStart('.').ToLowerInvariant();
  }

  private static MediaFormatEntry Entry(
      string family,
      string label,
      MediaFormatKind kind,
      IReadOnlyList<string> extensions,
      MediaFormatCapabilityMetadata capabilities,
      IReadOnlyDictionary<string, string>? decodeGaps = null) =>
      new(family, label, kind, extensions.Select(NormalizeExtension).ToArray(), capabilities, decodeGaps);

  private static IReadOnlyDictionary<string, MediaFormatEntry> BuildLookup(IReadOnlyList<MediaFormatEntry> entries)
  {
    var lookup = new Dictionary<string, MediaFormatEntry>(StringComparer.Ordinal);
    foreach (var entry in entries)
    {
      if (string.IsNullOrWhiteSpace(entry.Family))
      {
        throw new ArgumentException("Media format catalog entries must declare a family.", nameof(entries));
      }

      if (entry.IntakeExtensions.Count == 0)
      {
        throw new ArgumentException($"Media format family '{entry.Family}' must include at least one intake extension.", nameof(entries));
      }

      foreach (var extension in entry.IntakeExtensions.Select(NormalizeExtension))
      {
        if (extension.Length == 0)
        {
          throw new ArgumentException($"Media format family '{entry.Family}' includes an empty intake extension.", nameof(entries));
        }

        if (!lookup.TryAdd(extension, entry))
        {
          throw new ArgumentException($"Media extension '{extension}' is registered by more than one format family.", nameof(entries));
        }
      }
    }

    return lookup;
  }
}
