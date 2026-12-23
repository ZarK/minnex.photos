using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// The recognition embeddings of every detected face, one int8 row per face (value × 127), with each row's length
/// kept so that any two faces of one learning set can be compared by their cosine. A row holds 512 values of the face
/// model, or fewer of another set's model (384 of the animal model); unit vectors are written with <see cref="Dimensions"/>
/// values, the values past a row's own left at zero, so a face only compares with vectors of its own set.
/// Face numbers are dense ordinals; the caller maps them to face ids.
/// </summary>
public sealed class FaceEmbeddingMatrix
{
  public const int Dimensions = 512;
  private readonly sbyte[] values;
  private readonly Int8EmbeddingSet? set;
  private readonly IReadOnlyList<Int8EmbeddingSet>? sets;
  private readonly byte[]? setOfRow;
  private readonly int[]? setRow;
  private readonly float[] inverseNorms;

  public FaceEmbeddingMatrix(sbyte[] values)
  {
    ArgumentNullException.ThrowIfNull(values);
    if (values.Length % Dimensions != 0)
    {
      throw new ArgumentException($"Face embeddings must hold whole rows of {Dimensions} values.", nameof(values));
    }

    this.values = values;
    Count = values.Length / Dimensions;
    inverseNorms = InverseNorms();
  }

  /// <summary>
  /// The first <paramref name="count"/> rows of an embedding set that keeps growing: the rows are read where the
  /// set keeps them, without a copy. Rows the set appends later are not part of the matrix.
  /// </summary>
  public FaceEmbeddingMatrix(Int8EmbeddingSet set, int count)
  {
    ArgumentNullException.ThrowIfNull(set);
    if (set.Dimensions != Dimensions || count < 0 || count > set.Count)
    {
      throw new ArgumentException($"A face embedding set has rows of {Dimensions} values; the matrix takes rows the set holds.", nameof(set));
    }

    values = [];
    this.set = set;
    Count = count;
    inverseNorms = InverseNorms();
  }

  /// <summary>
  /// The rows of several embedding sets that keep growing, one learning set each: face <c>i</c> is row
  /// <paramref name="setRow"/>[i] of set <paramref name="setOfRow"/>[i]. The rows are read where the sets keep them.
  /// </summary>
  public FaceEmbeddingMatrix(IReadOnlyList<Int8EmbeddingSet> sets, byte[] setOfRow, int[] setRow)
  {
    ArgumentNullException.ThrowIfNull(sets);
    ArgumentNullException.ThrowIfNull(setOfRow);
    ArgumentNullException.ThrowIfNull(setRow);
    if (setOfRow.Length != setRow.Length || sets.Any(embeddings => embeddings.Dimensions > Dimensions))
    {
      throw new ArgumentException($"Every face needs its set and row; a set has rows of at most {Dimensions} values.", nameof(sets));
    }

    values = [];
    this.sets = sets;
    this.setOfRow = setOfRow;
    this.setRow = setRow;
    Count = setOfRow.Length;
    inverseNorms = InverseNorms();
  }

  public int Count { get; }

  public ReadOnlySpan<sbyte> Row(int face) =>
      sets is not null ? sets[setOfRow![face]].Row(setRow![face])
      : set is null ? values.AsSpan(face * Dimensions, Dimensions) : set.Row(face);

  public float InverseNorm(int face) => inverseNorms[face];

  /// <summary>The learning set of a face's row.</summary>
  public FaceSetKind SetOf(int face) => setOfRow is null ? FaceSetKind.Person : (FaceSetKind)setOfRow[face];

  private float[] InverseNorms()
  {
    var norms = new float[Count];
    Parallel.For(0, Count, face =>
    {
      var row = Row(face);
      var length = Math.Sqrt(Dot(row, row));
      // A zero row compares as 0 with everything, as an unknown face should.
      norms[face] = length > 0 ? (float)(1 / length) : 1f;
    });
    return norms;
  }

  /// <summary>The cosine similarity of two faces; 0 for faces of two learning sets, which are never alike.</summary>
  public float Cosine(int a, int b) =>
      setOfRow is not null && setOfRow[a] != setOfRow[b] ? 0f : Dot(Row(a), Row(b)) * inverseNorms[a] * inverseNorms[b];

