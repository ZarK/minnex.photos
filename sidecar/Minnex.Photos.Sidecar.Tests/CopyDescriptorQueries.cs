using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

/// <summary>
/// The distance query of a descriptor model at 1,000,000 photos: one exact scan over all stored descriptors, timed
/// with one thread and with all cores, each scan checked against a plain loop; and the int8 cosines checked against
/// float32 ones.
/// </summary>
internal static class CopyDescriptorQueries
{
  private const int MillionRows = 1_000_000;
  private const int TimedQueries = 20;
  private const int SampledPairs = 50;
  private const double Int8CosineTolerance = 0.02;
  private const double ScanTolerance = 1e-5;
  private const double MillionNoise = 0.02;

  /// <summary>
  /// The time of one exact scan over 1,000,000 descriptors, made from the measured medium-tier descriptors (each
  /// repeated with noise from new Random(1) and L2-normalised again), for 20 queries with one thread and with all
  /// cores. Each scan is checked against a plain loop, and int8 cosines of 50 sampled pairs against float32.
  /// </summary>
  public static void Measure(CopyDescriptorDocument document, float[][] measured, CopydaysSet copydays, int dimension)
  {
    RequireInt8Cosines(measured, copydays, dimension);
    var floats = DescriptorRows.Empty(MillionRows, dimension, CopyDescriptorResult.Float32);
    var bytes = DescriptorRows.Empty(MillionRows, dimension, CopyDescriptorResult.Int8);
    var random = new Random(1);
    var row = new float[dimension];
    for (var index = 0; index < MillionRows; index++)
    {
      var source = measured[index % measured.Length];
      for (var value = 0; value < dimension; value++)
      {
        var gaussian = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
        row[value] = source[value] + (float)(MillionNoise * gaussian);
      }

      var norm = MathF.Sqrt(System.Numerics.Tensors.TensorPrimitives.Dot(row, row));
      System.Numerics.Tensors.TensorPrimitives.Divide(row, norm, row);
      floats.Set(index, row);
      bytes.Set(index, row);
    }

    foreach (var (type, rows) in new[] { (CopyDescriptorResult.Float32, floats), (CopyDescriptorResult.Int8, bytes) })
    {
      var threshold = CopyDescriptorResult.Accuracy(document, CopyDescriptorResult.Medium, type, CopyDescriptorResult.All).DistanceAtPrecision099;
      var single = new List<double>();
      var parallel = new List<double>();
      for (var query = 0; query < TimedQueries; query++)
      {
        var queryRow = query * 49_999;
        var clock = Stopwatch.StartNew();
        var alone = Scan(rows, queryRow, threshold, allCores: false);
        single.Add(clock.Elapsed.TotalMilliseconds);
        clock.Restart();
        var together = Scan(rows, queryRow, threshold, allCores: true);
        parallel.Add(clock.Elapsed.TotalMilliseconds);
        Require(alone.SequenceEqual(together), $"The scans of {document.Model.Id} ({type}) with one thread and all cores must find the same rows.");
        RequirePlainScan(rows, queryRow, threshold, together, document.Model.Id, type);
      }

      document.Performance.QueryMsAt1000000[type] = new QueryTimes { SingleThread = Times(single), AllCores = Times(parallel) };
      Console.WriteLine(Invariant($"  {document.Model.Id} {type}: one scan over 1,000,000 descriptors {Times(single).P50Ms:F1} ms on one thread, {Times(parallel).P50Ms:F1} ms on all cores (p50)."));
    }
  }

  /// <summary>The rows within <paramref name="threshold"/> of row <paramref name="query"/>, in row order.</summary>
  private static int[] Scan(DescriptorRows rows, int query, double threshold, bool allCores)
  {
    if (!allCores)
    {
      var found = new List<int>();
      for (var row = 0; row < rows.Count; row++)
      {
        if (rows.Distance(query, rows, row) <= threshold)
        {
          found.Add(row);
        }
      }

      return found.ToArray();
    }

    var parts = new ConcurrentBag<List<int>>();
    Parallel.ForEach(Partitioner.Create(0, rows.Count, 16_384), range =>
    {
      var found = new List<int>();
      for (var row = range.Item1; row < range.Item2; row++)
      {
        if (rows.Distance(query, rows, row) <= threshold)
        {
          found.Add(row);
        }
      }

      parts.Add(found);
    });
    var all = parts.SelectMany(part => part).ToArray();
    Array.Sort(all);
    return all;
  }

  /// <summary>A scan may differ from a plain loop only for rows whose distance lies within 1E-5 of the threshold.</summary>
  private static void RequirePlainScan(DescriptorRows rows, int query, double threshold, int[] found, string model, string type)
  {
    var plain = new double[rows.Count];
    Parallel.For(0, rows.Count, row => plain[row] = rows.PlainDistance(query, rows, row));
    var foundSet = found.ToHashSet();
    for (var row = 0; row < rows.Count; row++)
    {
      if ((plain[row] <= threshold) != foundSet.Contains(row) && Math.Abs(plain[row] - threshold) > ScanTolerance)
      {
        throw new InvalidOperationException($"The scan of {model} ({type}) disagrees with a plain loop at row {row}.");
      }
    }
  }

  /// <summary>25 true pairs and 25 random pairs: the int8 cosine may differ from the float32 cosine by at most 0.02.</summary>
  private static void RequireInt8Cosines(float[][] measured, CopydaysSet copydays, int dimension)
  {
    var floats = DescriptorRows.From(measured, dimension, CopyDescriptorResult.Float32);
    var bytes = DescriptorRows.From(measured, dimension, CopyDescriptorResult.Int8);
    var random = new Random(2);
    for (var sample = 0; sample < SampledPairs; sample++)
    {
      var variant = copydays.Variants[random.Next(copydays.Variants.Count)];
      var (left, right) = sample % 2 == 0 ? (variant.Picture, variant.Original) : (random.Next(measured.Length), random.Next(measured.Length));
      var difference = Math.Abs(floats.Distance(left, floats, right) - bytes.Distance(left, bytes, right));
      Require(difference <= Int8CosineTolerance, Invariant($"An int8 cosine differs from the float32 cosine by {difference:F4}."));
    }
  }

  private static Latency Times(List<double> milliseconds)
  {
    var sorted = milliseconds.OrderBy(value => value).ToArray();
    double At(double quantile) => sorted[Math.Clamp((int)Math.Ceiling(quantile * sorted.Length) - 1, 0, sorted.Length - 1)];
    return new Latency { P50Ms = Math.Round(At(0.50), 2), P99Ms = Math.Round(At(0.99), 2) };
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
