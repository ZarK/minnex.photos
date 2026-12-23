using System.Numerics.Tensors;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The vector arithmetic of the image readings. Image embeddings are stored L2-normalised and
/// quantised to signed bytes (<c>clip(round(v × 127), −127, 127)</c>); every reading dequantises and
/// normalises them again, so a reading depends only on the stored bytes.
/// </summary>
public static class ImageEmbeddingMath
{
  public static sbyte[] Quantize(ReadOnlySpan<float> normalized)
  {
    var quantized = new sbyte[normalized.Length];
    for (var index = 0; index < normalized.Length; index++)
    {
      var scaled = MathF.Round(normalized[index] * 127f, MidpointRounding.ToEven);
      quantized[index] = (sbyte)Math.Clamp(scaled, -127f, 127f);
    }

    return quantized;
  }

  /// <summary>The unit vector of a stored embedding.</summary>
  public static float[] Dequantize(ReadOnlySpan<sbyte> quantized)
  {
    if (quantized.IsEmpty)
    {
      throw new ArgumentException("An image embedding must have at least one dimension.", nameof(quantized));
    }

    var vector = new float[quantized.Length];
    for (var index = 0; index < quantized.Length; index++)
    {
      vector[index] = quantized[index];
    }

    NormalizeInPlace(vector);
    return vector;
  }

  public static void NormalizeInPlace(Span<float> vector)
  {
    var norm = TensorPrimitives.Norm((ReadOnlySpan<float>)vector);
    if (!(norm > 0f) || !float.IsFinite(norm))
    {
      throw new ArgumentException("A zero or non-finite vector has no direction.", nameof(vector));
    }

    TensorPrimitives.Divide((ReadOnlySpan<float>)vector, norm, vector);
  }

  public static float[] Normalized(ReadOnlySpan<float> vector)
  {
    var copy = vector.ToArray();
    NormalizeInPlace(copy);
    return copy;
  }

  /// <summary>The normalised mean of unit vectors: a concept or label vector from its prompts.</summary>
  public static float[] NormalizedMean(IReadOnlyList<float[]> vectors)
  {
    if (vectors.Count == 0)
    {
      throw new ArgumentException("A mean needs at least one vector.", nameof(vectors));
    }

    var sum = new float[vectors[0].Length];
    foreach (var vector in vectors)
    {
      if (vector.Length != sum.Length)
      {
        throw new ArgumentException("Vectors of one mean must share their dimension.", nameof(vectors));
      }

      TensorPrimitives.Add(sum, vector, sum);
    }

    TensorPrimitives.Divide(sum, vectors.Count, sum);
    NormalizeInPlace(sum);
    return sum;
  }

  public static float Dot(ReadOnlySpan<float> left, ReadOnlySpan<float> right) => TensorPrimitives.Dot(left, right);

  /// <summary>The model's match probability of a text for an image: sigmoid(scale × cos + bias).</summary>
  public static double MatchProbability(double cosine, ImageTextModel model) => Sigmoid((model.LogitScale * cosine) + model.LogitBias);

  public static double Sigmoid(double value) => 1d / (1d + Math.Exp(-value));

  /// <summary>Softmax of <paramref name="scale"/> × each cosine, with no bias.</summary>
  public static double[] ScaledSoftmax(ReadOnlySpan<float> cosines, double scale)
  {
    var shares = new double[cosines.Length];
    var max = double.NegativeInfinity;
    for (var index = 0; index < cosines.Length; index++)
    {
      shares[index] = scale * cosines[index];
      max = Math.Max(max, shares[index]);
    }

    var total = 0d;
    for (var index = 0; index < shares.Length; index++)
    {
      shares[index] = Math.Exp(shares[index] - max);
      total += shares[index];
    }

    for (var index = 0; index < shares.Length; index++)
    {
      shares[index] /= total;
    }

    return shares;
  }

  /// <summary>
  /// The cosine of one image with every row of a row-major matrix of unit vectors.
  /// </summary>
  public static void Cosines(ReadOnlySpan<float> image, VectorMatrix matrix, Span<float> destination)
  {
    if (image.Length != matrix.Dimension || destination.Length < matrix.Rows)
    {
      throw new ArgumentException("The image dimension must match the matrix and the destination must hold one cosine per row.");
    }

    for (var row = 0; row < matrix.Rows; row++)
    {
      destination[row] = TensorPrimitives.Dot(image, matrix.Row(row));
    }
  }

  /// <summary>
  /// The cosines of several images with every row of a matrix, into
  /// <c>destination[image × matrix.Rows + row]</c>. The rows are visited in blocks that stay in the
  /// processor cache while every image passes over them, so a large matrix such as the tag labels
  /// is read from memory once per batch instead of once per image.
  /// </summary>
  public static void Cosines(IReadOnlyList<float[]> images, VectorMatrix matrix, Span<float> destination)
  {
    const int RowBlock = 128;
    if (destination.Length < checked(images.Count * matrix.Rows))
    {
      throw new ArgumentException("The destination must hold one cosine per image and row.", nameof(destination));
    }

    foreach (var image in images)
    {
      if (image.Length != matrix.Dimension)
      {
        throw new ArgumentException("Every image must have the dimension of the matrix.", nameof(images));
      }
    }

    for (var start = 0; start < matrix.Rows; start += RowBlock)
    {
      var end = Math.Min(matrix.Rows, start + RowBlock);
      for (var imageIndex = 0; imageIndex < images.Count; imageIndex++)
      {
        var image = images[imageIndex];
        var offset = imageIndex * matrix.Rows;
        for (var row = start; row < end; row++)
        {
          destination[offset + row] = TensorPrimitives.Dot(image, matrix.Row(row));
        }
      }
    }
  }

  /// <summary>The largest cosine of one image with the rows of a matrix.</summary>
  public static float MaxCosine(ReadOnlySpan<float> image, VectorMatrix matrix)
  {
    var best = float.NegativeInfinity;
    for (var row = 0; row < matrix.Rows; row++)
    {
      best = MathF.Max(best, TensorPrimitives.Dot(image, matrix.Row(row)));
    }

    return best;
  }
}

/// <summary>Unit vectors stored row after row in one array.</summary>
public sealed class VectorMatrix
{
  public VectorMatrix(float[] values, int rows, int dimension)
  {
    ArgumentNullException.ThrowIfNull(values);
    if (rows < 0 || dimension <= 0 || values.Length != checked(rows * dimension))
    {
      throw new ArgumentException($"A matrix of {rows} rows of {dimension} values needs {rows * dimension} values; got {values.Length}.");
    }

    Values = values;
    Rows = rows;
    Dimension = dimension;
  }

  public float[] Values { get; }

  public int Rows { get; }

  public int Dimension { get; }

  public ReadOnlySpan<float> Row(int row) => Values.AsSpan(row * Dimension, Dimension);

  public static VectorMatrix FromRows(IReadOnlyList<float[]> rows, int dimension)
  {
    var values = new float[checked(rows.Count * dimension)];
    for (var row = 0; row < rows.Count; row++)
    {
      if (rows[row].Length != dimension)
      {
        throw new ArgumentException($"Row {row} has {rows[row].Length} values; the matrix dimension is {dimension}.");
      }

      rows[row].CopyTo(values, row * dimension);
    }

    return new VectorMatrix(values, rows.Count, dimension);
  }
}