  /// <summary>The cosine between a face and a vector of unit length.</summary>
  public float CosineWith(int face, ReadOnlySpan<float> unit)
  {
    Span<float> row = stackalloc float[Dimensions];
    CopyUnit(face, row);
    return TensorPrimitives.Dot(row, unit);
  }

  /// <summary>Writes the face's embedding scaled to unit length; values past the row's own are zero.</summary>
  public void CopyUnit(int face, Span<float> destination)
  {
    var row = Row(face);
    var scale = inverseNorms[face];
    for (var d = 0; d < row.Length; d++)
    {
      destination[d] = row[d] * scale;
    }

    destination[row.Length..Dimensions].Clear();
  }

  /// <summary>Adds the face's unit-length embedding, times a weight, to a running sum.</summary>
  public void AddUnit(Span<float> sum, int face, float weight = 1f)
  {
    var row = Row(face);
    var scale = inverseNorms[face] * weight;
    for (var d = 0; d < row.Length; d++)
    {
      sum[d] += row[d] * scale;
    }
  }

  /// <summary>Scales a vector to unit length in place; a zero vector stays zero.</summary>
  public static void Normalize(Span<float> vector)
  {
    var length = TensorPrimitives.Norm(vector);
    if (length > 0)
    {
      TensorPrimitives.Divide(vector, length, vector);
    }
  }

  /// <summary>Stores a unit vector as int8, value × 127 rounded and clamped, the way embeddings are kept.</summary>
  public static void Quantize(ReadOnlySpan<float> unit, Span<sbyte> destination)
  {
    for (var d = 0; d < unit.Length; d++)
    {
      destination[d] = (sbyte)Math.Clamp(Math.Round(unit[d] * 127f, MidpointRounding.ToEven), -127, 127);
    }
  }

  /// <summary>The exact integer dot product of two int8 rows.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int Dot(ReadOnlySpan<sbyte> a, ReadOnlySpan<sbyte> b)
  {
    var length = Math.Min(a.Length, b.Length);
    ref var left = ref MemoryMarshal.GetReference(a);
    ref var right = ref MemoryMarshal.GetReference(b);
    var i = 0;
    var total = 0;
    if (Avx2.IsSupported && length >= Vector256<sbyte>.Count)
    {
      var accumulator = Vector256<int>.Zero;
      for (; i <= length - Vector256<sbyte>.Count; i += Vector256<sbyte>.Count)
      {
        var (leftLow, leftHigh) = Vector256.Widen(Vector256.LoadUnsafe(ref left, (nuint)i));
        var (rightLow, rightHigh) = Vector256.Widen(Vector256.LoadUnsafe(ref right, (nuint)i));
        accumulator = Avx2.Add(accumulator, Avx2.MultiplyAddAdjacent(leftLow, rightLow));
        accumulator = Avx2.Add(accumulator, Avx2.MultiplyAddAdjacent(leftHigh, rightHigh));
      }

      total = Vector256.Sum(accumulator);
    }
    else if (Vector.IsHardwareAccelerated && length >= Vector<sbyte>.Count)
    {
      var accumulator = Vector<int>.Zero;
      for (; i <= length - Vector<sbyte>.Count; i += Vector<sbyte>.Count)
      {
        Vector.Widen(Vector.LoadUnsafe(ref left, (nuint)i), out var leftLow, out var leftHigh);
        Vector.Widen(Vector.LoadUnsafe(ref right, (nuint)i), out var rightLow, out var rightHigh);
        // 127 × 127 fits a short; the products are widened before they are summed.
        Vector.Widen(leftLow * rightLow, out var p0, out var p1);
        Vector.Widen(leftHigh * rightHigh, out var p2, out var p3);
        accumulator += p0 + p1 + p2 + p3;
      }

      total = Vector.Sum(accumulator);
    }

    for (; i < length; i++)
    {
      total += Unsafe.Add(ref left, i) * Unsafe.Add(ref right, i);
    }

    return total;
  }
}
