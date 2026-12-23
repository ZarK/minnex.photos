using Minnex.Photos.Sidecar;
using NetVips;
using static ReadingsTestSupport;

/// <summary>
/// Raw sharpness: the Laplacian variance on a 256 px grayscale copy. The corpus check measures
/// public images and compares with the reference values the fixture computed from the same files
/// with an independent decoder and resampler.
/// </summary>
internal static class ImageSharpnessTests
{
  public static void Run(string repoRoot)
  {
    LaplacianOfKnownPatterns();
    TooSmallImagesMeasureZero();
    TierAtTheLongSideIsReadAsItIs();
    ResamplingKeepsFlatImagesAndSizes();
    CorpusAgreesWithTheReference(repoRoot);
  }

  private static void LaplacianOfKnownPatterns()
  {
    var flat = Enumerable.Repeat((byte)90, 16 * 12).ToArray();
    Check(ImageSharpness.LaplacianVariance(flat, 16, 12) == 0, "A flat image has no Laplacian variance.");

    // A vertical ramp has a zero Laplacian everywhere inside.
    var ramp = new byte[16 * 12];
    for (var y = 0; y < 12; y++)
    {
      for (var x = 0; x < 16; x++)
      {
        ramp[(y * 16) + x] = (byte)(x * 10);
      }
    }

    Check(ImageSharpness.LaplacianVariance(ramp, 16, 12) == 0, "A linear ramp has a zero Laplacian.");

    // A checkerboard of 0 and 255: each interior Laplacian is ±4 × 255 around 0, so the variance is (4 × 255)².
    var checker = new byte[10 * 10];
    for (var y = 0; y < 10; y++)
    {
      for (var x = 0; x < 10; x++)
      {
        checker[(y * 10) + x] = (byte)((x + y) % 2 == 0 ? 255 : 0);
      }
    }

    CheckClose(ImageSharpness.LaplacianVariance(checker, 10, 10), 1020d * 1020d, 1e-6, "A checkerboard's Laplacian variance is (4 × 255)².");

    // One bright pixel in the middle of 5×5: the 3×3 interior holds −4·v at the centre and v at its four neighbours.
    var dot = new byte[25];
    dot[12] = 100;
    var values = new[] { 0d, 100, 0, 100, -400, 100, 0, 100, 0 };
    var mean = values.Average();
    var variance = values.Select(value => (value - mean) * (value - mean)).Average();
    CheckClose(ImageSharpness.LaplacianVariance(dot, 5, 5), variance, 1e-9, "A single dot must give the population variance of its Laplacian.");
    CheckThrows<ArgumentException>(() => ImageSharpness.LaplacianVariance(new byte[5], 2, 2), "A buffer of the wrong size must be rejected.");
  }

  private static void TooSmallImagesMeasureZero()
  {
    Check(ImageSharpness.LaplacianVariance(new byte[4], 2, 2) == 0, "An image without interior pixels measures 0.");
    Check(ImageSharpness.LaplacianVariance(new byte[30], 30, 1) == 0, "A one-pixel strip measures 0.");
  }

