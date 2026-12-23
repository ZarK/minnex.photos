using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Raw sharpness: the variance of the 4-neighbour Laplacian on a grayscale copy of a thumbnail tier,
/// 256 px on its long side. libvips decodes the tier to 8-bit sRGB; the grayscale copy uses the
/// fixed-point luma weights 0.299, 0.587 and 0.114, and is resampled with a separable cubic
/// convolution (a = −0.5) whose support widens with the reduction, with 8-bit rounding between the
/// horizontal and the vertical pass. The <c>small</c> tier is already 256 px on its long side and is
/// read as it is. The value is raw: the UI reads it as a percentile of the reference statistics.
/// </summary>
public static class ImageSharpness
{
  public const int LongSide = 256;

  private const int PrecisionBits = 32 - 8 - 2;
  private const double CubicA = -0.5;
  private const double CubicSupport = 2.0;

  /// <summary>The sharpness of a stored tier file; 0 for an image too small to measure.</summary>
  public static double Measure(string tierPath, CancellationToken cancellationToken)
  {
    LibvipsRuntime.EnsureConfigured();
    using var image = LibvipsRuntime.Open(tierPath, Enums.Access.Sequential, Enums.FailOn.Error);
    return Measure(image, cancellationToken);
  }

  public static double Measure(Image source, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(source);
    var (gray, width, height) = Luma(source, cancellationToken);
    var (targetWidth, targetHeight) = TargetSize(width, height);
    var sized = Resample(gray, width, height, targetWidth, targetHeight);
    cancellationToken.ThrowIfCancellationRequested();
    return LaplacianVariance(sized, targetWidth, targetHeight);
  }

  /// <summary>The variance of −4 × centre + up + down + left + right over the interior pixels.</summary>
  public static double LaplacianVariance(ReadOnlySpan<byte> gray, int width, int height)
  {
    if (width < 0 || height < 0 || gray.Length != width * height)
    {
      throw new ArgumentException("The grayscale buffer must hold width × height bytes.");
    }

    if (width < 3 || height < 3)
    {
      return 0d;
    }

    var count = (long)(width - 2) * (height - 2);
    var sum = 0d;
    var squares = 0d;
    for (var y = 1; y < height - 1; y++)
    {
      var row = y * width;
      for (var x = 1; x < width - 1; x++)
      {
        var index = row + x;
        double laplacian = (-4 * gray[index]) + gray[index - width] + gray[index + width] + gray[index - 1] + gray[index + 1];
        sum += laplacian;
        squares += laplacian * laplacian;
      }
    }

    var mean = sum / count;
    return Math.Max(0d, (squares / count) - (mean * mean));
  }

  /// <summary>The size of the copy: 256 px on the long side, the short side rounded half to even.</summary>
  public static (int Width, int Height) TargetSize(int width, int height)
  {
    if (width <= 0 || height <= 0)
    {
      throw new ArgumentException("The image has no pixels.");
    }

    return width >= height
            ? (LongSide, Math.Max(1, (int)Math.Round(LongSide * (double)height / width, MidpointRounding.ToEven)))
            : (Math.Max(1, (int)Math.Round(LongSide * (double)width / height, MidpointRounding.ToEven)), LongSide);
  }

  /// <summary>
  /// Resamples an 8-bit grayscale image with the separable cubic convolution: horizontal pass first,
  /// rounded to 8 bits, then the vertical pass. A dimension that keeps its size is not filtered.
  /// </summary>
  public static byte[] Resample(byte[] gray, int width, int height, int targetWidth, int targetHeight)
  {
    ArgumentNullException.ThrowIfNull(gray);
    if (width <= 0 || height <= 0 || gray.Length != width * height || targetWidth <= 0 || targetHeight <= 0)
    {
      throw new ArgumentException("The grayscale buffer must hold width × height bytes and the target must have pixels.");
    }

    var current = gray;
    if (targetWidth != width)
    {
      var (bounds, weights, stride) = Coefficients(width, targetWidth);
      var next = new byte[targetWidth * height];
      for (var y = 0; y < height; y++)
      {
        var row = y * width;
        for (var x = 0; x < targetWidth; x++)
        {
          var (first, count) = bounds[x];
          var sum = 1L << (PrecisionBits - 1);
          for (var tap = 0; tap < count; tap++)
          {
            sum += current[row + first + tap] * (long)weights[(x * stride) + tap];
          }

          next[(y * targetWidth) + x] = Clip8(sum);
        }
      }

      current = next;
      width = targetWidth;
    }

    if (targetHeight != height)
    {
      var (bounds, weights, stride) = Coefficients(height, targetHeight);
      var next = new byte[width * targetHeight];
      for (var y = 0; y < targetHeight; y++)
      {
        var (first, count) = bounds[y];
        for (var x = 0; x < width; x++)
        {
          var sum = 1L << (PrecisionBits - 1);
          for (var tap = 0; tap < count; tap++)
          {
            sum += current[((first + tap) * width) + x] * (long)weights[(y * stride) + tap];
          }

          next[(y * width) + x] = Clip8(sum);
        }
      }

      current = next;
    }

    return current;
  }

