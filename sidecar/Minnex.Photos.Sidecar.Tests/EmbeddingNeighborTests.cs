using Minnex.Photos.Sidecar;

internal static class EmbeddingNeighborTests
{
  public static void Run()
  {
    RefusesRowsTheKernelsCannotHold();
    QuantizesLikeTheEmbeddingStages();
    DotKernelsMatchScalarSums();
    BuildMatchesBruteForce();
    WorkSplitDoesNotChangeLists();
    InsertedRowsEqualABuildFromScratch();
    RemovedRowsLeaveEveryList();
    ListsStayExactAcrossBuildSteps();
    SearchMatchesBruteForce();
    EqualRowsOrderByLowerRow();
    NearDuplicateGroupsJoinThroughNeighbours();
  }

  private static void RefusesRowsTheKernelsCannotHold()
  {
    var set = new Int8EmbeddingSet(4);
    RequireThrows<ArgumentException>(() => set.Add(new sbyte[] { 1, 2, 3 }), "A row of the wrong length must be refused.");
    RequireThrows<ArgumentException>(() => set.Add(new sbyte[] { sbyte.MinValue, 0, 0, 1 }), "-128 is outside the quantizer's range and must be refused.");
    RequireThrows<ArgumentException>(() => set.Add(new sbyte[4]), "An all-zero row has no direction and must be refused.");
    Require(set.Count == 0, "Refused rows must not be stored.");
  }

  private static void QuantizesLikeTheEmbeddingStages()
  {
    var values = new sbyte[4];
    Int8EmbeddingSet.Quantize(new[] { 3f, 4f, 0f, 0f }, values);
    Require(values.SequenceEqual(new sbyte[] { 76, 102, 0, 0 }), $"0.6 and 0.8 of 127 must round to 76 and 102, got {string.Join(',', values)}.");

    // 0.5 × 127 = 63.5 rounds half to even (64), like numpy's round.
    Int8EmbeddingSet.Quantize(new[] { 1f, 1f, 1f, 1f }, values);
    Require(values.All(value => value == 64), $"63.5 must round half to even, got {string.Join(',', values)}.");

    Int8EmbeddingSet.Quantize(new[] { -1f, 0f, 0f, 0f }, values);
    Require(values[0] == -127, "A unit value must clip at -127, never -128.");
  }

  private static void DotKernelsMatchScalarSums()
  {
    var random = new Random(11);
    foreach (var dimensions in new[] { 1, 31, 32, 33, 512, 768, 1152 })
    {
      var set = new Int8EmbeddingSet(dimensions);
      for (var row = 0; row < 12; row++)
      {
        var values = new sbyte[dimensions];
        for (var index = 0; index < dimensions; index++)
        {
          // The extremes ±127 make the pair sums of the AVX2 kernel as large as they can be.
          values[index] = row < 2 ? (sbyte)(index % 2 == 0 ? 127 : -127) : (sbyte)random.Next(-127, 128);
        }

        values[0] = values[0] == 0 ? (sbyte)1 : values[0];
        set.Add(values);
      }

      foreach (var avx2 in new[] { true, false })
      {
        var previous = Int8Dot.UseAvx2;
        Int8Dot.UseAvx2 = avx2 && previous;
        try
        {
          RequireKernelsMatch(set, $"{dimensions} dimensions, {(Int8Dot.UseAvx2 ? "AVX2" : "portable")}");
        }
        finally
        {
          Int8Dot.UseAvx2 = previous;
        }
      }
    }
  }

