namespace Minnex.Photos.Sidecar;

/// <summary>
/// L2-normalised embeddings stored as int8, one row per item: each value times 127, rounded half to
/// even and clipped to ±127, as the embedding stages store them. Rows are kept zero-padded to a whole
/// number of 32-byte vectors so the dot-product kernels always read whole vectors; padding never
/// changes a dot product. Storage is chunked, so a million rows of 1,152 values (1.15 GB) never need
/// one array. Rows are appended; a changed embedding is a new row (see <see cref="EmbeddingNeighborIndex.Remove"/>).
/// </summary>
public sealed class Int8EmbeddingSet
{
  internal const int VectorBytes = 32;
  internal const int RowsPerChunk = 8192;
  private readonly List<sbyte[]> chunks = new();
  private float[] inverseNorms = new float[RowsPerChunk];

  public Int8EmbeddingSet(int dimensions)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(dimensions, 1);
    Dimensions = dimensions;
    Stride = (dimensions + VectorBytes - 1) / VectorBytes * VectorBytes;
  }

  public int Dimensions { get; }

  /// <summary>Bytes per stored row: <see cref="Dimensions"/> rounded up to whole 32-byte vectors.</summary>
  internal int Stride { get; }

  public int Count { get; private set; }

  /// <summary>
  /// Appends one int8 row and returns its row number. A value of -128 is refused: the quantizer clips to
  /// ±127, and the SIMD kernels rely on it. An all-zero row has no direction and is refused too.
  /// </summary>
  public int Add(ReadOnlySpan<sbyte> values)
  {
    if (values.Length != Dimensions)
    {
      throw new ArgumentException($"An embedding row must have {Dimensions} values; got {values.Length}.", nameof(values));
    }

    long squares = 0;
    foreach (var value in values)
    {
      if (value == sbyte.MinValue)
      {
        throw new ArgumentException("Int8 embedding values must lie in -127..127.", nameof(values));
      }

      squares += value * value;
    }

    if (squares == 0)
    {
      throw new ArgumentException("An all-zero embedding has no direction.", nameof(values));
    }

    var row = Count;
    var chunkIndex = row / RowsPerChunk;
    if (chunkIndex == chunks.Count)
    {
      chunks.Add(new sbyte[RowsPerChunk * Stride]);
    }

    values.CopyTo(chunks[chunkIndex].AsSpan((row % RowsPerChunk) * Stride, Dimensions));
    if (row == inverseNorms.Length)
    {
      Array.Resize(ref inverseNorms, inverseNorms.Length * 2);
    }

    inverseNorms[row] = (float)(1d / Math.Sqrt(squares));
    Count = row + 1;
    return row;
  }

  /// <summary>
  /// Appends a float embedding: it is L2-normalised, then quantized exactly as the embedding stages store it.
  /// </summary>
  public int AddQuantized(ReadOnlySpan<float> vector)
  {
    var quantized = new sbyte[Dimensions];
    Quantize(vector, quantized);
    return Add(quantized);
  }

  /// <summary>
  /// L2-normalises <paramref name="vector"/> and writes round(value × 127), half to even, clipped to ±127.
  /// </summary>
  public static void Quantize(ReadOnlySpan<float> vector, Span<sbyte> destination)
  {
    if (destination.Length != vector.Length)
    {
      throw new ArgumentException("The destination must have one value per dimension.", nameof(destination));
    }

    double squares = 0;
    foreach (var value in vector)
    {
      squares += (double)value * value;
    }

    if (!(squares > 0) || double.IsInfinity(squares))
    {
      throw new ArgumentException("An embedding must be finite and not all zero.", nameof(vector));
    }

    var scale = 127d / Math.Sqrt(squares);
    for (var index = 0; index < vector.Length; index++)
    {
      destination[index] = (sbyte)Math.Clamp(Math.Round(vector[index] * scale, MidpointRounding.ToEven), -127, 127);
    }
  }

  /// <summary>The stored values of <paramref name="row"/>, without padding.</summary>
  public ReadOnlySpan<sbyte> Row(int row) => RowWithPadding(row)[..Dimensions];

  /// <summary>The cosine of two rows, from their exact int8 dot product and their norms.</summary>
  public float Cosine(int left, int right)
  {
    var dot = Int8Dot.Dot(ref RowReference(left), ref RowReference(right), Stride);
    return dot * (InverseNorm(left) * InverseNorm(right));
  }

  internal float InverseNorm(int row) => inverseNorms[row];

  internal ReadOnlySpan<sbyte> RowWithPadding(int row)
  {
    if ((uint)row >= (uint)Count)
    {
      throw new ArgumentOutOfRangeException(nameof(row));
    }

    return chunks[row / RowsPerChunk].AsSpan((row % RowsPerChunk) * Stride, Stride);
  }

  internal ref sbyte RowReference(int row) =>
          ref chunks[row / RowsPerChunk][(row % RowsPerChunk) * Stride];
}
