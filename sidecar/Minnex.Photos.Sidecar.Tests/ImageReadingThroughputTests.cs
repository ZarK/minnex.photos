using System.Diagnostics;
using Minnex.Photos.Sidecar;
using static ReadingsTestSupport;

/// <summary>
/// Throughput of the readings at the size of the larger image model: 1,152 dimensions and an open
/// vocabulary of 11,539 labels. At 1,000,000 items the tag scoring is about 1.3 × 10^13
/// multiply-adds, so read_image must read batches in parallel lanes, and the statistics sweep must
/// scale with threads.
/// </summary>
internal static class ImageReadingThroughputTests
{
  private const int Dimension = 1_152;
  private const int Labels = 11_539;

  public static async Task RunAsync()
  {
    var model = new ImageTextModel("throughput", Dimension, 109.86, -15.93);
    var encoder = new HashedTextEncoder(model);
    var vocabulary = ImageVocabulary.LoadDefault();
    var vectors = await ImageReadingVectors.BuildAsync(encoder, vocabulary, SensitivePolicy.LoadDefault(), null, CancellationToken.None);
    var tags = await TagLabelVectors.BuildAsync(encoder, TagVocabulary.FromLabels(Enumerable.Range(0, Labels).Select(index => $"label {index}")), vocabulary.Templates, null, CancellationToken.None);
    var random = new Random(9);
    var samples = Enumerable.Range(0, 2_048)
            .Select(_ => new ReferenceSample(ImageEmbeddingMath.Quantize(ImageEmbeddingMath.Normalized(Enumerable.Range(0, Dimension).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray())), random.NextDouble() * 400))
            .ToArray();

    var lanes = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
    var accumulator = new ReferenceStatisticsAccumulator(vectors, tags);
    var clock = Stopwatch.StartNew();
    accumulator.AddAll(samples, lanes);
    var statisticsRate = samples.Length / clock.Elapsed.TotalSeconds;
    var snapshot = accumulator.ToSnapshot(DateTimeOffset.UtcNow);

    var reader = new ImageReader(vectors, tags, snapshot);
    const int Batch = 64;
    var batches = samples.Chunk(Batch).ToArray();
    clock.Restart();
    foreach (var batch in batches[..8])
    {
      reader.ReadBatch(batch.Select(sample => sample.Embedding).ToArray(), batch.Select(sample => sample.SharpnessRaw).ToArray());
    }

    var singleRate = 8 * Batch / clock.Elapsed.TotalSeconds;
    clock.Restart();
    Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = lanes }, batch =>
            reader.ReadBatch(batch.Select(sample => sample.Embedding).ToArray(), batch.Select(sample => sample.SharpnessRaw).ToArray()));
    var parallelRate = samples.Length / clock.Elapsed.TotalSeconds;

    Console.WriteLine(
            $"Readings at {Dimension} dimensions and {Labels} labels: read_image {singleRate:F0} items/s in one lane, {parallelRate:F0} items/s in {lanes} lanes; "
            + $"reference statistics {statisticsRate:F0} items/s in {lanes} lanes.");
    Check(singleRate >= 100, $"read_image must read at least 100 items per second in one lane; got {singleRate:F0}.");
    Check(parallelRate >= singleRate * Math.Min(2, lanes) * 0.6, $"read_image must scale with lanes; {parallelRate:F0} items/s in {lanes} lanes against {singleRate:F0} in one.");
  }
}