  private static void RequireKernelsMatch(Int8EmbeddingSet set, string label)
  {
    var stride = set.RowWithPadding(0).Length;
    for (var left = 0; left < set.Count; left++)
    {
      for (var right = 0; right < set.Count; right++)
      {
        var dot = Int8Dot.Dot(ref set.RowReference(left), ref set.RowReference(right), stride);
        Require(dot == ScalarDot(set, left, right), $"Dot {left}·{right} must equal the scalar sum ({label}).");
      }
    }

    var queries = new sbyte[4 * stride];
    for (var query = 0; query < 4; query++)
    {
      set.RowWithPadding(query).CopyTo(queries.AsSpan(query * stride));
    }

    var absolutes = new byte[queries.Length];
    Int8Dot.Absolute(queries, absolutes);
    var dots = new int[8];
    Int8Dot.Dot4x2(ref queries[0], ref absolutes[0], stride, ref set.RowReference(6), ref set.RowReference(9), dots);
    for (var query = 0; query < 4; query++)
    {
      Require(dots[2 * query] == ScalarDot(set, query, 6) && dots[(2 * query) + 1] == ScalarDot(set, query, 9), $"The 4×2 tile must equal scalar sums ({label}).");
    }

    Int8Dot.Dot4x1(ref queries[0], ref absolutes[0], stride, ref set.RowReference(11), dots);
    for (var query = 0; query < 4; query++)
    {
      Require(dots[query] == ScalarDot(set, query, 11), $"The 4×1 tile must equal scalar sums ({label}).");
    }

    Int8Dot.Dot1x4(ref queries[stride], ref absolutes[stride], stride, ref set.RowReference(4), ref set.RowReference(5), ref set.RowReference(0), ref set.RowReference(1), dots);
    var expected = new[] { ScalarDot(set, 1, 4), ScalarDot(set, 1, 5), ScalarDot(set, 1, 0), ScalarDot(set, 1, 1) };
    Require(dots.Take(4).SequenceEqual(expected), $"The 1×4 tile must equal scalar sums ({label}).");
  }

  private static void BuildMatchesBruteForce()
  {
    foreach (var (rows, dimensions, neighbors) in new[] { (5, 64, 12), (300, 96, 12), (257, 512, 32) })
    {
      var set = ClusteredSet(rows, dimensions, seed: rows + dimensions);
      var index = new EmbeddingNeighborIndex(set, neighbors);
      index.Build();
      RequireListsMatchBruteForce(set, index, removed: new HashSet<int>(), $"{rows} rows of {dimensions}");
    }
  }

  private static void WorkSplitDoesNotChangeLists()
  {
    var set = ClusteredSet(700, 128, seed: 3);
    var parallel = new EmbeddingNeighborIndex(set, 12);
    parallel.Build();
    var serial = new EmbeddingNeighborIndex(set, 12, maxDegreeOfParallelism: 1);
    serial.Build();
    for (var row = 0; row < set.Count; row++)
    {
      Require(parallel.NeighborsOf(row).SequenceEqual(serial.NeighborsOf(row)), $"Row {row} must get the same list however the work is split.");
    }
  }

  private static void InsertedRowsEqualABuildFromScratch()
  {
    var full = ClusteredSet(640, 128, seed: 21);
    var growing = new Int8EmbeddingSet(128);
    var index = new EmbeddingNeighborIndex(growing, 12);
    for (var row = 0; row < 400; row++)
    {
      growing.Add(full.Row(row));
    }

    index.Build();
    foreach (var end in new[] { 401, 402, 520, 640 })
    {
      for (var row = growing.Count; row < end; row++)
      {
        growing.Add(full.Row(row));
      }

      index.Insert();
      Require(index.IndexedCount == end, "Insert must index every appended row.");
    }

    var built = new EmbeddingNeighborIndex(full, 12);
    built.Build();
    for (var row = 0; row < full.Count; row++)
    {
      Require(index.NeighborsOf(row).SequenceEqual(built.NeighborsOf(row)), $"Row {row} must have the list a build from scratch gives after rows are inserted.");
    }
  }

  private static void RemovedRowsLeaveEveryList()
  {
    var set = ClusteredSet(360, 64, seed: 5);
    var index = new EmbeddingNeighborIndex(set, 12);
    index.Build();
    var removed = new HashSet<int> { 0, 7, 8, 9, 150, 359 };
    index.Remove(removed);
    foreach (var row in removed)
    {
      Require(index.NeighborsOf(row).Length == 0, $"A removed row ({row}) must have no list.");
    }

    RequireListsMatchBruteForce(set, index, removed, "after removal");
  }

