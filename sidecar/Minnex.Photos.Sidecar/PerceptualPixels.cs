using NetVips;

namespace Minnex.Photos.Sidecar;

internal sealed class PerceptualDecodeException : Exception
{
  public PerceptualDecodeException(string message, Exception? innerException = null, string? warningType = null)
          : base(message, innerException)
  {
    WarningType = string.IsNullOrWhiteSpace(warningType) ? "decode_failure" : warningType;
  }

  public string WarningType { get; }
}

/// <summary>
/// The perceptual hash input of a decoded still: the still in its own orientation (the libvips
/// autorotate of its IFD0 tag), flattened on white, shrunk with a linear kernel to the 9x8 and
/// 32x32 grayscale grids. It depends only on the decoded pixels, never on resolved metadata, and
/// any change to it changes stored hashes.
/// </summary>
internal static class PerceptualPixels
{
  public static PerceptualPixelInputs From(Image source, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(source);
    if (source.Width <= 0 || source.Height <= 0)
    {
      throw new PerceptualDecodeException("libvips decoded an image with invalid dimensions.");
    }

    using var oriented = source.Autorot();
    using var visual = oriented.HasAlpha()
            ? oriented.Flatten(background: new[] { 255d, 255d, 255d })
            : oriented.Copy();
    var dhash = Normalize(visual, PerceptualHash.DhashWidth, PerceptualHash.DhashHeight, cancellationToken);
    var phash = Normalize(visual, PerceptualHash.PhashSize, PerceptualHash.PhashSize, cancellationToken);
    return new PerceptualPixelInputs(dhash, phash);
  }

  /// <summary>Only the dHash input of <see cref="From"/>, made the same way, for a picture whose pHash is not needed.</summary>
  public static byte[] DhashPixels(Image source, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(source);
    if (source.Width <= 0 || source.Height <= 0)
    {
      throw new PerceptualDecodeException("libvips decoded an image with invalid dimensions.");
    }

    using var oriented = source.Autorot();
    using var visual = oriented.HasAlpha()
            ? oriented.Flatten(background: new[] { 255d, 255d, 255d })
            : oriented.Copy();
    return Normalize(visual, PerceptualHash.DhashWidth, PerceptualHash.DhashHeight, cancellationToken);
  }

  private static byte[] Normalize(Image source, int width, int height, CancellationToken cancellationToken)
  {
    var horizontalScale = width / (double)source.Width;
    var verticalScale = height / (double)source.Height;
    using var resized = source.Resize(
            horizontalScale,
            kernel: Enums.Kernel.Linear,
            vscale: verticalScale);
    using var grayscale = resized.Colourspace(Enums.Interpretation.Bw);
    using var bytesImage = grayscale.Cast(Enums.BandFormat.Uchar);
    bytesImage.SetProgress(progress: null, cancellationToken);
    var bytes = bytesImage.WriteToMemory<byte>();
    cancellationToken.ThrowIfCancellationRequested();
    var expectedLength = checked(width * height);
    if (bytes.Length != expectedLength)
    {
      throw new PerceptualDecodeException($"libvips grayscale output must contain exactly {expectedLength} bytes; got {bytes.Length}.");
    }

    return bytes;
  }
}
