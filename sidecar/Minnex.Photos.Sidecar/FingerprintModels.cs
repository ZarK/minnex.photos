namespace Minnex.Photos.Sidecar;

public enum FingerprintHashStatus
{
  Complete,
  Partial,
  Failed,
}

public enum FingerprintDecodePath
{
  LibvipsStill,

  /// <summary>A HEIC still decoded by libvips; only read back from rows written before ffmpeg-heif.</summary>
  LibvipsHeic,
  RawPreview,

  /// <summary>Bounded full-sensor RAW decode (bundled LibRaw dcraw_emu, native ARRIRAW decoder, or ImageMagick fallback).</summary>
  RawFull,

  /// <summary>Bounded still-image proxy preparation (bundled FFmpeg for OpenEXR/JPEG 2000 or ImageMagick for long-tail stills).</summary>
  ImagePrep,
  FfmpegKeyframe,

  /// <summary>An HEVC-coded HEIF still (HEIC) decoded at full size by ffmpeg.</summary>
  FfmpegHeif,
  None,
}

public enum PerceptualInputArtifactClass
{
  SourceDecode,
  EmbeddedPreview,
  RenderedProxy,
  VideoKeyframe,
  None,
}

/// <summary>The exact byte identity of one revision.</summary>
/// <param name="TrailingZeroBytes">The zero bytes at the end of the file, counted while hashing.</param>
public sealed record FingerprintWrite(
        byte[] ContentHash,
        string ContentHashHex,
        long FastHash,
        FingerprintHashStatus HashStatus,
        long BytesHashed,
        long TrailingZeroBytes = 0);

public sealed record FingerprintRow(
        string RevisionId,
        byte[] ContentHash,
        string ContentHashHex,
        long FastHash,
        FingerprintHashStatus HashStatus,
        long BytesHashed,
        long TrailingZeroBytes,
        string HashedAt);
