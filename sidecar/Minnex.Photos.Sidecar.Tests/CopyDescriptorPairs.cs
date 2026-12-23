using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Minnex.Photos.Sidecar;

/// <summary>
/// Descriptors of one model, configuration and picture set, in a number type: float32 as the model gives them, or
/// int8 (each value times 127, rounded, limited to -127..127, each row padded with zeros to a whole number of 32
/// values because <see cref="Int8Dot"/> reads 32 at a time). The distance of two rows is 1 - cosine in both types.
/// </summary>
internal sealed class DescriptorRows
{
  private const int Int8Block = 32;

  private DescriptorRows(int count, int dimension, bool int8)
  {
    Count = count;
    Dimension = dimension;
    IsInt8 = int8;
    Stride = int8 ? (dimension + Int8Block - 1) / Int8Block * Int8Block : dimension;
    Norms = new double[count];
    if (int8)
    {
      Bytes = new sbyte[(long)count * Stride];
    }
    else
    {
      Floats = new float[(long)count * Stride];
    }
  }

  public int Count { get; }
  public int Dimension { get; }
  public bool IsInt8 { get; }
  public int Stride { get; }
  public float[]? Floats { get; }
  public sbyte[]? Bytes { get; }
  public double[] Norms { get; }

  public static DescriptorRows From(IReadOnlyList<float[]> descriptors, int dimension, string numberType)
  {
    var rows = new DescriptorRows(descriptors.Count, dimension, numberType == CopyDescriptorResult.Int8);
    Parallel.For(0, descriptors.Count, row => rows.Set(row, descriptors[row]));
    return rows;
  }

  /// <summary>Rows of <paramref name="count"/> descriptors, filled by <see cref="Set"/>.</summary>
  public static DescriptorRows Empty(int count, int dimension, string numberType) => new(count, dimension, numberType == CopyDescriptorResult.Int8);

  public void Set(int row, ReadOnlySpan<float> descriptor)
  {
    if (IsInt8)
    {
      var target = Bytes.AsSpan((int)((long)row * Stride), Stride);
      long squares = 0;
      for (var index = 0; index < Dimension; index++)
      {
        var value = (sbyte)Math.Clamp(MathF.Round(descriptor[index] * 127f, MidpointRounding.ToEven), -127f, 127f);
        target[index] = value;
        squares += value * value;
      }

      Norms[row] = Math.Sqrt(squares);
    }
    else
    {
      var target = Floats.AsSpan((int)((long)row * Stride), Stride);
      descriptor[..Dimension].CopyTo(target);
      Norms[row] = Math.Sqrt(TensorPrimitives.Dot(target, target));
    }
  }

  /// <summary>1 - cosine of row <paramref name="left"/> of these rows and row <paramref name="right"/> of <paramref name="other"/>.</summary>
  public float Distance(int left, DescriptorRows other, int right)
  {
    var norms = Norms[left] * other.Norms[right];
    if (norms == 0)
    {
      return 1f;
    }

    double dot;
    if (IsInt8)
    {
      dot = Int8Dot.Dot(ref Bytes![(long)left * Stride], ref other.Bytes![(long)right * other.Stride], Stride);
    }
    else
    {
      dot = TensorPrimitives.Dot(Floats.AsSpan((int)((long)left * Stride), Dimension), other.Floats.AsSpan((int)((long)right * other.Stride), Dimension));
    }

    return (float)(1 - (dot / norms));
  }

  /// <summary>1 - cosine computed value by value in double precision, the reference of the timed scans.</summary>
  public double PlainDistance(int left, DescriptorRows other, int right)
  {
    double dot = 0, leftSquares = 0, rightSquares = 0;
    for (var index = 0; index < Dimension; index++)
    {
      double a = IsInt8 ? Bytes![((long)left * Stride) + index] : Floats![((long)left * Stride) + index];
      double b = IsInt8 ? other.Bytes![((long)right * other.Stride) + index] : other.Floats![((long)right * other.Stride) + index];
      dot += a * b;
      leftSquares += a * a;
      rightSquares += b * b;
    }

    return leftSquares == 0 || rightSquares == 0 ? 1 : 1 - (dot / Math.Sqrt(leftSquares * rightSquares));
  }
}

/// <summary>
/// The distances of the true and false pairs of one set. True distances are kept. False pairs can number a billion,
/// so their distribution is a histogram of 2^20 bins over distances 0 to 2 (a quantile is the middle of its bin, within
/// 1E-6), and the smallest <see cref="KeptFalse"/> false distances are kept exactly. The distance at a precision p needs
/// no more: at any distance beyond the kept ones, at least <see cref="KeptFalse"/> false pairs lie under it, and the
/// precision there is under p whenever <see cref="KeptFalse"/> exceeds true × (1 - p) / p.
/// </summary>
internal sealed class PairDistances
{
  public const int KeptFalse = 4096;
  private const int Bins = 1 << 20;
  private const double Range = 2.0;

  private readonly List<float> trues = new();
  private readonly int[] falseBins = new int[Bins];
  private readonly PriorityQueue<float, float> smallestFalse = new();
  private long falseCount;
  private float falseMin = float.PositiveInfinity;
  private float falseMax = float.NegativeInfinity;

  public long TrueCount => trues.Count;

  public IReadOnlyList<float> TrueDistances => trues;

  public void AddTrue(float distance) => trues.Add(distance);