  private static void TierAtTheLongSideIsReadAsItIs()
  {
    // A 256×128 image already at the long side is not resampled: its sharpness is the Laplacian
    // variance of its own luma.
    var width = 256;
    var height = 128;
    var rgb = new byte[width * height * 3];
    var luma = new byte[width * height];
    var random = new Random(5);
    for (var index = 0; index < width * height; index++)
    {
      var (r, g, b) = ((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
      rgb[(index * 3) + 0] = r;
      rgb[(index * 3) + 1] = g;
      rgb[(index * 3) + 2] = b;
      luma[index] = (byte)(((r * 19595) + (g * 38470) + (b * 7471) + 0x8000) >> 16);
    }

    using var image = Image.NewFromMemory(rgb, width, height, 3, Enums.BandFormat.Uchar);
    using var srgb = image.Copy(interpretation: Enums.Interpretation.Srgb);
    var measured = ImageSharpness.Measure(srgb, CancellationToken.None);
    var expected = ImageSharpness.LaplacianVariance(luma, width, height);
    Check(measured == expected, $"A tier at 256 px must be measured on its own luma without resampling; expected {expected}, got {measured}.");
  }

  private static void ResamplingKeepsFlatImagesAndSizes()
  {
    var flat = Enumerable.Repeat((byte)77, 300 * 200).ToArray();
    var down = ImageSharpness.Resample(flat, 300, 200, 256, 171);
    Check(down.Length == 256 * 171 && down.All(value => value == 77), "Reducing a flat image keeps it flat.");
    var up = ImageSharpness.Resample(flat.AsSpan(0, 250 * 200).ToArray(), 250, 200, 256, 205);
    Check(up.Length == 256 * 205 && up.All(value => value == 77), "Enlarging a flat image keeps it flat.");
    var same = new byte[] { 1, 2, 3, 4, 5, 6 };
    Check(ImageSharpness.Resample(same, 3, 2, 3, 2).SequenceEqual(same), "A copy at its own size is not filtered.");
    Check(ImageSharpness.TargetSize(4000, 3000) == (256, 192) && ImageSharpness.TargetSize(3000, 4000) == (192, 256), "The long side becomes 256 px.");
    Check(ImageSharpness.TargetSize(250, 250) == (256, 256) && ImageSharpness.TargetSize(10_000, 10) == (256, 1), "Small images are enlarged, and a side never drops below 1 px.");
  }

  /// <summary>
  /// Measured from the originals (downscaled, and upscaled for the 250 px face photos), both sides
  /// decode with their own libraries; the values must agree closely and order the photos the same
  /// way, which is what percentiles read.
  /// </summary>
  private static void CorpusAgreesWithTheReference(string repoRoot)
  {
    var fixture = ReferenceFixture.Load(repoRoot);
    var measured = new List<double>();
    var expected = new List<double>();
    foreach (var item in fixture.Items.EnumerateArray())
    {
      var rel = item.GetProperty("file").GetString()!;
      TestResources.RequireCorpus(repoRoot, rel.Split('/')[0]);
      var path = Path.Combine(repoRoot, "testdata", "corpora", rel.Replace('/', Path.DirectorySeparatorChar));
      var value = ImageSharpness.Measure(path, CancellationToken.None);
      Check(double.IsFinite(value) && value >= 0, $"{path}: sharpness must be finite and not negative.");
      measured.Add(value);
      expected.Add(item.GetProperty("sharp").GetDouble());
    }

    var errors = measured.Zip(expected, (value, reference) => Math.Abs(value - reference) / Math.Max(1, reference)).Order().ToArray();
    var median = errors[errors.Length / 2];
    var measuredTable = PercentileTable.FromValues(measured);
    var expectedTable = PercentileTable.FromValues(expected);
    var percentileGaps = measured.Zip(expected, (value, reference) => Math.Abs(measuredTable.Percentile(value)!.Value - expectedTable.Percentile(reference)!.Value)).Order().ToArray();
    var rankCorrelation = SpearmanCorrelation(measured, expected);
    Console.WriteLine($"Sharpness against the reference over {errors.Length} public images: median difference {median:P2}, 90th {errors[(int)(errors.Length * 0.9)]:P2}, largest {errors[^1]:P2}, rank correlation {rankCorrelation:F4}, percentile gap p90 {percentileGaps[(int)(percentileGaps.Length * 0.9)]}.");
    Check(median < 0.001 && errors[(int)(errors.Length * 0.9)] < 0.005 && errors[^1] < 0.01, $"Sharpness must agree with the reference to within 0.1% at the median, 0.5% for 90% of photos and 1% for all; got {median:P2}, {errors[(int)(errors.Length * 0.9)]:P2} and {errors[^1]:P2}.");
    Check(rankCorrelation >= 0.9999, $"Sharpness must order photos as the reference does; rank correlation {rankCorrelation:F5}.");
    Check(percentileGaps[^1] <= 1, "Sharpness percentiles must agree with the reference to within 1 point for every photo.");
  }

  private static double SpearmanCorrelation(IReadOnlyList<double> left, IReadOnlyList<double> right)
  {
    static double[] Ranks(IReadOnlyList<double> values)
    {
      var ranks = new double[values.Count];
      var order = Enumerable.Range(0, values.Count).OrderBy(index => values[index]).ToArray();
      for (var rank = 0; rank < order.Length; rank++)
      {
        ranks[order[rank]] = rank;
      }

      return ranks;
    }

    var a = Ranks(left);
    var b = Ranks(right);
    var meanA = a.Average();
    var meanB = b.Average();
    var covariance = a.Zip(b, (x, y) => (x - meanA) * (y - meanB)).Sum();
    return covariance / Math.Sqrt(a.Sum(x => (x - meanA) * (x - meanA)) * b.Sum(y => (y - meanB) * (y - meanB)));
  }
}
