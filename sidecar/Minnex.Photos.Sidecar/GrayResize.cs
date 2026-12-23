namespace Minnex.Photos.Sidecar;

/// <summary>
/// 8-bit grayscale resizing with the weights of OpenCV's area interpolation, which the same-shot score's
/// thresholds were measured with. When both sides shrink, each output pixel is the average of the source
/// area it covers (by whole blocks, rounded half up, when both factors are whole numbers); when a side grows,
/// OpenCV's area mode uses two-tap weights that keep source pixels sharp.
/// </summary>
internal static class GrayResize
{
  public static byte[] Resize(ReadOnlySpan<byte> source, int width, int height, int targetWidth, int targetHeight)
  {
    if (width < 1 || height < 1 || targetWidth < 1 || targetHeight < 1)
    {
      throw new ArgumentOutOfRangeException(nameof(targetWidth), "Sizes must be positive.");
    }

    if (source.Length != width * height)
    {
      throw new ArgumentException("The source must hold width × height pixels.", nameof(source));
    }

    if (width == targetWidth && height == targetHeight)
    {
      return source.ToArray();
    }

    if (width >= targetWidth && height >= targetHeight)
    {
      return width % targetWidth == 0 && height % targetHeight == 0
              ? WholeBlocks(source, width, width / targetWidth, height / targetHeight, targetWidth, targetHeight)
              : Areas(source, width, height, targetWidth, targetHeight);
    }

    return AreaLinear(source, width, height, targetWidth, targetHeight);
  }

  /// <summary>Turns a picture <paramref name="quarterTurns"/> quarter turns counterclockwise.</summary>
  public static byte[] Turn(ReadOnlySpan<byte> source, int width, int height, int quarterTurns)
  {
    var turns = ((quarterTurns % 4) + 4) % 4;
    var result = new byte[source.Length];
    for (var y = 0; y < height; y++)
    {
      for (var x = 0; x < width; x++)
      {
        var value = source[(y * width) + x];
        switch (turns)
        {
          case 0:
            result[(y * width) + x] = value;
            break;
          case 1:
            // Counterclockwise: the source's right column becomes the top row.
            result[((width - 1 - x) * height) + y] = value;
            break;
          case 2:
            result[((height - 1 - y) * width) + (width - 1 - x)] = value;
            break;
          default:
            result[(x * height) + (height - 1 - y)] = value;
            break;
        }
      }
    }

    return result;
  }

  private static byte[] WholeBlocks(ReadOnlySpan<byte> source, int width, int blockWidth, int blockHeight, int targetWidth, int targetHeight)
  {
    var result = new byte[targetWidth * targetHeight];
    var sums = new int[targetWidth];
    var area = blockWidth * blockHeight;
    for (var ty = 0; ty < targetHeight; ty++)
    {
      Array.Clear(sums);
      for (var y = ty * blockHeight; y < (ty + 1) * blockHeight; y++)
      {
        var row = source.Slice(y * width, targetWidth * blockWidth);
        var column = 0;
        for (var tx = 0; tx < targetWidth; tx++)
        {
          var sum = 0;
          for (var step = 0; step < blockWidth; step++)
          {
            sum += row[column++];
          }

          sums[tx] += sum;
        }
      }

      for (var tx = 0; tx < targetWidth; tx++)
      {
        result[(ty * targetWidth) + tx] = (byte)((sums[tx] + (area / 2)) / area);
      }
    }

    return result;
  }

  /// <summary>Area averaging in two passes: each source row across, then the rows down.</summary>
  private static byte[] Areas(ReadOnlySpan<byte> source, int width, int height, int targetWidth, int targetHeight)
  {
    var columns = AreaWeights(width, targetWidth);
    var rows = AreaWeights(height, targetHeight);
    var across = new double[height * targetWidth];
    for (var y = 0; y < height; y++)
    {
      var sourceRow = source.Slice(y * width, width);
      var target = across.AsSpan(y * targetWidth, targetWidth);
      for (var tx = 0; tx < targetWidth; tx++)
      {
        double sum = 0;
        for (var tap = columns.Starts[tx]; tap < columns.Starts[tx + 1]; tap++)
        {
          sum += sourceRow[columns.Sources[tap]] * columns.Weights[tap];
        }

        target[tx] = sum;
      }
    }

    var result = new byte[targetWidth * targetHeight];
    var sums = new double[targetWidth];
    for (var ty = 0; ty < targetHeight; ty++)
    {
      Array.Clear(sums);
      for (var tap = rows.Starts[ty]; tap < rows.Starts[ty + 1]; tap++)
      {
        var weight = rows.Weights[tap];
        var line = across.AsSpan(rows.Sources[tap] * targetWidth, targetWidth);
        for (var tx = 0; tx < targetWidth; tx++)
        {
          sums[tx] += line[tx] * weight;
        }
      }

      for (var tx = 0; tx < targetWidth; tx++)
      {
        result[(ty * targetWidth) + tx] = (byte)Math.Clamp(Math.Round(sums[tx], MidpointRounding.ToEven), 0, 255);
      }
    }

    return result;
  }