  public void AddFalse(float distance)
  {
    falseCount++;
    falseBins[Bin(distance)]++;
    falseMin = Math.Min(falseMin, distance);
    falseMax = Math.Max(falseMax, distance);

    // The queue's top is the largest kept distance (priorities are negated).
    if (smallestFalse.Count < KeptFalse)
    {
      smallestFalse.Enqueue(distance, -distance);
    }
    else if (distance < smallestFalse.Peek())
    {
      smallestFalse.DequeueEnqueue(distance, -distance);
    }
  }

  public void Add(PairDistances other)
  {
    trues.AddRange(other.trues);
    for (var bin = 0; bin < Bins; bin++)
    {
      falseBins[bin] += other.falseBins[bin];
    }

    falseCount += other.falseCount;
    falseMin = Math.Min(falseMin, other.falseMin);
    falseMax = Math.Max(falseMax, other.falseMax);
    foreach (var (distance, _) in other.smallestFalse.UnorderedItems)
    {
      if (smallestFalse.Count < KeptFalse)
      {
        smallestFalse.Enqueue(distance, -distance);
      }
      else if (distance < smallestFalse.Peek())
      {
        smallestFalse.DequeueEnqueue(distance, -distance);
      }
    }
  }

  public PairAccuracy Summarise()
  {
    var sortedTrues = trues.ToArray();
    Array.Sort(sortedTrues);
    var keptFalse = smallestFalse.UnorderedItems.Select(item => item.Element).ToArray();
    Array.Sort(keptFalse);
    var (distance099, recall099) = AtPrecision(sortedTrues, keptFalse, 0.99);
    var (distance0999, recall0999) = AtPrecision(sortedTrues, keptFalse, 0.999);
    return new PairAccuracy
    {
      TruePairs = sortedTrues.Length,
      FalsePairs = falseCount,
      DistanceAtPrecision099 = Round(distance099),
      RecallAtPrecision099 = Round(recall099),
      DistanceAtPrecision0999 = Round(distance0999),
      RecallAtPrecision0999 = Round(recall0999),
      TrueDistances = Distribution(sortedTrues),
      FalseDistances = FalseDistribution(),
    };
  }

  /// <summary>The distribution of sorted distances; a quantile q is the value at rank ceil(q × n).</summary>
  public static DistanceDistribution Distribution(IReadOnlyList<float> sorted)
  {
    if (sorted.Count == 0)
    {
      return new DistanceDistribution();
    }

    double At(double quantile) => Round(sorted[Math.Clamp((int)Math.Ceiling(quantile * sorted.Count) - 1, 0, sorted.Count - 1)]);
    return new DistanceDistribution
    {
      Min = Round(sorted[0]),
      P01 = At(0.01),
      P05 = At(0.05),
      P25 = At(0.25),
      P50 = At(0.50),
      P75 = At(0.75),
      P95 = At(0.95),
      P99 = At(0.99),
      Max = Round(sorted[^1]),
    };
  }

  public static double Round(double value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);

  /// <summary>
  /// The largest distance d at which true / (true + false) over the pairs at or under d is at least
  /// <paramref name="precision"/>, and the share of true pairs at or under it; 0 and 0 when no d reaches it.
  /// </summary>
  private (double Distance, double Recall) AtPrecision(float[] sortedTrues, float[] keptFalse, double precision)
  {
    if (sortedTrues.Length == 0)
    {
      return (0, 0);
    }

    var allKept = keptFalse.Length == falseCount;
    if (!allKept && KeptFalse <= sortedTrues.Length * (1 - precision) / precision)
    {
      throw new InvalidOperationException($"{KeptFalse} kept false distances cannot decide precision {precision} for {sortedTrues.Length} true pairs.");
    }

    var keptLimit = allKept ? float.PositiveInfinity : keptFalse[^1];
    double bestDistance = 0, bestRecall = 0;
    int trueIndex = 0, falseIndex = 0;
    while (trueIndex < sortedTrues.Length || falseIndex < keptFalse.Length)
    {
      var value = Math.Min(trueIndex < sortedTrues.Length ? sortedTrues[trueIndex] : float.PositiveInfinity, falseIndex < keptFalse.Length ? keptFalse[falseIndex] : float.PositiveInfinity);
      if (value >= keptLimit)
      {
        break;
      }

      while (trueIndex < sortedTrues.Length && sortedTrues[trueIndex] == value)
      {
        trueIndex++;
      }

      while (falseIndex < keptFalse.Length && keptFalse[falseIndex] == value)
      {
        falseIndex++;
      }

      if (trueIndex / (double)(trueIndex + falseIndex) >= precision)
      {
        bestDistance = value;
        bestRecall = trueIndex / (double)sortedTrues.Length;
      }
    }

    return (bestDistance, bestRecall);
  }

  private DistanceDistribution FalseDistribution()
  {
    if (falseCount == 0)
    {
      return new DistanceDistribution();
    }

    double At(double quantile)
    {
      var rank = Math.Max(1, (long)Math.Ceiling(quantile * falseCount));
      long seen = 0;
      for (var bin = 0; bin < Bins; bin++)
      {
        seen += falseBins[bin];
        if (seen >= rank)
        {
          return Round(Math.Clamp((bin + 0.5) * Range / Bins, falseMin, falseMax));
        }
      }

      return Round(falseMax);
    }

    return new DistanceDistribution
    {
      Min = Round(falseMin),
      P01 = At(0.01),
      P05 = At(0.05),
      P25 = At(0.25),
      P50 = At(0.50),
      P75 = At(0.75),
      P95 = At(0.95),
      P99 = At(0.99),
      Max = Round(falseMax),
    };
  }

  private static int Bin(float distance) => Math.Clamp((int)(distance / Range * Bins), 0, Bins - 1);
}
