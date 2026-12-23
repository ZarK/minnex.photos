namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// The similarity thresholds of one embedding model. Link: two faces may be the same person. Average: the mean
/// similarity two unknown groups need to join. Import naming floor: what recognising a named person in newly
/// imported faces needs.
/// </summary>
public sealed record FaceCalibrationResult(float Link, float Average, long SamePersonPairs, long DifferentPersonPairs)
{
  public const float DefaultLink = 0.40f;
  public const float ImportNamingMinimum = 0.40f;

  public float ImportNamingFloor => Math.Max(Link, ImportNamingMinimum);

  /// <summary>Thresholds for a known link, as a stored calibration gives them.</summary>
  public static FaceCalibrationResult FromLink(float link) => new(link, link - FaceCalibration.AverageBelowLink, 0, 0);
}

/// <summary>
/// Calibrates the link threshold from reference faces: the 99.5th percentile of similarities between faces of
/// different people in different minnex items, plus 0.04, clamped to 0.28..0.60; 0.40 when there are no such pairs.
/// The average threshold is the link less 0.05.
/// </summary>
public static class FaceCalibration
{
  public const double DifferentPersonPercentile = 99.5;
  public const float LinkAbovePercentile = 0.04f;
  public const float MinimumLink = 0.28f;
  public const float MaximumLink = 0.60f;
  public const float AverageBelowLink = 0.05f;

  // Similarities are counted in bins this fine; the percentile is read within its bin, far finer than the 0.04 margin.
  private const int Bins = 1 << 18;

  /// <summary>
  /// Calibrates from reference faces (faces the user named, or that a metadata region names), given as parallel
  /// arrays of face and person. Every pair in different minnex items counts.
  /// </summary>
  public static FaceCalibrationResult Compute(FaceLearningFaces faces, ReadOnlySpan<int> referenceFaces, ReadOnlySpan<int> referencePersons)
  {
    if (referenceFaces.Length != referencePersons.Length)
    {
      throw new ArgumentException("Every reference face needs its person.");
    }

    var refs = referenceFaces.ToArray();
    var persons = referencePersons.ToArray();
    var n = refs.Length;
    var embeddings = faces.Embeddings;
    var items = faces.Item;
    var histogram = new long[Bins];
    long same = 0;
    long different = 0;
    var gate = new object();
    Parallel.For(
            0,
            n,
            () => (Histogram: new long[Bins], Same: 0L, Different: 0L),
            (i, _, local) =>
            {
              var a = refs[i];
              for (var j = i + 1; j < n; j++)
              {
                var b = refs[j];
                if (items[a] == items[b])
                {
                  continue;
                }

                if (persons[i] == persons[j])
                {
                  local.Same++;
                  continue;
                }

                local.Different++;
                local.Histogram[BinOf(embeddings.Cosine(a, b))]++;
              }

              return local;
            },
            local =>
            {
              lock (gate)
              {
                same += local.Same;
                different += local.Different;
                for (var b = 0; b < Bins; b++)
                {
                  histogram[b] += local.Histogram[b];
                }
              }
            });

    if (different == 0)
    {
      return new FaceCalibrationResult(FaceCalibrationResult.DefaultLink, FaceCalibrationResult.DefaultLink - AverageBelowLink, same, 0);
    }

    var percentile = Percentile(histogram, different, DifferentPersonPercentile);
    var link = (float)Math.Clamp(percentile + LinkAbovePercentile, MinimumLink, MaximumLink);
    return new FaceCalibrationResult(link, link - AverageBelowLink, same, different);
  }

  private static int BinOf(float cosine) => Math.Clamp((int)((cosine + 1f) * 0.5f * Bins), 0, Bins - 1);

  // The percentile with linear interpolation between order statistics, as the usual definition gives it, reading
  // each order statistic within its bin as spread evenly across the bin.
  private static double Percentile(long[] histogram, long count, double percentile)
  {
    var rank = percentile / 100 * (count - 1);
    var lower = (long)Math.Floor(rank);
    var fraction = rank - lower;
    var low = OrderStatistic(histogram, lower);
    var high = lower + 1 < count ? OrderStatistic(histogram, lower + 1) : low;
    return low + ((high - low) * fraction);
  }

  private static double OrderStatistic(long[] histogram, long index)
  {
    long seen = 0;
    for (var b = 0; b < histogram.Length; b++)
    {
      var inBin = histogram[b];
      if (index < seen + inBin)
      {
        var position = (index - seen + 0.5) / inBin;
        return ((b + position) / Bins * 2) - 1;
      }

      seen += inBin;
    }

    return 1;
  }
}
