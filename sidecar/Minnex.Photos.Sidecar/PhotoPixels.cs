using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>Stored pictures as the pixels the shared model runtime takes: the runtime decodes no files.</summary>
internal static class PhotoPixels
{
  /// <summary>Decodes an image file to 8-bit RGB. Alpha is dropped and grey is repeated in each channel.</summary>
  public static RgbPixels Decode(string path)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    LibvipsRuntime.EnsureConfigured();
    using var image = LibvipsRuntime.Open(path, Enums.Access.Sequential, failOn: Enums.FailOn.Error);
    return Decode(image);
  }

  /// <summary>
  /// Decodes an image file to 8-bit RGB and squeezes it to <paramref name="size"/> by <paramref name="size"/> with
  /// libvips Lanczos3 without keeping its aspect ratio.
  /// </summary>
  public static RgbPixels DecodeLanczos3Square(string path, int size)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    ArgumentOutOfRangeException.ThrowIfLessThan(size, 1, nameof(size));
    LibvipsRuntime.EnsureConfigured();
    using var image = LibvipsRuntime.Open(path, Enums.Access.Sequential, failOn: Enums.FailOn.Error);
    return Decode(image, size);
  }

  /// <summary>8-bit RGB pixels of an open image. Alpha is dropped and grey is repeated in each channel.</summary>
  public static RgbPixels Decode(Image image) => Decode(image, squareSize: null);

  private static RgbPixels Decode(Image image, int? squareSize)
  {
    ArgumentNullException.ThrowIfNull(image);
    var owned = new List<Image>();
    Image Own(Image made)
    {
      owned.Add(made);
      return made;
    }

    try
    {
      var current = image;
      if (current.Interpretation == Enums.Interpretation.Cmyk)
      {
        current = Own(current.Colourspace(Enums.Interpretation.Srgb));
      }

      if (current.Format == Enums.BandFormat.Ushort)
      {
        // The high byte of each 16-bit value.
        current = Own(current.Cast(Enums.BandFormat.Uchar, shift: true));
      }
      else if (current.Format != Enums.BandFormat.Uchar)
      {
        current = Own(current.Colourspace(Enums.Interpretation.Srgb));
        current = Own(current.Cast(Enums.BandFormat.Uchar));
      }

      if (current.Bands is 1 or 2)
      {
        var grey = current.Bands == 1 ? current : Own(current.ExtractBand(0));
        current = Own(grey.Bandjoin(grey, grey));
      }
      else if (current.Bands > 3)
      {
        current = Own(current.ExtractBand(0, n: 3));
      }

      if (squareSize is { } size && (current.Width != size || current.Height != size))
      {
        current = Own(current.Resize(size / (double)current.Width, kernel: Enums.Kernel.Lanczos3, vscale: size / (double)current.Height));
      }

      return new RgbPixels(current.Width, current.Height, current.WriteToMemory<byte>());
    }
    finally
    {
      foreach (var intermediate in owned)
      {
        intermediate.Dispose();
      }
    }
  }

  /// <summary>
  /// Decodes a stored tier for the face models. The picture is turned by its orientation tag when it has one, flattened
  /// on black when it has alpha, and converted to 8-bit sRGB.
  /// </summary>
  public static FacePicture Face(string path, CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    LibvipsRuntime.EnsureConfigured();
    using var source = LibvipsRuntime.Open(path, Enums.Access.Random);
    return Face(source, cancellationToken);
  }

  public static FacePicture Face(Image source, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(source);
    using var oriented = source.Autorot();
    using var srgb = oriented.Interpretation == Enums.Interpretation.Srgb
            ? oriented.Copy()
            : oriented.Colourspace(Enums.Interpretation.Srgb);
    using var opaque = srgb.HasAlpha() ? srgb.Flatten(background: new[] { 0d, 0d, 0d }) : srgb.Copy();
    using var bands = opaque.Bands switch
    {
      3 => opaque.Copy(),
      > 3 => opaque.ExtractBand(0, n: 3),
      _ => opaque.Bandjoin(opaque, opaque),
    };
    using var bytes = bands.Cast(Enums.BandFormat.Uchar);
    bytes.SetProgress(progress: null, cancellationToken);
    var rgb = bytes.WriteToMemory<byte>();
    cancellationToken.ThrowIfCancellationRequested();
    return new FacePicture(bytes.Width, bytes.Height, rgb);
  }
}
