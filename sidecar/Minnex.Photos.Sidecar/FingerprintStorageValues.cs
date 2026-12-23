using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Maps fingerprint and perceptual hash domain enums to and from the exact strings stored in SQLite columns.
/// </summary>
public static class FingerprintStorageValues
{
  private static readonly HashSet<string> AllowedHashStatuses = new(StringComparer.Ordinal)
  {
                "complete",
                "partial",
                "failed",
  };

  public static string FormatHashStatus(FingerprintHashStatus status) => status switch
  {
    FingerprintHashStatus.Complete => "complete",
    FingerprintHashStatus.Partial => "partial",
    FingerprintHashStatus.Failed => "failed",
    _ => throw new ArgumentOutOfRangeException(nameof(status)),
  };

  public static FingerprintHashStatus ParseHashStatus(string value)
  {
    if (!AllowedHashStatuses.Contains(value))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_hash_status", $"Unsupported hash status '{value}'.");
    }

    return value switch
    {
      "complete" => FingerprintHashStatus.Complete,
      "partial" => FingerprintHashStatus.Partial,
      "failed" => FingerprintHashStatus.Failed,
      _ => throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_hash_status", $"Unsupported hash status '{value}'."),
    };
  }

  public static string FormatDecodePath(FingerprintDecodePath path) => path switch
  {
    FingerprintDecodePath.LibvipsStill => "libvips-still",
    FingerprintDecodePath.LibvipsHeic => "libvips-heic",
    FingerprintDecodePath.RawPreview => "raw-preview",
    FingerprintDecodePath.RawFull => "raw-full",
    FingerprintDecodePath.ImagePrep => "image-prep",
    FingerprintDecodePath.FfmpegKeyframe => "ffmpeg-keyframe",
    FingerprintDecodePath.FfmpegHeif => "ffmpeg-heif",
    FingerprintDecodePath.None => "none",
    _ => throw new ArgumentOutOfRangeException(nameof(path)),
  };

  public static FingerprintDecodePath ParseDecodePath(string value) => value switch
  {
    "libvips-still" => FingerprintDecodePath.LibvipsStill,
    "libvips-heic" => FingerprintDecodePath.LibvipsHeic,
    "raw-preview" => FingerprintDecodePath.RawPreview,
    "raw-full" => FingerprintDecodePath.RawFull,
    "image-prep" => FingerprintDecodePath.ImagePrep,
    "ffmpeg-keyframe" => FingerprintDecodePath.FfmpegKeyframe,
    "ffmpeg-heif" => FingerprintDecodePath.FfmpegHeif,
    "none" => FingerprintDecodePath.None,
    _ => throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_decode_path", $"Unsupported decode path '{value}'."),
  };

  public static string FormatArtifactClass(PerceptualInputArtifactClass artifact) => artifact switch
  {
    PerceptualInputArtifactClass.SourceDecode => "source_decode",
    PerceptualInputArtifactClass.EmbeddedPreview => "embedded_preview",
    PerceptualInputArtifactClass.RenderedProxy => "rendered_proxy",
    PerceptualInputArtifactClass.VideoKeyframe => "video_keyframe",
    PerceptualInputArtifactClass.None => "none",
    _ => throw new ArgumentOutOfRangeException(nameof(artifact)),
  };

  public static PerceptualInputArtifactClass ParseArtifactClass(string value) => value switch
  {
    "source_decode" => PerceptualInputArtifactClass.SourceDecode,
    "embedded_preview" => PerceptualInputArtifactClass.EmbeddedPreview,
    "rendered_proxy" => PerceptualInputArtifactClass.RenderedProxy,
    "video_keyframe" => PerceptualInputArtifactClass.VideoKeyframe,
    "none" => PerceptualInputArtifactClass.None,
    _ => throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_perceptual_artifact", $"Unsupported perceptual input artifact class '{value}'."),
  };
}
