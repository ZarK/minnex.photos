using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <param name="RawPreviewMinimumLongEdge">
/// When set, a RAW file whose embedded JPEGs are all smaller than this on their long edge (and than
/// the source) is decoded in full. Display images set it. Without it, the tiers and the perceptual
/// hash take the largest embedded JPEG when the preview is below the largest tier, and decode in
/// full only a RAW that holds no JPEG.
/// </param>
public sealed record MediaDecodeSettings(
        double VideoKeyframeTimeSeconds = MediaDecodeSettings.DefaultVideoKeyframeTimeSeconds,
        bool RawPreferEmbeddedPreview = true,
        int? RawPreviewMinimumLongEdge = null)
{
  public const double DefaultVideoKeyframeTimeSeconds = 1.0;
  public const double MaximumVideoKeyframeTimeSeconds = 3_600.0;

  public static MediaDecodeSettings CreateDefault() => new();

  public static MediaDecodeSettings FromThumbnail(ThumbnailStageSettings settings) =>
          new(settings.VideoKeyframeTimeSeconds, settings.RawPreferEmbeddedPreview);
}

public sealed record MediaDecodeRequest(
        string SourcePath,
        string FileFormat,
        MediaDecodeSettings? Settings = null,
        string? ItemId = null,
        int? FallbackWidth = null,
        int? FallbackHeight = null);

public sealed class MediaDecodeResult : IDisposable
{
  private readonly Action? dispose;
  private readonly Lazy<(int? Width, int? Height)> dimensions;

  private MediaDecodeResult(
          bool success,
          FingerprintDecodePath decodePath,
          PerceptualInputArtifactClass artifactClass,
          Lazy<(int? Width, int? Height)> dimensions,
          string? warningType,
          string? message,
          string? stillImagePath,
          long? durationMilliseconds,
          bool orientationApplied,
          string? decoderTool,
          Action? dispose)
  {
    Success = success;
    DecodePath = decodePath;
    ArtifactClass = artifactClass;
    this.dimensions = dimensions;
    WarningType = warningType;
    Message = message;
    StillImagePath = stillImagePath;
    DurationMilliseconds = durationMilliseconds;
    OrientationApplied = orientationApplied;
    DecoderTool = decoderTool;
    this.dispose = dispose;
  }

  public bool Success { get; }
  public FingerprintDecodePath DecodePath { get; }
  public PerceptualInputArtifactClass ArtifactClass { get; }
  /// <summary>Width of the decoded still; read on first use while the result is undisposed.</summary>
  public int? Width => dimensions.Value.Width;

  /// <summary>Height of the decoded still; read on first use while the result is undisposed.</summary>
  public int? Height => dimensions.Value.Height;
  public string? WarningType { get; }
  public string? Message { get; }
  public string? StillImagePath { get; }
  public long? DurationMilliseconds { get; }

  /// <summary>
  /// True when the decoder already turned the still upright (an auto-oriented proxy, libheif's
  /// transforms or ffmpeg's display rotation), so the source's EXIF orientation must not be applied again.
  /// </summary>
  public bool OrientationApplied { get; }

  /// <summary>Identifies the specific decoder backend that produced this still (e.g. <c>ffmpeg</c>, <c>dcraw_emu</c>, <c>imagemagick</c>, <c>ari-native</c>, <c>ora-native</c>).</summary>
  public string? DecoderTool { get; }

  public static MediaDecodeResult Succeeded(
          FingerprintDecodePath decodePath,
          PerceptualInputArtifactClass artifactClass,
          string? stillImagePath,
          int? width = null,
          int? height = null,
          string? warningType = null,
          string? message = null,
          long? durationMilliseconds = null,
          Action? dispose = null,
          Func<(int? Width, int? Height)>? readDimensions = null,
          bool orientationApplied = false,
          string? decoderTool = null) =>
          new(
                  true,
                  decodePath,
                  artifactClass,
                  new Lazy<(int? Width, int? Height)>(readDimensions ?? (() => (width, height))),
                  warningType,
                  message,
                  stillImagePath,
                  durationMilliseconds,
                  orientationApplied,
                  decoderTool,
                  dispose);

  public static MediaDecodeResult Failed(
          string message,
          string warningType = "decode_failure",
          FingerprintDecodePath decodePath = FingerprintDecodePath.None,
          Action? dispose = null) =>
          new(
                  false,
                  decodePath,
                  PerceptualInputArtifactClass.None,
                  new Lazy<(int? Width, int? Height)>(() => (null, null)),
                  warningType,
                  message,
                  null,
                  null,
                  false,
                  null,
                  dispose);

  public MediaDecodeResult AndDispose(Action extra)
  {
    ArgumentNullException.ThrowIfNull(extra);
    var prior = dispose;
    return new MediaDecodeResult(
            Success,
            DecodePath,
            ArtifactClass,
            dimensions,
            WarningType,
            Message,
            StillImagePath,
            DurationMilliseconds,
            OrientationApplied,
            DecoderTool,
            () =>
            {
              try
              {
                prior?.Invoke();
              }
              finally
              {
                extra();
              }
            });
  }

  public void Dispose() => dispose?.Invoke();
}

public interface IMediaDecodeAdapter
{
  MediaDecodeResult Decode(MediaDecodeRequest request, CancellationToken cancellationToken);

  /// <summary>
  /// Decodes, runs <paramref name="consume"/> on the result and disposes it.
  /// Adapters with a fallback decode rerun the consumer on the fallback still
  /// when the consumer cannot read the primary one.
  /// </summary>
  T Decode<T>(MediaDecodeRequest request, Func<MediaDecodeResult, T> consume, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(consume);
    using var decoded = Decode(request, cancellationToken);
    return consume(decoded);
  }
}

internal static class MediaDecodeFamilies
{
  /// <summary>The HEIF family: its brands, not its extension, choose the decoder.</summary>
  internal static readonly HashSet<string> HeifFormats = new(StringComparer.Ordinal) { "avif", "heic", "heif" };
  /// <summary>
  /// Still-image formats decoded cross-platform via bundled LGPL FFmpeg 7.1 (OpenEXR and JPEG 2000),
  /// ensuring full macOS parity without requiring ImageMagick OpenEXR/OpenJP2 delegates.
  /// </summary>
  internal static readonly HashSet<string> FfmpegStillFormats = new(StringComparer.Ordinal) { "exr", "j2c", "jp2", "j2k", "jpc" };
  /// <summary>
  /// The stills that the bundled libvips opens itself. It has no BMP, ICO, JPEG 2000 or JPEG XL
  /// loader, so those go straight to FFmpeg or ImageMagick instead of failing a libvips open first.
  /// </summary>
  internal static readonly HashSet<string> FastStillFormats = new(StringComparer.Ordinal)
  {
    "gif", "apng", "jpeg", "jpg", "jpe", "png", "svg", "tif", "tiff", "webp",
  };

  public static bool IsHeif(string format) => HeifFormats.Contains(format);

  public static bool IsFfmpegStill(string format) => FfmpegStillFormats.Contains(format);

  public static bool IsFastStill(string format) => FastStillFormats.Contains(format);
}

internal static class MediaDecodeComposition
{
  public static IMediaDecodeAdapter CreateProduction(Func<CancellationToken, IDisposable>? acquireToolSlot = null) =>
          new ProductionMediaDecodeAdapter(acquireToolSlot: acquireToolSlot);
}