  private static byte Clip8(long sum) => (byte)Math.Clamp(sum >> PrecisionBits, 0, 255);

  /// <summary>
  /// The taps of every output pixel: the input span under the kernel centred at the output pixel's
  /// centre, the kernel widened by the reduction factor, the weights normalised to sum to 1 and held
  /// in fixed point.
  /// </summary>
  private static ((int First, int Count)[] Bounds, int[] Weights, int Stride) Coefficients(int inputSize, int outputSize)
  {
    var scale = inputSize / (double)outputSize;
    var filterScale = Math.Max(scale, 1d);
    var support = CubicSupport * filterScale;
    var stride = ((int)Math.Ceiling(support) * 2) + 1;
    var bounds = new (int, int)[outputSize];
    var weights = new int[outputSize * stride];
    var kernel = new double[stride];
    for (var output = 0; output < outputSize; output++)
    {
      var center = (output + 0.5) * scale;
      var first = Math.Max((int)(center - support + 0.5), 0);
      var count = Math.Min((int)(center + support + 0.5), inputSize) - first;
      var total = 0d;
      for (var tap = 0; tap < count; tap++)
      {
        kernel[tap] = Cubic((tap + first - center + 0.5) / filterScale);
        total += kernel[tap];
      }

      for (var tap = 0; tap < count; tap++)
      {
        var weight = total != 0 ? kernel[tap] / total : kernel[tap];
        weights[(output * stride) + tap] = (int)(weight < 0
                ? Math.Truncate(-0.5 + (weight * (1 << PrecisionBits)))
                : Math.Truncate(0.5 + (weight * (1 << PrecisionBits))));
      }

      bounds[output] = (first, count);
    }

    return (bounds, weights, stride);
  }

  private static double Cubic(double x)
  {
    x = Math.Abs(x);
    if (x < 1)
    {
      return ((((CubicA + 2) * x) - (CubicA + 3)) * x * x) + 1;
    }

    return x < 2 ? (((((x - 5) * x) + 8) * x) - 4) * CubicA : 0;
  }

  /// <summary>The image as 8-bit luma: alpha flattened on white, then (19595 R + 38470 G + 7471 B + 2^15) ÷ 2^16.</summary>
  private static (byte[] Gray, int Width, int Height) Luma(Image source, CancellationToken cancellationToken)
  {
    if (source.Width <= 0 || source.Height <= 0)
    {
      throw new ArgumentException("The image has no pixels.", nameof(source));
    }

    // Deeper samples go to 8 bits first, so the white background is 255 whatever the source format.
    using var eightBit = source.Format == Enums.BandFormat.Uchar
            ? source.Copy()
            : source.Colourspace(source.Bands >= 3 ? Enums.Interpretation.Srgb : Enums.Interpretation.Bw);
    using var visual = eightBit.HasAlpha() ? eightBit.Flatten(background: [255d, 255d, 255d]) : eightBit.Copy();
    using var device = visual.Format == Enums.BandFormat.Uchar
            && visual.Interpretation is Enums.Interpretation.Srgb or Enums.Interpretation.Bw or Enums.Interpretation.Multiband
            && visual.Bands is 1 or 3
            ? visual.Copy()
            : ToEightBit(visual);
    device.SetProgress(progress: null, cancellationToken);
    var pixels = device.WriteToMemory<byte>();
    cancellationToken.ThrowIfCancellationRequested();
    var width = device.Width;
    var height = device.Height;
    var bands = device.Bands;
    if (pixels.Length != width * height * bands || bands is not (1 or 3))
    {
      throw new InvalidOperationException($"libvips returned {pixels.Length} bytes in {bands} bands for a {width}×{height} image.");
    }

    if (bands == 1)
    {
      return (pixels, width, height);
    }

    var luma = new byte[width * height];
    for (var index = 0; index < luma.Length; index++)
    {
      var pixel = index * 3;
      luma[index] = (byte)(((pixels[pixel] * 19595) + (pixels[pixel + 1] * 38470) + (pixels[pixel + 2] * 7471) + 0x8000) >> 16);
    }

    return (luma, width, height);
  }

  private static Image ToEightBit(Image visual)
  {
    using var converted = visual.Colourspace(visual.Bands == 1 ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
    return converted.Cast(Enums.BandFormat.Uchar);
  }
}
