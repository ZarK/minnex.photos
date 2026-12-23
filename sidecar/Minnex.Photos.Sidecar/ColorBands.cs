namespace Minnex.Photos.Sidecar;

/// <summary>
/// The tone bands a colour profile falls in, and the colour match. Each band's upper number is
/// exclusive and is tested on the stored, rounded value. Leaf ids: <c>t:</c> warm or cool,
/// <c>k:1</c> to <c>k:5</c> colour temperature, <c>v:0</c> to <c>v:6</c> vividness, <c>b:1</c> to
/// <c>b:5</c> brightness, <c>y:</c> key, <c>o:</c> contrast, <c>m:bw</c> black and white,
/// <c>r:</c> variety, <c>d:1</c> to <c>d:4</c> dynamic range.
/// </summary>
public static class ColorBands
{
  private static readonly int[] VividnessBreaks = { 15, 33, 45, 59, 82, 109 };
  private static readonly int[] BrightnessBreaks = { 25, 40, 55, 70 };
  private static readonly int[] KelvinBreaks = { 3500, 5000, 6500, 8000 };
  private static readonly double[] RangeBreaks = { 6, 8, 10 };

  /// <summary>The tone leaves of one profile. An unknown kelvin value (a pure black image) has no temperature band.</summary>
  public static IReadOnlyList<string> ToneLeaves(ColorProfile profile)
  {
    ArgumentNullException.ThrowIfNull(profile);
    var leaves = new List<string>(9) { $"t:{profile.Temperature}" };
    if (profile.Kelvin is { } kelvin)
    {
      leaves.Add($"k:{Band(kelvin, KelvinBreaks) + 1}");
    }

    leaves.Add($"v:{Band(profile.Colorfulness, VividnessBreaks)}");
    leaves.Add($"b:{Band(profile.Brightness, BrightnessBreaks) + 1}");
    if (profile.Key is { } key)
    {
      leaves.Add($"y:{key}");
    }

    leaves.Add(profile.Contrast < 15 ? "o:low" : profile.Contrast < 27 ? "o:normal" : "o:high");
    if (profile.BlackAndWhite)
    {
      leaves.Add("m:bw");
    }

    leaves.Add($"r:{profile.Variety}");
    leaves.Add($"d:{Band(profile.DynamicRange, RangeBreaks) + 1}");
    return leaves;
  }

  /// <summary>
  /// True when the profile has a palette colour of 8% or more that is not background, within the
  /// Lab box |dL| &lt;= 25, |da| &lt;= 30, |db| &lt;= 30 and at CIEDE2000 10 or less from the chosen colour.
  /// </summary>
  public static bool MatchesColor(ColorProfile profile, double l, double a, double b)
  {
    ArgumentNullException.ThrowIfNull(profile);
    foreach (var swatch in profile.Palette)
    {
      if (swatch.Share < 8 || swatch.IsBackground
              || Math.Abs(swatch.L - l) > 25 || Math.Abs(swatch.A - a) > 30 || Math.Abs(swatch.B - b) > 30)
      {
        continue;
      }

      if (ColorSpaces.DeltaE00(swatch.L, swatch.A, swatch.B, l, a, b) <= 10)
      {
        return true;
      }
    }

    return false;
  }

  private static int Band(double value, IReadOnlyList<double> breaks)
  {
    for (var index = 0; index < breaks.Count; index++)
    {
      if (value < breaks[index])
      {
        return index;
      }
    }

    return breaks.Count;
  }

  private static int Band(int value, int[] breaks) => Band(value, breaks.Select(limit => (double)limit).ToArray());
}