  /// <summary>
  /// For each output position, the source positions it covers and their shares: the part of the first and last
  /// source pixel inside the output cell, and whole pixels between (OpenCV computeResizeAreaTab). Taps of output
  /// position t run from Starts[t] to Starts[t + 1].
  /// </summary>
  private static (int[] Starts, int[] Sources, double[] Weights) AreaWeights(int sourceSize, int targetSize)
  {
    var scale = (double)sourceSize / targetSize;
    var starts = new int[targetSize + 1];
    var sources = new List<int>();
    var weights = new List<double>();
    for (var target = 0; target < targetSize; target++)
    {
      starts[target] = sources.Count;
      var start = target * scale;
      var end = start + scale;
      var cell = Math.Min(scale, sourceSize - start);
      var first = (int)Math.Ceiling(start);
      var last = (int)Math.Floor(end);
      last = Math.Min(last, sourceSize - 1);
      first = Math.Min(first, last);
      if (first - start > 1e-3)
      {
        sources.Add(first - 1);
        weights.Add((first - start) / cell);
      }

      for (var source = first; source < last; source++)
      {
        sources.Add(source);
        weights.Add(1 / cell);
      }

      if (end - last > 1e-3)
      {
        sources.Add(last);
        weights.Add(Math.Min(Math.Min(end - last, 1), cell) / cell);
      }
    }

    starts[targetSize] = sources.Count;
    return (starts, sources.ToArray(), weights.ToArray());
  }

  private static byte[] AreaLinear(ReadOnlySpan<byte> source, int width, int height, int targetWidth, int targetHeight)
  {
    var (columns, columnWeights) = AreaLinearTaps(width, targetWidth);
    var (rows, rowWeights) = AreaLinearTaps(height, targetHeight);
    var result = new byte[targetWidth * targetHeight];
    for (var ty = 0; ty < targetHeight; ty++)
    {
      var y0 = rows[ty];
      var y1 = Math.Min(height - 1, y0 + 1);
      var fy = rowWeights[ty];
      for (var tx = 0; tx < targetWidth; tx++)
      {
        var x0 = columns[tx];
        var x1 = Math.Min(width - 1, x0 + 1);
        var fx = columnWeights[tx];
        var top = (source[(y0 * width) + x0] * (1 - fx)) + (source[(y0 * width) + x1] * fx);
        var bottom = (source[(y1 * width) + x0] * (1 - fx)) + (source[(y1 * width) + x1] * fx);
        result[(ty * targetWidth) + tx] = (byte)Math.Clamp(Math.Floor((top * (1 - fy)) + (bottom * fy) + 0.5), 0, 255);
      }
    }

    return result;
  }

  /// <summary>The two-tap weights of OpenCV's area mode when a side grows: a source pixel and the share of the next.</summary>
  private static (int[] Taps, double[] Weights) AreaLinearTaps(int sourceSize, int targetSize)
  {
    var inverseScale = (double)targetSize / sourceSize;
    var scale = 1 / inverseScale;
    var taps = new int[targetSize];
    var weights = new double[targetSize];
    for (var target = 0; target < targetSize; target++)
    {
      var tap = (int)Math.Floor(target * scale);
      var weight = (target + 1) - ((tap + 1) * inverseScale);
      weight = weight <= 0 ? 0 : weight - Math.Floor(weight);
      if (tap < 0)
      {
        tap = 0;
        weight = 0;
      }

      if (tap >= sourceSize - 1)
      {
        tap = sourceSize - 1;
        weight = 0;
      }

      taps[target] = tap;
      weights[target] = weight;
    }

    return (taps, weights);
  }
}
