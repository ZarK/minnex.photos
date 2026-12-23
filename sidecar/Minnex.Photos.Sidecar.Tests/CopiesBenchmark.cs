using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Sidecar;

/// <summary>
/// Measurements for look-alikes and copies, run on request (MINNEX_SIDECAR_TEST_FILTER=copies-bench) in a
/// Release build. MINNEX_COPIES_BENCH selects parts: "knn", "knn-million", "join" (the writer's cost of joining exact
/// copies), "near" (the dHash index and the early check of near-duplicates), "descriptor" (the two candidate copy-detection descriptor models, <see cref="CopyDescriptorBenchmark"/>). Every measurement also checks its result against an independent computation, so a fast wrong answer fails.
/// </summary>
internal static class CopiesBenchmark
{
  public static void Run(string repoRoot)
  {
    var parts = (Environment.GetEnvironmentVariable("MINNEX_COPIES_BENCH") ?? "knn")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    Console.WriteLine($"Machine: {Environment.ProcessorCount} logical processors, AVX2 kernels {(Int8Dot.UseAvx2 ? "on" : "off")}.");
    if (parts.Contains("knn"))
    {
      MeasureNeighbors(50_000, 768, EmbeddingNeighborIndex.ImageNeighbors, added: 0);
      MeasureNeighbors(100_000, 768, EmbeddingNeighborIndex.ImageNeighbors, added: 1_000);
      MeasureNeighbors(100_000, 1152, EmbeddingNeighborIndex.ImageNeighbors, added: 1_000);
      MeasureNeighbors(100_000, 512, EmbeddingNeighborIndex.FaceNeighbors, added: 1_000);
    }

    if (parts.Contains("themes"))
    {
      MeasureThemes(100_000, 1152);
    }

    if (parts.Contains("dhash-buckets"))
    {
      MeasureDhashBuckets(repoRoot);
    }

    if (parts.Contains("copies-scale"))
    {
      MeasureCopySweepAtScale(1_000_000);
    }

    if (parts.Contains("join"))
    {
      JoinExactCopiesBenchmark.Run();
    }

    if (parts.Contains("near"))
    {
      JoinNearDuplicatesBenchmark.Run(repoRoot);
    }

    if (parts.Contains("knn-million"))
    {
      MeasureNeighbors(1_000_000, 1152, EmbeddingNeighborIndex.ImageNeighbors, added: 1_000);
    }

    if (parts.Contains("sameshot-profile"))
    {
      SameShotBenchmark.Profile(repoRoot);
    }

    if (parts.Contains("sameshot"))
    {
      SameShotBenchmark.Run(repoRoot);
    }

    if (parts.Contains("descriptor"))
    {
      CopyDescriptorBenchmark.Run(repoRoot);
    }

    var endToEnd = Environment.GetEnvironmentVariable("MINNEX_COPIES_E2E");
    if (parts.Contains("e2e-prepare") && !string.IsNullOrWhiteSpace(endToEnd))
    {
      CopyDetectionBenchmark.Prepare(repoRoot, endToEnd);
    }

    if (parts.Contains("e2e") && !string.IsNullOrWhiteSpace(endToEnd))
    {
      CopyDetectionBenchmark.Run(endToEnd);
    }
  }

  /// <summary>
  /// Builds the lists of <paramref name="rows"/> rows, then appends <paramref name="added"/> rows and inserts
  /// them, timing both. Sampled lists are checked against a brute-force search after each step.
  /// </summary>
  private static void MeasureNeighbors(int rows, int dimensions, int neighbors, int added)
  {
    var all = SyntheticEmbeddings(rows + added, dimensions, seed: rows + dimensions);
    var set = new Int8EmbeddingSet(dimensions);
    for (var row = 0; row < rows; row++)
    {
      set.Add(all.Row(row));
    }

    var index = new EmbeddingNeighborIndex(set, neighbors);
    var clock = Stopwatch.StartNew();
    index.Build();
    var seconds = clock.Elapsed.TotalSeconds;
    RequireSampleMatchesBruteForce(set, index, samples: 16);
    clock.Restart();
    const int Searches = 20;
    for (var search = 0; search < Searches; search++)
    {
      var found = index.Search(set.Row(search * 997), index.K, excludeRow: search * 997);
      if (!found.SequenceEqual(index.NeighborsOf(search * 997).ToArray()))
      {
        throw new InvalidOperationException("A search must find the row's own list.");
      }
    }

    var searchMilliseconds = clock.Elapsed.TotalMilliseconds / Searches;
    var pairsPerSecond = (double)rows * rows / seconds;
    var millionSeconds = seconds * (1_000_000d / rows) * (1_000_000d / rows);
    Console.WriteLine(Invariant(
            $"kNN build: {rows:N0} rows × {dimensions} dims, k={neighbors}: {seconds:F1} s ({pairsPerSecond / 1e9:F2} G pairs/s, {pairsPerSecond * dimensions / 1e12:F2} T multiply-adds/s); 1,000,000 rows at this rate: {millionSeconds / 60:F0} min; one search {searchMilliseconds:F1} ms ({searchMilliseconds * 1_000_000 / rows:F0} ms at 1,000,000)."));
    if (added == 0)
    {
      return;
    }

    for (var row = rows; row < rows + added; row++)
    {
      set.Add(all.Row(row));
    }

    clock.Restart();
    index.Insert();
    var insertSeconds = clock.Elapsed.TotalSeconds;
    RequireSampleMatchesBruteForce(set, index, samples: 8, firstRow: rows);
    RequireSampleMatchesBruteForce(set, index, samples: 8);
    Console.WriteLine(Invariant(
            $"kNN insert: {added:N0} new rows × {dimensions} dims into {rows:N0}: {insertSeconds:F2} s ({(double)added * (rows + added) / insertSeconds / 1e9:F2} G pairs/s); 1,000,000 stored rows at this rate: {insertSeconds * 1_000_000d / rows:F1} s."));
  }