  private static void ListsStayExactAcrossBuildSteps()
  {
    // More rows than one build step and one storage chunk (8,192), then removals and an insert after them.
    var set = ClusteredSet(9_000, 32, seed: 17);
    var index = new EmbeddingNeighborIndex(set, 12);
    index.Build();
    var sample = Enumerable.Range(0, set.Count).Where(row => row % 97 == 0 || (row >= 8_180 && row < 8_200) || row >= 8_990).ToArray();
    RequireSampledListsMatchBruteForce(set, index, sample, new HashSet<int>(), "a build of two steps");

    var removed = new HashSet<int> { 3, 4_100, 8_191, 8_192, 8_999 };
    index.Remove(removed);
    var more = ClusteredSet(600, 32, seed: 18);
    for (var row = 0; row < more.Count; row++)
    {
      set.Add(more.Row(row));
    }

    index.Insert();
    Require(index.IndexedCount == 9_600, "Insert must index the rows appended after the removals.");
    RequireSampledListsMatchBruteForce(set, index, sample.Concat(Enumerable.Range(9_000, 600).Where(row => row % 7 == 0)).Where(row => !removed.Contains(row)).ToArray(), removed, "after removals and an insert");
  }

  private static void RequireSampledListsMatchBruteForce(Int8EmbeddingSet set, EmbeddingNeighborIndex index, int[] rows, HashSet<int> removed, string label)
  {
    var inverseNorms = Enumerable.Range(0, set.Count).Select(row => (float)(1d / Math.Sqrt(ScalarDot(set, row, row)))).ToArray();
    foreach (var row in rows)
    {
      var expected = Enumerable.Range(0, set.Count)
              .Where(other => other != row && !removed.Contains(other))
              .Select(other => new EmbeddingNeighbor(other, ScalarDot(set, row, other) * (inverseNorms[row] * inverseNorms[other])))
              .OrderByDescending(neighbor => neighbor.Cosine)
              .ThenBy(neighbor => neighbor.Row)
              .Take(index.K)
              .ToArray();
      Require(index.NeighborsOf(row).ToArray().SequenceEqual(expected), $"Row {row} must list the brute-force nearest rows ({label}).");
    }
  }

  private static void SearchMatchesBruteForce()
  {
    var set = ClusteredSet(500, 256, seed: 8);
    var index = new EmbeddingNeighborIndex(set, 12);
    index.Build();
    var found = index.Search(set.Row(42), 20, excludeRow: 42);
    var expected = BruteForce(set, 42, 20, new HashSet<int>());
    Require(found.SequenceEqual(expected), "Search must return the brute-force nearest rows, leaving out the query's own row.");
    var withSelf = index.Search(set.Row(42), 5);
    Require(withSelf[0].Row == 42 && withSelf[0].Cosine > 0.9999f, "Without an excluded row, the row itself is its own nearest.");
  }

  private static void EqualRowsOrderByLowerRow()
  {
    var set = new Int8EmbeddingSet(32);
    var values = Enumerable.Range(0, 32).Select(index => (sbyte)((index * 7 % 50) - 20)).ToArray();
    for (var row = 0; row < 6; row++)
    {
      set.Add(values);
    }

    var index = new EmbeddingNeighborIndex(set, 3);
    index.Build();
    Require(index.NeighborsOf(4).ToArray().Select(neighbor => neighbor.Row).SequenceEqual(new[] { 0, 1, 2 }), "Equal cosines must order by the lower row.");
    Require(index.NeighborsOf(0).ToArray().Select(neighbor => neighbor.Row).SequenceEqual(new[] { 1, 2, 3 }), "A row never lists itself.");
  }

