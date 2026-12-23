using System.Numerics.Tensors;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The translation between two pictures of one size by phase correlation, as OpenCV's phaseCorrelate
/// computes it (no window): both are padded with zeros to FFT-friendly sizes, the normalised cross-power
/// spectrum is transformed back, the peak is found after OpenCV's quadrant swap, and a 5 × 5 weighted
/// centroid around it gives the shift to a fraction of a pixel. The two real pictures share one complex
/// transform. Each thread keeps its own buffers, so a sweep's workers allocate nothing per pair.
/// </summary>
internal static class PhaseCorrelation
{
  private const float SpectrumEpsilon = 1.1920929e-7f;

  [ThreadStatic]
  private static float[]? bufferReal;

  [ThreadStatic]
  private static float[]? bufferImaginary;

  [ThreadStatic]
  private static float[]? bufferWorkReal;

  [ThreadStatic]
  private static float[]? bufferWorkImaginary;

  /// <summary>
  /// The shift (dx, dy) such that <paramref name="second"/> holds <paramref name="first"/> moved by (dx, dy):
  /// second(x, y) ≈ first(x - dx, y - dy).
  /// </summary>
  public static (double Dx, double Dy) Shift(float[] first, float[] second, int width, int height)
  {
    var rows = MixedRadixFft.OptimalLength(height);
    var columns = MixedRadixFft.OptimalLength(width);
    var count = rows * columns;
    var real = Buffer(ref bufferReal, count);
    var imaginary = Buffer(ref bufferImaginary, count);
    var workReal = Buffer(ref bufferWorkReal, count);
    var workImaginary = Buffer(ref bufferWorkImaginary, count);
    Array.Clear(real, 0, count);
    Array.Clear(imaginary, 0, count);
    for (var y = 0; y < height; y++)
    {
      Array.Copy(first, y * width, real, y * columns, width);
      Array.Copy(second, y * width, imaginary, y * columns, width);
    }

    // Columns, then rows through a transposed copy: the spectrum is left transposed, [kx × rows + ky].
    MixedRadixFft.Transform(real, imaginary, rows, columns, inverse: false, workReal, workImaginary);
    Transpose(real, workReal, rows, columns);
    Transpose(imaginary, workImaginary, rows, columns);
    MixedRadixFft.Transform(workReal, workImaginary, columns, rows, inverse: false, real, imaginary);

    // Z = F(first) + i F(second); F(first)[k] = (Z[k] + conj Z[-k]) / 2 and F(second)[k] = (Z[k] - conj Z[-k]) / 2i.
    // The cross-power spectrum F(first) × conj F(second), normalised to unit length.
    for (var kx = 0; kx < columns; kx++)
    {
      var row = kx * rows;
      var mirrorRow = (kx == 0 ? 0 : columns - kx) * rows;
      for (var ky = 0; ky < rows; ky++)
      {
        var index = row + ky;
        var mirror = mirrorRow + (ky == 0 ? 0 : rows - ky);
        var zr = workReal[index];
        var zi = workImaginary[index];
        var mr = workReal[mirror];
        var mi = workImaginary[mirror];
        var ar = (zr + mr) * 0.5f;
        var ai = (zi - mi) * 0.5f;
        var br = (zi + mi) * 0.5f;
        var bi = (mr - zr) * 0.5f;
        var pr = (ar * br) + (ai * bi);
        var pi = (ai * br) - (ar * bi);
        var magnitude = MathF.Sqrt((pr * pr) + (pi * pi));
        var scale = magnitude / ((magnitude * magnitude) + SpectrumEpsilon);
        real[index] = pr * scale;
        imaginary[index] = pi * scale;
      }
    }

    MixedRadixFft.Transform(real, imaginary, columns, rows, inverse: true, workReal, workImaginary);
    Transpose(real, workReal, columns, rows);
    Transpose(imaginary, workImaginary, columns, rows);
    MixedRadixFft.Transform(workReal, workImaginary, rows, columns, inverse: true, real, imaginary);

    // The peak of the surface after OpenCV's quadrant swap: the first maximum in the swapped row order. The largest
    // value is found in the surface as it lies; only positions holding it are placed in swapped order.
    var surface = new SwappedSurface(workReal, rows, columns);
    var peakValue = TensorPrimitives.Max(workReal.AsSpan(0, count));
    var (peakX, peakY) = (int.MaxValue, int.MaxValue);
    for (var index = workReal.AsSpan(0, count).IndexOf(peakValue); index >= 0;)
    {
      var (x, y) = surface.SwappedPosition(index % columns, index / columns);
      if (y < peakY || (y == peakY && x < peakX))
      {
        (peakX, peakY) = (x, y);
      }

      var next = workReal.AsSpan(index + 1, count - index - 1).IndexOf(peakValue);
      index = next < 0 ? -1 : index + 1 + next;
    }

    var (cx, cy) = WeightedCentroid(surface, peakX, peakY);
    return ((columns / 2.0) - cx, (rows / 2.0) - cy);
  }