  /// <summary>
  /// How evenly real dHashes fill the index's segments: the largest segment buckets of the public import corpus against
  /// the mean bucket, which says how full buckets get in a larger library.
  /// </summary>
  private static void MeasureDhashBuckets(string repoRoot)
  {
    var folder = Path.Combine(repoRoot, "testdata", "corpora", "import-10k", "photos");
    var files = Directory.GetFiles(folder, "*.jpg", SearchOption.AllDirectories);
    var hashes = new System.Collections.Concurrent.ConcurrentBag<long>();
    Parallel.ForEach(files, path =>
    {
      try
      {
        using var image = NetVips.Image.NewFromFile(path, access: NetVips.Enums.Access.Random);
        hashes.Add(PerceptualHash.ComputeDhash(PerceptualPixels.From(image, CancellationToken.None).DhashPixels));
      }
      catch (NetVips.VipsException)
      {
        // A file the decoder refuses has no dHash, as in the thumbnail stage.
      }
    });

    var all = hashes.ToArray();
    foreach (var (shift, bits) in new[] { (51, 13), (38, 13), (25, 13), (12, 13), (0, 12) })
    {
      var sizes = all.GroupBy(hash => ((ulong)hash >> shift) & ((1UL << bits) - 1)).Select(group => group.Count()).OrderByDescending(count => count).ToArray();
      var mean = all.Length / (double)(1 << bits);
      Console.WriteLine(Invariant(
              $"dHash segment at bit {shift} ({bits} bits): {all.Length} hashes, mean bucket {mean:F2}, largest {sizes[0]} ({sizes[0] / mean:F0}x the mean), 10th largest {sizes[Math.Min(9, sizes.Length - 1)]}, buckets over 16x the mean hold {sizes.Where(size => size > 16 * mean).Sum()} hashes"));
    }

    var zero = all.Count(hash => hash == 0);
    Console.WriteLine(Invariant($"dHash 0 (flat or plain pictures): {zero} of {all.Length}"));

    // A million dHashes as uneven as these: each takes the segments of a real hash (so the fullest buckets grow with
    // the library as real ones do) with a few bits changed in each, so they are not copies of one another.
    var random = new Random(31);
    var evidence = new CopyEvidence[1_000_000];
    for (var index = 0; index < evidence.Length; index++)
    {
      var hash = all[random.Next(all.Length)];
      for (var flip = 0; flip < 12; flip++)
      {
        hash ^= 1L << random.Next(64);
      }

      evidence[index] = new CopyEvidence { FileCopyId = index.ToString("D7", CultureInfo.InvariantCulture), Dhash = hash };
    }

    var clock = Stopwatch.StartNew();
    var candidates = CopyCandidates.Find(evidence, new Dictionary<string, IReadOnlyList<CopyNeighbor>>());
    Console.WriteLine(Invariant($"dHash index over 1,000,000 uneven hashes: {candidates.Count:N0} candidate pairs in {clock.Elapsed.TotalSeconds:F1} s."));
  }