  private static void NearDuplicateGroupsJoinThroughNeighbours()
  {
    var random = new Random(4);
    var set = new Int8EmbeddingSet(128);
    var baseA = RandomVector(random, 128);
    var baseB = RandomVector(random, 128);
    // A chain: each step is near-identical to the one before, the ends less so; the group joins through it.
    var chain = new List<float[]> { baseA };
    for (var step = 0; step < 4; step++)
    {
      chain.Add(Mix(chain[^1], RandomVector(random, 128), 0.25f));
    }

    foreach (var vector in chain)
    {
      set.AddQuantized(vector);
    }

    set.AddQuantized(Mix(baseB, RandomVector(random, 128), 0.1f));
    set.AddQuantized(Mix(baseB, RandomVector(random, 128), 0.1f));
    for (var row = 0; row < 40; row++)
    {
      set.AddQuantized(RandomVector(random, 128));
    }

    var index = new EmbeddingNeighborIndex(set, 12);
    index.Build();
    Require(set.Cosine(0, 4) < 0.95f, $"The chain's ends must be less alike than the threshold, got {set.Cosine(0, 4):F3}.");
    var groups = NearDuplicateGroups.Find(index);
    Require(Enumerable.Range(0, 5).All(row => groups[row] == 0), $"The chain must form one group named by its lowest row: {string.Join(',', groups.Take(5))}.");
    Require(groups[5] == 5 && groups[6] == 5, "The second pair must be its own group.");
    Require(groups.Skip(7).All(group => group == -1), "Rows without a near-identical neighbour are in no group.");
  }

  private static void RequireListsMatchBruteForce(Int8EmbeddingSet set, EmbeddingNeighborIndex index, HashSet<int> removed, string label)
  {
    for (var row = 0; row < set.Count; row++)
    {
      if (removed.Contains(row))
      {
        continue;
      }

      var expected = BruteForce(set, row, index.K, removed);
      var actual = index.NeighborsOf(row).ToArray();
      Require(actual.SequenceEqual(expected), $"Row {row} must list the brute-force nearest rows ({label}).");
    }
  }

  /// <summary>The nearest rows by a scalar dot product and norms computed here, independent of the index.</summary>
  private static EmbeddingNeighbor[] BruteForce(Int8EmbeddingSet set, int row, int neighbors, HashSet<int> removed)
  {
    var inverseNorm = new float[set.Count];
    for (var other = 0; other < set.Count; other++)
    {
      long squares = 0;
      foreach (var value in set.Row(other))
      {
        squares += value * value;
      }

      inverseNorm[other] = (float)(1d / Math.Sqrt(squares));
    }

    return Enumerable.Range(0, set.Count)
            .Where(other => other != row && !removed.Contains(other))
            .Select(other => new EmbeddingNeighbor(other, ScalarDot(set, row, other) * (inverseNorm[row] * inverseNorm[other])))
            .OrderByDescending(neighbor => neighbor.Cosine)
            .ThenBy(neighbor => neighbor.Row)
            .Take(neighbors)
            .ToArray();
  }

  private static int ScalarDot(Int8EmbeddingSet set, int left, int right)
  {
    var a = set.Row(left);
    var b = set.Row(right);
    var sum = 0;
    for (var index = 0; index < a.Length; index++)
    {
      sum += a[index] * b[index];
    }

    return sum;
  }

  /// <summary>Random embeddings in groups around a few centres, so lists hold close and far neighbours.</summary>
  internal static Int8EmbeddingSet ClusteredSet(int rows, int dimensions, int seed)
  {
    var random = new Random(seed);
    var centres = Enumerable.Range(0, Math.Max(1, rows / 25)).Select(_ => RandomVector(random, dimensions)).ToArray();
    var set = new Int8EmbeddingSet(dimensions);
    for (var row = 0; row < rows; row++)
    {
      var centre = centres[random.Next(centres.Length)];
      set.AddQuantized(Mix(centre, RandomVector(random, dimensions), (float)random.NextDouble() * 0.8f));
    }

    return set;
  }

  internal static float[] RandomVector(Random random, int dimensions)
  {
    var vector = new float[dimensions];
    for (var index = 0; index < dimensions; index++)
    {
      // Box-Muller: normal values give directions spread evenly over the sphere.
      vector[index] = (float)(Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
    }

    return vector;
  }

  private static float[] Mix(float[] centre, float[] noise, float amount)
  {
    var norm = Math.Sqrt(noise.Sum(value => (double)value * value));
    return centre.Select((value, index) => value + (amount * (float)(noise[index] / norm) * (float)Math.Sqrt(centre.Length))).ToArray();
  }

  private static void RequireThrows<TException>(Action action, string message)
          where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
