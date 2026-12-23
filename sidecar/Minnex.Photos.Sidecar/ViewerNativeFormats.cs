using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The formats the built-in viewer shows from the original file. This list is the only place that
/// decides it: every other media format in the catalog is shown through a display rendition.
/// </summary>
public static class ViewerNativeFormats
{
  private static readonly IReadOnlyDictionary<string, string> ContentTypes = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["jpg"] = "image/jpeg",
    ["jpeg"] = "image/jpeg",
    ["jpe"] = "image/jpeg",
    ["png"] = "image/png",
    ["apng"] = "image/apng",
    ["gif"] = "image/gif",
    ["webp"] = "image/webp",
    ["avif"] = "image/avif",
    ["bmp"] = "image/bmp",
    ["ico"] = "image/x-icon",
    ["svg"] = "image/svg+xml",

    // Containers that Chromium plays. Theora, the usual codec of .ogv, is not among Chromium's
    // codecs, so .ogv gets a keyframe rendition. A video in one of these containers whose codec the
    // player cannot decode falls back to its keyframe rendition in the viewer.
    ["mp4"] = "video/mp4",
    ["m4v"] = "video/mp4",
    ["mov"] = "video/mp4",
    ["webm"] = "video/webm",
  };

  private static readonly MediaFormatCatalog Catalog = MediaFormatCatalog.CreateDefault();

  public static IEnumerable<string> DistinctContentTypes => ContentTypes.Values.Distinct(StringComparer.Ordinal);

  /// <summary>The content type the viewer receives for the original, or null when the format needs a display rendition.</summary>
  public static string? ContentType(string fileFormatOrPath) =>
          ContentTypes.TryGetValue(MediaFormatCatalog.NormalizeExtension(fileFormatOrPath), out var contentType) ? contentType : null;

  public static bool IsNative(string fileFormatOrPath) => ContentType(fileFormatOrPath) is not null;

  /// <summary>A video the viewer plays from the original.</summary>
  public static bool IsVideo(string fileFormatOrPath) =>
          ContentType(fileFormatOrPath)?.StartsWith("video/", StringComparison.Ordinal) == true;

  /// <summary>Any video of the catalog: the viewer plays it when it is native, and shows its keyframe otherwise.</summary>
  public static bool IsAnyVideo(string fileFormatOrPath) =>
          Catalog.Classify(fileFormatOrPath)?.Entry.Kind == MediaFormatKind.Video;
}
