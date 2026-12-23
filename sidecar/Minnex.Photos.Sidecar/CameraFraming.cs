namespace Minnex.Photos.Sidecar;

/// <summary>A camera model's 1x framing: the 35 mm equivalent its main lens shows as 1x.</summary>
/// <param name="Source"><c>measured</c> from the library's photos, or <c>known</c> for a model with too few of them.</param>
/// <param name="SampleCount">The model's main-lens photos with a 35 mm value.</param>
public sealed record CameraFraming(string Model, int Framing, int SampleCount, string Source);

/// <summary>
/// The 1x framing of each camera model, measured over the library, and the zoom step of a photo.
/// The framing is keyed by the model after the make is removed, so different makes with one model
/// name share it. It is recomputed for a model when its photos arrive, change or leave.
/// </summary>
public static class CameraFramings
{
  public const string Measured = "measured";
  public const string Known = "known";

  /// <summary>Below this many main-lens photos, a model with a known framing takes the known one.</summary>
  public const int MinimumMeasuredSamples = 5;

  /// <summary>The known 1x framing of a model: the first known pattern found in it; null when none matches.</summary>
  public static int? KnownFraming(string? model)
  {
    if (string.IsNullOrEmpty(model))
    {
      return null;
    }

    foreach (var (pattern, framing) in CaptureProfileTables.KnownMainFraming)
    {
      if (pattern.IsMatch(model))
      {
        return framing;
      }
    }

    return null;
  }

  /// <summary>
  /// The 1x framing of one model from the histogram of its main-lens 35 mm values: the known
  /// framing when there are fewer than <see cref="MinimumMeasuredSamples"/> photos and one is
  /// known; otherwise the smallest value whose count is at least half the count of the most
  /// common value. Null for an empty histogram: a model without a main-lens photo has no framing.
  /// </summary>
  public static CameraFraming? Framing(string model, IReadOnlyDictionary<int, int> histogram)
  {
    ArgumentNullException.ThrowIfNull(histogram);
    var total = histogram.Values.Sum();
    if (total == 0)
    {
      return null;
    }

    if (total < MinimumMeasuredSamples && KnownFraming(model) is { } known)
    {
      return new CameraFraming(model, known, total, Known);
    }

    var most = histogram.Values.Max();
    var framing = histogram.Where(entry => entry.Value >= most * 0.5).Min(entry => entry.Key);
    return new CameraFraming(model, framing, total, Measured);
  }

  /// <summary>The histograms of main-lens 35 mm values per model over the given profiles.</summary>
  public static IReadOnlyDictionary<string, Dictionary<int, int>> Histograms(IEnumerable<CaptureProfile> profiles)
  {
    ArgumentNullException.ThrowIfNull(profiles);
    var byModel = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
    foreach (var profile in profiles)
    {
      if (profile.LensClass != CaptureProfiles.Main || profile.Focal35mm is not { } focal || profile.Model is not { } model)
      {
        continue;
      }

      if (!byModel.TryGetValue(model, out var histogram))
      {
        histogram = new Dictionary<int, int>();
        byModel[model] = histogram;
      }

      histogram[focal] = histogram.GetValueOrDefault(focal) + 1;
    }

    return byModel;
  }

  /// <summary>The 1x framing of every model that has main-lens photos with a 35 mm value.</summary>
  public static IReadOnlyDictionary<string, CameraFraming> Measure(IEnumerable<CaptureProfile> profiles) =>
          Histograms(profiles)
                  .Select(entry => Framing(entry.Key, entry.Value))
                  .Where(framing => framing is not null)
                  .ToDictionary(framing => framing!.Model, framing => framing!, StringComparer.Ordinal);

  /// <summary>
  /// The zoom step as phones show it: the 35 mm value over the model's 1x framing, snapped to 0.5,
  /// 1, 2, 3, 5 or 10 (10 and closer) at the breaks 0.75, 1.4, 2.5, 4 and 7.
  /// </summary>
  public static double ZoomStep(double focal35mm, double framing)
  {
    var zoom = focal35mm / framing;
    return zoom < 0.75 ? 0.5 : zoom < 1.4 ? 1 : zoom < 2.5 ? 2 : zoom < 4 ? 3 : zoom < 7 ? 5 : 10;
  }

  /// <summary>The zoom step of a back-camera photo; null without a 35 mm value, a back side or a framing for its model.</summary>
  public static double? ZoomStep(CaptureProfile profile, IReadOnlyDictionary<string, CameraFraming> framings)
  {
    ArgumentNullException.ThrowIfNull(profile);
    ArgumentNullException.ThrowIfNull(framings);
    return profile is { Side: CaptureProfiles.Back, Focal35mm: { } focal, Model: { } model } && framings.TryGetValue(model, out var framing)
        ? ZoomStep(focal, framing.Framing)
        : null;
  }
}
