namespace Minnex.Photos.Sidecar;

/// <summary>Limits and tool locations of the visual decode cascade.</summary>
/// <param name="WorkspaceRoot">
/// The directory that holds the per-decode temporary workspaces. The system temporary directory
/// when not set.
/// </param>
public sealed record MediaDecodeToolOptions(
        string? MagickPath = null,
        string? ExiftoolPath = null,
        string? FfmpegPath = null,
        int ProcessTimeoutMs = 60_000,
        int MaxProxyDimension = 2_048,
        long MaxEmbeddedPreviewBytes = 64L * 1024 * 1024,
        string? WorkspaceRoot = null,
        string? DcrawEmuPath = null)
{
  public const int MaximumProcessTimeoutMs = 5 * 60 * 1_000;
  public const long MaximumEmbeddedPreviewBytes = 256L * 1024 * 1024;

  public static MediaDecodeToolOptions FromEnvironment(Func<string, string?> getEnvironmentVariable)
  {
    ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
    return new MediaDecodeToolOptions(
            ReadString(getEnvironmentVariable, "MINNEX_DECODE_MAGICK_PATH") ?? ReadString(getEnvironmentVariable, "MINNEX_FINGERPRINT_MAGICK_PATH"),
            ReadString(getEnvironmentVariable, "MINNEX_EXTRACTION_EXIFTOOL_PATH") ?? ReadString(getEnvironmentVariable, "MINNEX_FINGERPRINT_EXIFTOOL_PATH"),
            ReadString(getEnvironmentVariable, "MINNEX_DECODE_FFMPEG_PATH") ?? ReadString(getEnvironmentVariable, "MINNEX_FINGERPRINT_FFMPEG_PATH"),
            ReadInt(getEnvironmentVariable, "MINNEX_FINGERPRINT_PROCESS_TIMEOUT_MS", 60_000),
            ReadInt(getEnvironmentVariable, "MINNEX_FINGERPRINT_MAX_PROXY_DIMENSION", 2_048),
            ReadLong(getEnvironmentVariable, "MINNEX_FINGERPRINT_MAX_PREVIEW_BYTES", 64L * 1024 * 1024),
            WorkspaceRoot: null,
            DcrawEmuPath: ReadString(getEnvironmentVariable, "MINNEX_DECODE_DCRAW_EMU_PATH") ?? ReadString(getEnvironmentVariable, "MINNEX_DECODE_LIBRAW_PATH")).Validate();
  }

  public MediaDecodeToolOptions Validate()
  {
    if (ProcessTimeoutMs is <= 0 or > MaximumProcessTimeoutMs
            || MaxProxyDimension is < 32 or > 4_096
            || MaxEmbeddedPreviewBytes is <= 0 or > MaximumEmbeddedPreviewBytes)
    {
      throw new ArgumentException(
              $"Media decode process timeout must be at most {MaximumProcessTimeoutMs} ms, proxy dimension must be between 32 and 4096 pixels, and embedded previews must be at most {MaximumEmbeddedPreviewBytes} bytes.");
    }

    return this;
  }

  private static string? ReadString(Func<string, string?> read, string name)
  {
    var value = read(name);
    return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
  }

  private static int ReadInt(Func<string, string?> read, string name, int fallback)
  {
    var raw = read(name);
    return string.IsNullOrWhiteSpace(raw)
            ? fallback
            : int.TryParse(raw, out var value) ? value : throw new ArgumentException($"{name} must be an integer.");
  }

  private static long ReadLong(Func<string, string?> read, string name, long fallback)
  {
    var raw = read(name);
    return string.IsNullOrWhiteSpace(raw)
            ? fallback
            : long.TryParse(raw, out var value) ? value : throw new ArgumentException($"{name} must be an integer.");
  }
}
