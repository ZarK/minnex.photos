using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Test-host decode adapter. Production startup never selects this type.
/// </summary>
public sealed class MediaDecodeFixtureAdapter : IMediaDecodeAdapter
{
  private readonly Func<MediaDecodeRequest, MediaDecodeResult>? script;
  private readonly MediaFormatCatalog formatCatalog = MediaFormatCatalog.CreateDefault();

  public MediaDecodeFixtureAdapter()
  {
  }

  public MediaDecodeFixtureAdapter(Func<MediaDecodeRequest, MediaDecodeResult> script)
  {
    this.script = script ?? throw new ArgumentNullException(nameof(script));
  }

  public MediaDecodeResult Decode(MediaDecodeRequest request, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(request);
    cancellationToken.ThrowIfCancellationRequested();
    if (script is not null)
    {
      return script(request);
    }

    if (string.IsNullOrWhiteSpace(request.SourcePath))
    {
      return MediaDecodeResult.Failed("Media decode path must be non-empty.");
    }

    if (request.SourcePath.Contains("..", StringComparison.Ordinal)
            && !Path.IsPathRooted(request.SourcePath))
    {
      return MediaDecodeResult.Failed("Decode source path must not traverse parent directories.", "decode_failure");
    }

    if (!File.Exists(request.SourcePath))
    {
      return MediaDecodeResult.Failed($"Source file '{request.SourcePath}' disappeared before decode.");
    }

    var info = new FileInfo(request.SourcePath);
    if (info.Length == 0)
    {
      return MediaDecodeResult.Failed($"Source file '{request.SourcePath}' is empty and cannot be decoded.");
    }

    var sample = ReadSample(request.SourcePath);
    if (LooksUndecodable(sample))
    {
      return MediaDecodeResult.Failed($"Source file '{request.SourcePath}' is not a decodable still, RAW preview, or video frame.");
    }

    var format = MediaFormatCatalog.NormalizeExtension(request.FileFormat);
    var classification = formatCatalog.Classify(request.FileFormat);
    if (classification is null || classification.Entry.Kind == MediaFormatKind.Sidecar)
    {
      return MediaDecodeResult.Failed(
              $"No visual decoder is registered for '{request.FileFormat}'.",
              "unsupported_visual_format");
    }

    var (decodePath, artifactClass, warningType, message) = Route(format, classification, request.Settings ?? MediaDecodeSettings.CreateDefault());
    var width = request.FallbackWidth;
    var height = request.FallbackHeight;
    return MediaDecodeResult.Succeeded(
            decodePath,
            artifactClass,
            request.SourcePath,
            width: width,
            height: height,
            warningType: warningType,
            message: message,
            durationMilliseconds: decodePath == FingerprintDecodePath.RawFull ? 12 : null);
  }

  internal static (FingerprintDecodePath Path, PerceptualInputArtifactClass Artifact, string? WarningType, string? Message) Route(
          string format,
          MediaFormatClassification classification,
          MediaDecodeSettings settings)
  {
    if (classification.Entry.Kind == MediaFormatKind.Video)
    {
      return (FingerprintDecodePath.FfmpegKeyframe, PerceptualInputArtifactClass.VideoKeyframe, null, null);
    }

    if (classification.Entry.Family == "images_raw")
    {
      if (settings.RawPreferEmbeddedPreview)
      {
        return (FingerprintDecodePath.RawPreview, PerceptualInputArtifactClass.EmbeddedPreview, null, null);
      }

      return (
              FingerprintDecodePath.RawFull,
              PerceptualInputArtifactClass.RenderedProxy,
              "decode_fallback",
              "No embedded RAW preview was available; a bounded full RAW decode was used.");
    }

    if (MediaDecodeFamilies.IsHeif(format))
    {
      return (format == "avif" ? FingerprintDecodePath.LibvipsStill : FingerprintDecodePath.FfmpegHeif, PerceptualInputArtifactClass.SourceDecode, null, null);
    }

    if (MediaDecodeFamilies.IsFastStill(format))
    {
      return (FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, null, null);
    }

    return (FingerprintDecodePath.ImagePrep, PerceptualInputArtifactClass.RenderedProxy, null, null);
  }

  private static byte[] ReadSample(string path)
  {
    using var stream = File.OpenRead(path);
    var buffer = new byte[Math.Min(64, stream.Length)];
    _ = stream.Read(buffer, 0, buffer.Length);
    return buffer;
  }

  private static bool LooksUndecodable(byte[] sample)
  {
    if (sample.Length == 0)
    {
      return true;
    }

    var text = System.Text.Encoding.UTF8.GetString(sample);
    return text.Contains("not-a-decodable-image", StringComparison.Ordinal);
  }
}