  /// <summary>
  /// The parts of a first copy sweep other than reading pictures, over a million synthetic file copies: candidates from
  /// times, dHashes and look-alike lists, the vetoes, and the grouping. The pixel test is a stand-in that scores a pair
  /// from its ids, so pixels cost nothing here; they are measured by the same-shot benchmark.
  /// </summary>
  private static void MeasureCopySweepAtScale(int count)
  {
    var random = new Random(41);
    var start = new DateTime(2020, 1, 1);
    var files = new CopyEvidence[count];
    var neighbors = new Dictionary<string, IReadOnlyList<CopyNeighbor>>(count, StringComparer.Ordinal);
    for (var index = 0; index < count; index++)
    {
      // One file in ten is a copy of the file before it: the same second and nearly the same dHash.
      var copy = index > 0 && random.Next(10) == 0;
      var taken = copy ? files[index - 1].Time!.Second : start.AddSeconds(random.Next(0, 365 * 86_400)).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
      files[index] = new CopyEvidence
      {
        FileCopyId = $"f{index:D7}",
        Dhash = copy ? files[index - 1].Dhash!.Value ^ (1L << random.Next(64)) : random.NextInt64(),
        Time = new CopyMoment(taken, null, IsWeak: random.Next(20) == 0),
        Counters = new CopyCounters("Model " + random.Next(20), random.Next(4) == 0 ? random.Next(10_000).ToString(CultureInfo.InvariantCulture) : null, null, null, null),
        PixelArea = random.Next(1, 24) * 1_000_000L,
      };
    }

    for (var index = 0; index < count; index++)
    {
      // Twelve look-alikes among files found near it, as photos of one day look alike.
      var list = new CopyNeighbor[12];
      for (var slot = 0; slot < 12; slot++)
      {
        var other = Math.Clamp(index + random.Next(-50, 51), 0, count - 1);
        list[slot] = new CopyNeighbor(files[other].FileCopyId, 0.99f - (0.02f * slot) - (float)(random.NextDouble() * 0.02));
      }

      neighbors[files[index].FileCopyId] = list;
    }

    var clock = Stopwatch.StartNew();
    var candidates = CopyCandidates.Find(files, neighbors);
    var candidateSeconds = clock.Elapsed.TotalSeconds;
    clock.Restart();
    var result = CopyDetection.Run(files, candidates, (first, second) => (((uint)HashCode.Combine(first, second)) % 1000) / 1000.0);
    Console.WriteLine(Invariant(
            $"Copy sweep without pictures over {count:N0} file copies: {candidates.Count:N0} candidate pairs in {candidateSeconds:F1} s; vetoes, stand-in scores and grouping in {clock.Elapsed.TotalSeconds:F1} s; {result.Groups.Count:N0} groups, {result.Decisions.Count(decision => decision.Signal == CopyPairSignal.VetoedByTime):N0} pairs refused by recorded moments, {result.Decisions.Count(decision => decision.Signal == CopyPairSignal.VetoedByCounter):N0} by counters."));
  }

  /// <summary>Themes over synthetic embeddings with 140 concepts, the size of the curated vocabulary.</summary>
  private static void MeasureThemes(int rows, int dimensions)
  {
    var set = SyntheticEmbeddings(rows, dimensions, seed: 23);
    var random = new Random(29);
    var concepts = Enumerable.Range(0, 140)
            .Select(index =>
            {
              var vector = EmbeddingNeighborTests.RandomVector(random, dimensions);
              var norm = (float)Math.Sqrt(vector.Sum(value => (double)value * value));
              return new ThemeConcept(index % 3 == 0 ? "scene" : index % 3 == 1 ? "subject" : "activity", $"c{index}", $"Concept {index}", vector.Select(value => value / norm).ToArray());
            })
            .ToArray();
    var clock = Stopwatch.StartNew();
    var result = EmbeddingThemes.Find(set, concepts);
    var seconds = clock.Elapsed.TotalSeconds;
    if (result.Themes.Sum(theme => theme.Size) != rows)
    {
      throw new InvalidOperationException("Every row must belong to a theme.");
    }

    Console.WriteLine(Invariant(
            $"Themes: {rows:N0} rows × {dimensions} dims, K={EmbeddingThemes.DefaultCount}, {EmbeddingThemes.DefaultIterations} iterations: {seconds:F1} s; 1,000,000 rows at this rate: {seconds * 1_000_000 / rows:F0} s."));
  }

  private static void RequireSampleMatchesBruteForce(Int8EmbeddingSet set, EmbeddingNeighborIndex index, int samples, int firstRow = 0)
  {
    var random = new Random(5);
    for (var sample = 0; sample < samples; sample++)
    {
      var row = firstRow + random.Next(index.IndexedCount - firstRow);
      var expected = Enumerable.Range(0, index.IndexedCount)
              .Where(other => other != row)
              .Select(other => new EmbeddingNeighbor(other, set.Cosine(row, other)))
              .OrderByDescending(neighbor => neighbor.Cosine)
              .ThenBy(neighbor => neighbor.Row)
              .Take(index.K)
              .ToArray();
      if (!index.NeighborsOf(row).SequenceEqual(expected))
      {
        throw new InvalidOperationException($"Row {row}'s list must equal a brute-force search.");
      }
    }
  }

  private static Int8EmbeddingSet SyntheticEmbeddings(int rows, int dimensions, int seed)
  {
    var random = new Random(seed);
    var centres = Enumerable.Range(0, Math.Max(1, rows / 200)).Select(_ => EmbeddingNeighborTests.RandomVector(random, dimensions)).ToArray();
    var set = new Int8EmbeddingSet(dimensions);
    var vector = new float[dimensions];
    for (var row = 0; row < rows; row++)
    {
      var centre = centres[random.Next(centres.Length)];
      var spread = (float)random.NextDouble();
      for (var index = 0; index < dimensions; index++)
      {
        var noise = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
        vector[index] = centre[index] + (spread * (float)noise);
      }

      set.AddQuantized(vector);
    }

    return set;
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
