using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>The RGB bytes of the small copy that colour analysis reads, three bytes per pixel, row by row.</summary>
public sealed record ColorPixels(byte[] Rgb, int Width, int Height);

/// <summary>
/// Reduces a stored thumbnail tier to fit within 64 x 64 pixels, keeping its shape, and returns its
/// sRGB bytes. The tier is already upright; transparency is flattened on white.
/// </summary>
public static class ColorThumbnailPixels
{
  /// <summary>
  /// Reads a tier file. A tier is a few kilobytes, so it is read whole and decoded from memory,
  /// which is several times faster than letting libvips open the file.
  /// </summary>
  public static ColorPixels Read(string thumbnailPath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(thumbnailPath);
    LibvipsRuntime.EnsureConfigured();
    var encoded = File.ReadAllBytes(thumbnailPath);
    using var source = Image.NewFromBuffer(encoded, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
    return From(source);
  }

  public static ColorPixels From(Image source)
  {
    ArgumentNullException.ThrowIfNull(source);
    var scale = (double)ColorAnalysis.AnalysisSize / Math.Max(source.Width, source.Height);
    var width = Math.Max(1, (int)Math.Round(source.Width * scale, MidpointRounding.AwayFromZero));
    var height = Math.Max(1, (int)Math.Round(source.Height * scale, MidpointRounding.AwayFromZero));
    using var srgb = source.Interpretation == Enums.Interpretation.Srgb ? source.Copy() : source.Colourspace(Enums.Interpretation.Srgb);
    using var opaque = srgb.HasAlpha() ? srgb.Flatten(background: new[] { 255d, 255d, 255d }) : srgb.Copy();
    using var resized = opaque.Resize((double)width / opaque.Width, vscale: (double)height / opaque.Height, kernel: Enums.Kernel.Lanczos3);
    using var bytes = resized.Cast(Enums.BandFormat.Uchar);
    var rgb = bytes.WriteToMemory<byte>();
    if (rgb.Length != width * height * 3 || bytes.Bands != 3)
    {
      throw new InvalidOperationException($"The colour copy should hold {width} x {height} RGB pixels; libvips gave {bytes.Width} x {bytes.Height} with {bytes.Bands} bands.");
    }

    return new ColorPixels(rgb, width, height);
  }
}