  private static float[] Buffer(ref float[]? buffer, int count)
  {
    if (buffer is null || buffer.Length < count)
    {
      buffer = new float[count];
    }

    return buffer;
  }

  private static void Transpose(float[] source, float[] target, int rows, int columns)
  {
    const int Tile = 32;
    for (var rowStart = 0; rowStart < rows; rowStart += Tile)
    {
      for (var columnStart = 0; columnStart < columns; columnStart += Tile)
      {
        var rowEnd = Math.Min(rows, rowStart + Tile);
        var columnEnd = Math.Min(columns, columnStart + Tile);
        for (var row = rowStart; row < rowEnd; row++)
        {
          for (var column = columnStart; column < columnEnd; column++)
          {
            target[(column * rows) + row] = source[(row * columns) + column];
          }
        }
      }
    }
  }

  private static (double X, double Y) WeightedCentroid(SwappedSurface surface, int peakX, int peakY)
  {
    var minY = Math.Max(0, peakY - 2);
    var maxY = Math.Min(surface.Rows - 1, peakY + 2);
    var minX = Math.Max(0, peakX - 2);
    var maxX = Math.Min(surface.Columns - 1, peakX + 2);
    double sumX = 0;
    double sumY = 0;
    double sum = 0;
    for (var y = minY; y <= maxY; y++)
    {
      for (var x = minX; x <= maxX; x++)
      {
        double value = surface[x, y];
        sumX += x * value;
        sumY += y * value;
        sum += value;
      }
    }

    sum += double.Epsilon;
    return (sumX / sum, sumY / sum);
  }

  /// <summary>
  /// OpenCV's fftShift, read in place: the four quadrants of size ⌊cols/2⌋ × ⌊rows/2⌋ trade places diagonally;
  /// with an odd side its last row or column stays where it is.
  /// </summary>
  private readonly struct SwappedSurface
  {
    private readonly float[] values;
    private readonly int middleX;
    private readonly int middleY;

    public SwappedSurface(float[] values, int rows, int columns)
    {
      this.values = values;
      Rows = rows;
      Columns = columns;
      middleX = columns >> 1;
      middleY = rows >> 1;
    }

    public int Rows { get; }

    public int Columns { get; }

    public float this[int x, int y]
    {
      get
      {
        var sourceX = x >= 2 * middleX ? x : x < middleX ? x + middleX : x - middleX;
        var sourceY = y >= 2 * middleY ? y : y < middleY ? y + middleY : y - middleY;
        return values[(sourceY * Columns) + sourceX];
      }
    }

    /// <summary>Where a value of the surface as it lies ends up after the swap; the swap is its own inverse.</summary>
    public (int X, int Y) SwappedPosition(int x, int y) =>
            (x >= 2 * middleX ? x : x < middleX ? x + middleX : x - middleX,
             y >= 2 * middleY ? y : y < middleY ? y + middleY : y - middleY);
  }
}
