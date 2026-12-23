using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// An upright grayscale picture for the same-shot score, at most <see cref="SameShotScore.PictureLongSide"/>
/// pixels on its long side. A larger picture is shrunk by area averaging when it is made.
/// </summary>
public sealed class SameShotPicture
{
  private SameShotPicture(int width, int height, byte[] pixels)
  {
    Width = width;
    Height = height;
    Pixels = pixels;
  }

  public int Width { get; }

  public int Height { get; }

  /// <summary>Row-major 8-bit gray values.</summary>
  public byte[] Pixels { get; }

  /// <summary>
  /// A picture from 8-bit gray values; one larger than 768 pixels on its long side is shrunk to 768 (sides
  /// rounded half to even) by area averaging.
  /// </summary>
  public static SameShotPicture FromGray(int width, int height, ReadOnlySpan<byte> pixels)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
    ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
    if (pixels.Length != width * height)
    {
      throw new ArgumentException("A picture must hold width × height pixels.", nameof(pixels));
    }

    var scale = SameShotScore.PictureLongSide / (double)Math.Max(width, height);
    if (scale >= 1)
    {
      return new SameShotPicture(width, height, pixels.ToArray());
    }

    var targetWidth = Math.Max(1, (int)Math.Round(width * scale, MidpointRounding.ToEven));
    var targetHeight = Math.Max(1, (int)Math.Round(height * scale, MidpointRounding.ToEven));
    return new SameShotPicture(targetWidth, targetHeight, GrayResize.Resize(pixels, width, height, targetWidth, targetHeight));
  }

  /// <summary>
  /// Reads an image file (a stored thumbnail tier): turned upright by its orientation tag, flattened on white,
  /// converted to gray as 0.299 R + 0.587 G + 0.114 B, and shrunk to at most 768 pixels.
  /// </summary>
  public static SameShotPicture Load(string path)
  {
    LibvipsRuntime.EnsureConfigured();
    using var source = LibvipsRuntime.Open(path, Enums.Access.Sequential);
    return FromImage(source);
  }

  /// <summary>
  /// Reads a file as <see cref="Load"/> does, or returns null when it is missing, unreadable or refused by the decoder:
  /// a pair with a picture that cannot be read has no same-shot score.
  /// </summary>
  public static SameShotPicture? TryLoad(string path)
  {
    try
    {
      return Load(path);
    }
    catch (Exception exception) when (exception is VipsException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  /// <summary>Reads encoded image bytes the way <see cref="Load"/> reads a file.</summary>
  public static SameShotPicture Decode(byte[] encoded)
  {
    LibvipsRuntime.EnsureConfigured();
    using var source = Image.NewFromBuffer(encoded, access: Enums.Access.Sequential);
    return FromImage(source);
  }

  internal static SameShotPicture FromImage(Image source)
  {
    using var upright = source.Autorot();
    using var flat = upright.HasAlpha() ? upright.Flatten(background: new[] { 255d, 255d, 255d }) : upright.Copy();
    using var srgb = flat.Interpretation is Enums.Interpretation.Srgb or Enums.Interpretation.Bw
            ? flat.Copy()
            : flat.Colourspace(flat.Bands >= 3 ? Enums.Interpretation.Srgb : Enums.Interpretation.Bw);
    using var bytes = srgb.Format == Enums.BandFormat.Uchar ? srgb.Copy() : srgb.Cast(Enums.BandFormat.Uchar);
    var data = bytes.WriteToMemory<byte>();
    var width = bytes.Width;
    var height = bytes.Height;
    var bands = bytes.Bands;
    var gray = new byte[width * height];
    if (bands >= 3)
    {
      for (var index = 0; index < gray.Length; index++)
      {
        var offset = index * bands;
        // OpenCV's integer luma weights (0.299, 0.587, 0.114 in 14-bit fixed point).
        gray[index] = (byte)(((data[offset] * 4899) + (data[offset + 1] * 9617) + (data[offset + 2] * 1868) + 8192) >> 14);
      }
    }
    else
    {
      for (var index = 0; index < gray.Length; index++)
      {
        gray[index] = data[index * bands];
      }
    }

    return FromGray(width, height, gray);
  }
}

/// <summary>
/// The same-shot score of two pictures, from -1 to 1, or no score when the pictures cannot be compared (no turn
/// with a matching shape, too few blocks with detail). <see cref="QuarterTurns"/> is how far the second picture
/// was turned counterclockwise for the best match.
/// </summary>
public readonly record struct SameShotResult(double? Score, int QuarterTurns)
{
  public bool IsSameShot => Score >= SameShotScore.Threshold;
}

/// <summary>
/// Whether two pictures are the same shot, from their pixels: a copy matches everywhere once size, compression,
/// tone and a turn are allowed for; another frame of the same moment differs somewhere (a face, a hand, a wave).
/// Both pictures are brought to the smaller one's width (at most 384 pixels), the second turned each way whose
/// shape is within 3% of the first; a small shift (under 6% of each side) found by phase correlation is taken
/// out; the pictures are compared block by block on a grid of 3 × 3 to 8 × 8, leaving out flat blocks, and the
/// score is the second-worst block's normalised cross-correlation. The best turn counts.
/// The crop match (a picture that is a crop of the other) needs a feature matcher and is not part of this score:
/// a crop scores low here unless it keeps nearly the whole picture.
/// </summary>
public static class SameShotScore
{
  /// <summary>The version of the algorithm and its input size; stored with every score.</summary>
  public const int Version = 1;
  public const int PictureLongSide = 768;
  public const int CompareWidth = 384;
  public const double Threshold = 0.85;
  public const double AspectTolerance = 0.03;
  public const double ShiftLimit = 0.06;
  public const double FlatDeviation = 3;
  public const int MinimumBlocks = 6;

  public static SameShotResult Compute(SameShotPicture first, SameShotPicture second)
  {
    ArgumentNullException.ThrowIfNull(first);
    ArgumentNullException.ThrowIfNull(second);
    double? best = null;
    var bestTurn = 0;
    var firstAspect = first.Width / (double)first.Height;
    var resizedFirst = new Dictionary<(int, int), float[]>();
    var resizedSecond = new Dictionary<(int, int), byte[]>();
    for (var turn = 0; turn < 4; turn++)
    {
      var turnedWidth = turn % 2 == 0 ? second.Width : second.Height;
      var turnedHeight = turn % 2 == 0 ? second.Height : second.Width;
      var secondAspect = turnedWidth / (double)turnedHeight;
      if (Math.Abs(firstAspect - secondAspect) / Math.Max(firstAspect, secondAspect) > AspectTolerance)
      {
        continue;
      }

      var width = Math.Min(Math.Min(first.Width, turnedWidth), CompareWidth);
      var height = (int)Math.Round(width / firstAspect, MidpointRounding.ToEven);
      if (width < 3 || height < 3)
      {
        continue;
      }

      if (!resizedFirst.TryGetValue((width, height), out var a))
      {
        a = ToFloat(GrayResize.Resize(first.Pixels, first.Width, first.Height, width, height));
        resizedFirst[(width, height)] = a;
      }

      // Resizing and turning commute for area weights, so the second picture is resized once per shape.
      var unturnedSize = turn % 2 == 0 ? (width, height) : (height, width);
      if (!resizedSecond.TryGetValue(unturnedSize, out var unturned))
      {
        unturned = GrayResize.Resize(second.Pixels, second.Width, second.Height, unturnedSize.Item1, unturnedSize.Item2);
        resizedSecond[unturnedSize] = unturned;
      }

      var b = ToFloat(GrayResize.Turn(unturned, unturnedSize.Item1, unturnedSize.Item2, turn));
      var (dx, dy) = PhaseCorrelation.Shift(a, b, width, height);
      if (Math.Abs(dx) < width * ShiftLimit && Math.Abs(dy) < height * ShiftLimit)
      {
        b = Translate(b, width, height, dx, dy);
      }

      var score = Blocks(a, b, width, height);
      if (score is not null && (best is null || score > best))
      {
        best = score;
        bestTurn = turn;
      }
    }

    return new SameShotResult(best, best is null ? 0 : bestTurn);
  }

  /// <summary>
  /// The second-worst normalised cross-correlation over a g × g grid, g = min(8, max(3, shorter side ÷ 16)); blocks
  /// where either picture is flat (standard deviation under 3) are left out; no score with fewer than 6 blocks.
  /// </summary>
  internal static double? Blocks(float[] first, float[] second, int width, int height)
  {
    var grid = Math.Max(3, Math.Min(8, Math.Min(height, width) / 16));
    var scores = new List<double>(grid * grid);
    for (var gy = 0; gy < grid; gy++)
    {
      var top = gy * height / grid;
      var bottom = (gy + 1) * height / grid;
      for (var gx = 0; gx < grid; gx++)
      {
        var left = gx * width / grid;
        var right = (gx + 1) * width / grid;
        var count = (bottom - top) * (right - left);
        if (count == 0)
        {
          continue;
        }

        double sumA = 0;
        double sumB = 0;
        for (var y = top; y < bottom; y++)
        {
          for (var x = left; x < right; x++)
          {
            sumA += first[(y * width) + x];
            sumB += second[(y * width) + x];
          }
        }

        var meanA = sumA / count;
        var meanB = sumB / count;
        double aa = 0;
        double bb = 0;
        double ab = 0;
        for (var y = top; y < bottom; y++)
        {
          for (var x = left; x < right; x++)
          {
            var da = first[(y * width) + x] - meanA;
            var db = second[(y * width) + x] - meanB;
            aa += da * da;
            bb += db * db;
            ab += da * db;
          }
        }

        if (Math.Sqrt(aa / count) < FlatDeviation || Math.Sqrt(bb / count) < FlatDeviation)
        {
          continue;
        }

        scores.Add(ab / Math.Sqrt(aa * bb));
      }
    }

    if (scores.Count < MinimumBlocks)
    {
      return null;
    }

    scores.Sort();
    return scores[1];
  }

  /// <summary>
  /// Moves a picture back by (dx, dy): out(x, y) = in(x + dx, y + dy), bilinear, with source positions quantized to
  /// 1/32 pixel and the border mirrored with its edge pixel repeated (OpenCV warpAffine, INTER_LINEAR, BORDER_REFLECT).
  /// </summary>
  internal static float[] Translate(float[] source, int width, int height, double dx, double dy)
  {
    var result = new float[source.Length];
    var offsetX = (long)Math.Round(dx * 1024, MidpointRounding.ToEven);
    var offsetY = (long)Math.Round(dy * 1024, MidpointRounding.ToEven);
    var columns0 = new int[width];
    var columns1 = new int[width];
    var columnWeights = new float[width];
    for (var x = 0; x < width; x++)
    {
      var fixedX = ((x * 1024L) + offsetX + 16) >> 5;
      var x0 = (int)(fixedX >> 5);
      columns0[x] = Reflect(x0, width);
      columns1[x] = Reflect(x0 + 1, width);
      columnWeights[x] = (fixedX & 31) / 32f;
    }

    for (var y = 0; y < height; y++)
    {
      var fixedY = ((y * 1024L) + offsetY + 16) >> 5;
      var y0 = (int)(fixedY >> 5);
      var fy = (fixedY & 31) / 32f;
      var row0 = Reflect(y0, height) * width;
      var row1 = Reflect(y0 + 1, height) * width;
      var output = y * width;
      for (var x = 0; x < width; x++)
      {
        var fx = columnWeights[x];
        var top = (source[row0 + columns0[x]] * (1 - fx)) + (source[row0 + columns1[x]] * fx);
        var bottom = (source[row1 + columns0[x]] * (1 - fx)) + (source[row1 + columns1[x]] * fx);
        result[output + x] = (top * (1 - fy)) + (bottom * fy);
      }
    }

    return result;
  }

  private static int Reflect(int position, int length)
  {
    if (length == 1)
    {
      return 0;
    }

    while (position < 0 || position >= length)
    {
      position = position < 0 ? -position - 1 : (2 * length) - position - 1;
    }

    return position;
  }

  private static float[] ToFloat(byte[] values)
  {
    var result = new float[values.Length];
    for (var index = 0; index < values.Length; index++)
    {
      result[index] = values[index];
    }

    return result;
  }
}
