namespace Minnex.Photos.Sidecar;

public sealed record PerceptualPixelInputs(
        byte[] DhashPixels,
        byte[] PhashPixels);

public sealed record PerceptualHashValues(long Dhash, long Phash);

/// <summary>
/// Computes platform-stable visual hashes from normalized 8-bit grayscale pixels.
/// Bits are emitted most-significant first, the order the stored SQLite integers keep.
/// </summary>
public static class PerceptualHash
{
  public const int DhashWidth = 9;
  public const int DhashHeight = 8;
  public const int PhashSize = 32;
  private const int LowFrequencySize = 8;
  private const long DctBasisScale = 1_000_000;
  private static readonly long[][] DctBasis = CreateDctBasis();

  public static PerceptualHashValues Compute(PerceptualPixelInputs inputs)
  {
    ArgumentNullException.ThrowIfNull(inputs);
    return new PerceptualHashValues(ComputeDhash(inputs.DhashPixels), ComputePhash(inputs.PhashPixels));
  }

  public static long ComputeDhash(ReadOnlySpan<byte> pixels)
  {
    if (pixels.Length != DhashWidth * DhashHeight)
    {
      throw new ArgumentException($"dHash requires exactly {DhashWidth * DhashHeight} grayscale pixels.", nameof(pixels));
    }

    ulong bits = 0;
    for (var row = 0; row < DhashHeight; row++)
    {
      for (var column = 0; column < DhashWidth - 1; column++)
      {
        var bitIndex = (row * (DhashWidth - 1)) + column;
        if (pixels[(row * DhashWidth) + column] > pixels[(row * DhashWidth) + column + 1])
        {
          bits |= 1UL << (63 - bitIndex);
        }
      }
    }

    return unchecked((long)bits);
  }

  public static long ComputePhash(ReadOnlySpan<byte> pixels)
  {
    if (pixels.Length != PhashSize * PhashSize)
    {
      throw new ArgumentException($"pHash requires exactly {PhashSize * PhashSize} grayscale pixels.", nameof(pixels));
    }

    if (pixels.IndexOfAnyExcept(pixels[0]) < 0)
    {
      return unchecked((long)0x8000000000000000UL);
    }

    var coefficients = new long[LowFrequencySize * LowFrequencySize];
    var coefficientIndex = 0;
    for (var v = 0; v < LowFrequencySize; v++)
    {
      for (var u = 0; u < LowFrequencySize; u++)
      {
        coefficients[coefficientIndex++] = DctCoefficient(pixels, u, v);
      }
    }

    var thresholdValues = coefficients.AsSpan(1).ToArray();
    Array.Sort(thresholdValues);
    var middle = thresholdValues.Length / 2;
    var threshold = thresholdValues.Length % 2 == 0
            ? AverageWithoutOverflow(thresholdValues[middle - 1], thresholdValues[middle])
            : thresholdValues[middle];

    ulong bits = 0;
    for (var index = 0; index < coefficients.Length; index++)
    {
      if (coefficients[index] > threshold)
      {
        bits |= 1UL << (63 - index);
      }
    }

    return unchecked((long)bits);
  }

  private static long DctCoefficient(ReadOnlySpan<byte> pixels, int u, int v)
  {
    long total = 0;
    for (var y = 0; y < PhashSize; y++)
    {
      for (var x = 0; x < PhashSize; x++)
      {
        total = checked(total + (pixels[(y * PhashSize) + x] * DctBasis[u][x] * DctBasis[v][y]));
      }
    }

    return total;
  }

  private static long[][] CreateDctBasis()
  {
    var values = new long[LowFrequencySize][];
    for (var frequency = 0; frequency < LowFrequencySize; frequency++)
    {
      values[frequency] = new long[PhashSize];
      for (var position = 0; position < PhashSize; position++)
      {
        var normalization = frequency == 0 ? 1d / Math.Sqrt(2d) : 1d;
        var basis = normalization * Math.Cos(((2 * position + 1) * frequency * Math.PI) / (2 * PhashSize));
        values[frequency][position] = checked((long)Math.Round(
                basis * DctBasisScale,
                MidpointRounding.AwayFromZero));
      }
    }

    return values;
  }

  private static long AverageWithoutOverflow(long left, long right) =>
          (left / 2) + (right / 2) + (((left % 2) + (right % 2)) / 2);
}
