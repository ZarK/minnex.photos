using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Minnex.Photos.Sidecar;

/// <summary>One palette colour: its hex, its share of the pixels in percent (to 0.1), its flags and its Lab (to 0.1).</summary>
/// <param name="Flags">1 for a background colour, 2 for a skin colour.</param>
public sealed record ColorSwatch(
        [property: JsonPropertyName("hex")] string Hex,
        [property: JsonPropertyName("share")] double Share,
        [property: JsonPropertyName("flags")] int Flags,
        [property: JsonPropertyName("l")] double L,
        [property: JsonPropertyName("a")] double A,
        [property: JsonPropertyName("b")] double B)
{
  public const int BackgroundFlag = 1;
  public const int SkinFlag = 2;

  [JsonIgnore]
  public bool IsBackground => (Flags & BackgroundFlag) != 0;
}

/// <summary>
/// The colour of one minnex item from its small thumbnail: a palette in perceptual weight order, the
/// dominant colour with its names, and whole-image tone measures, rounded as the bands read them.
/// </summary>
/// <param name="DominantHsv">Hue in whole degrees, saturation and value to 0.01.</param>
/// <param name="Kelvin">The correlated colour temperature to 50 K; null for a pure black image.</param>
/// <param name="Saturation">Mean HSV saturation in percent.</param>
/// <param name="Brightness">Mean L.</param>
/// <param name="Contrast">Standard deviation of L.</param>
/// <param name="DynamicRange">log2 of the 99th over the 1st percentile of luminance, in EV to 0.1.</param>
/// <param name="Colorfulness">Hasler and Süsstrunk colourfulness.</param>
/// <param name="Variety"><c>monochromatic</c>, <c>limited</c>, <c>moderate</c> or <c>diverse</c>.</param>
/// <param name="Key"><c>high</c>, <c>low</c> or null.</param>
/// <param name="TileColor">The palette's Lab mean weighted by share, shown while the thumbnail loads.</param>
/// <param name="SourceArtifactId">The small thumbnail tier the profile describes.</param>
/// <param name="SourceSha256">The content hash of that tier.</param>
public sealed record ColorProfile(
        [property: JsonPropertyName("algorithm_version")] int AlgorithmVersion,
        [property: JsonPropertyName("palette")] IReadOnlyList<ColorSwatch> Palette,
        [property: JsonPropertyName("dominant")] string Dominant,
        [property: JsonPropertyName("dominant_hsv")] double[] DominantHsv,
        [property: JsonPropertyName("family")] string Family,
        [property: JsonPropertyName("category")] string Category,
        [property: JsonPropertyName("shade")] string Shade,
        [property: JsonPropertyName("hue_segment")] string HueSegment,
        [property: JsonPropertyName("temperature")] string Temperature,
        [property: JsonPropertyName("kelvin")] int? Kelvin,
        [property: JsonPropertyName("saturation")] int Saturation,
        [property: JsonPropertyName("brightness")] int Brightness,
        [property: JsonPropertyName("contrast")] int Contrast,
        [property: JsonPropertyName("dynamic_range")] double DynamicRange,
        [property: JsonPropertyName("colorfulness")] int Colorfulness,
        [property: JsonPropertyName("variety")] string Variety,
        [property: JsonPropertyName("black_and_white")] bool BlackAndWhite,
        [property: JsonPropertyName("key")] string? Key,
        [property: JsonPropertyName("tile_color")] string TileColor,
        [property: JsonPropertyName("source_artifact_id")] string? SourceArtifactId = null,
        [property: JsonPropertyName("source_sha256")] string? SourceSha256 = null);

/// <summary>
/// Analyses the RGB bytes of a small copy of a thumbnail (at most 64 x 64): pixels to Lab, a
/// centre-weighted k-means++ in Lab with k = 7 and 15 iterations seeded from the minnex item id,
/// skin and background weights, clusters merged below CIEDE2000 3, a dominant colour that is not
/// background, and whole-image measures. The same bytes and id always give the same profile:
/// per-pixel Lab, weights and luminance are held as 32-bit floats and the distances as 64-bit,
/// and the random draws come in a fixed order.
/// </summary>
public static class ColorAnalysis
{
  /// <summary>Changes whenever the analysis changes what it produces.</summary>
  public const int AlgorithmVersion = 1;

  /// <summary>The largest side of the copy the analysis reads.</summary>
  public const int AnalysisSize = 64;

  private const int Clusters = 7;
  private const int Iterations = 15;

  private static readonly JsonSerializerOptions DocumentOptions = new()
  {
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public static string Serialize(ColorProfile profile) => JsonSerializer.Serialize(profile, DocumentOptions);

  public static ColorProfile Deserialize(string json) =>
          JsonSerializer.Deserialize<ColorProfile>(json, DocumentOptions) ?? throw new JsonException("The colour profile document is empty.");

  /// <summary>
  /// The seed of the k-means draws for a minnex item: 7, then a = (a x 31 + code) mod 2^32 for each
  /// character (the first UTF-16 unit of each code point).
  /// </summary>
  public static uint SeedOf(string itemId)
  {
    ArgumentNullException.ThrowIfNull(itemId);
    var seed = 7u;
    foreach (var rune in itemId.EnumerateRunes())
    {
      var code = rune.IsBmp ? (uint)rune.Value : char.ConvertFromUtf32(rune.Value)[0];
      seed = unchecked(seed * 31 + code);
    }

    return seed;
  }

  /// <summary>Analyses <paramref name="rgb"/>, three bytes per pixel, row by row.</summary>
  public static ColorProfile Analyze(ReadOnlySpan<byte> rgb, int width, int height, uint seed)
  {
    if (width <= 0 || height <= 0 || rgb.Length != checked(width * height * 3))
    {
      throw new ArgumentException($"Expected {width} x {height} RGB pixels.", nameof(rgb));
    }

    var n = width * height;
    var lab = new float[n * 3];
    var weight = new float[n];
    var centrality = new float[n];
    var edge = new bool[n];
    var luminance = new float[n];
    double x0 = 0, y0 = 0, z0 = 0, rg = 0, yb = 0, rg2 = 0, yb2 = 0, saturationSum = 0, lSum = 0, l2Sum = 0, chromaSum = 0;
    var xDivisor = width - 1 == 0 ? 1 : width - 1;
    var yDivisor = height - 1 == 0 ? 1 : height - 1;
    for (var i = 0; i < n; i++)
    {
      int r = rgb[i * 3], g = rgb[i * 3 + 1], b = rgb[i * 3 + 2];
      var xyz = ColorSpaces.RgbToXyz(r, g, b);
      var (l, a, bb) = ColorSpaces.XyzToLab(xyz);
      lab[i * 3] = (float)l;
      lab[i * 3 + 1] = (float)a;
      lab[i * 3 + 2] = (float)bb;
      var x = (double)(i % width) / xDivisor - 0.5;
      var y = Math.Floor((double)i / width) / yDivisor - 0.5;
      // Centre-biased Gaussian; the outer tenth on every side counts as edge.
      centrality[i] = (float)Math.Exp(-(x * x + y * y) / (2 * 0.3 * 0.3));
      edge[i] = Math.Abs(x) > 0.4 || Math.Abs(y) > 0.4;
      var (_, s, _) = ColorSpaces.RgbToHsv(r, g, b);
      weight[i] = (float)(centrality[i] * (1 + s * 0.5));
      var (xx, yy, zz) = xyz;
      x0 += xx;
      y0 += yy;
      z0 += zz;
      luminance[i] = (float)yy;
      double redGreen = r - g;
      var yellowBlue = 0.5 * (r + g) - b;
      rg += redGreen;
      yb += yellowBlue;
      rg2 += redGreen * redGreen;
      yb2 += yellowBlue * yellowBlue;
      saturationSum += s;
      lSum += l;
      l2Sum += l * l;
      chromaSum += ColorSpaces.Hypot(a, bb);
    }

    var centres = Cluster(lab, weight, n, seed);
    var assignment = Assign(lab, weight, n, centres);
    var clusters = Describe(centres, assignment, centrality, edge, n);

    // Clusters that ended up the same colour merge into the larger one.
    var merged = new List<ClusterColor>();
    foreach (var cluster in clusters.OrderByDescending(cluster => cluster.Share))
    {
      var same = merged.FirstOrDefault(kept => ColorSpaces.DeltaE00(kept.L, kept.A, kept.B, cluster.L, cluster.A, cluster.B) < 3);
      if (same is null)
      {
        merged.Add(cluster);
      }
      else
      {
        same.Share += cluster.Share;
        same.Weight += cluster.Weight;
      }
    }

    var palette = merged.OrderByDescending(cluster => cluster.Weight).ToList();
    var dominant = palette.FirstOrDefault(cluster => !cluster.Background) ?? palette[0];

    var meanRedGreen = rg / n;
    var meanYellowBlue = yb / n;
    var colorfulness = Math.Sqrt(Math.Max(0, rg2 / n - meanRedGreen * meanRedGreen) + Math.Max(0, yb2 / n - meanYellowBlue * meanYellowBlue))
            + 0.3 * ColorSpaces.Hypot(meanRedGreen, meanYellowBlue);
    var lMean = lSum / n;
    var lDeviation = Math.Sqrt(Math.Max(0, l2Sum / n - lMean * lMean));
    Array.Sort(luminance);
    var lightness = new float[n];
    for (var i = 0; i < n; i++)
    {
      lightness[i] = lab[i * 3];
    }

    Array.Sort(lightness);
    double Quantile(float[] sorted, double p) => sorted[Math.Min(n - 1, (int)Math.Floor(p * (n - 1)))];
    var floor = 1d / 255 / 12.92;
    var range = Math.Log2((Quantile(luminance, 0.99) + floor) / (Quantile(luminance, 0.01) + floor));
    var chroma = chromaSum / n;
    // Black and white: next to no chroma anywhere. Toned photos cannot be told from warm dim scenes by chroma.
    var blackAndWhite = chroma < 3.5 && colorfulness < 9;
    var categories = palette.Where(cluster => cluster.Share >= 0.05).Select(cluster => cluster.Category).Distinct().Count();
    var variety = categories <= 1 ? "monochromatic" : categories == 2 ? "limited" : categories <= 4 ? "moderate" : "diverse";
    var key = lMean > 68 && Quantile(lightness, 0.1) > 42 ? "high" : lMean < 32 && Quantile(lightness, 0.9) < 62 ? "low" : null;

    var swatches = palette
            .Select(cluster => new ColorSwatch(cluster.Hex, ColorSpaces.Round(cluster.Share * 1000) / 10, (cluster.Background ? ColorSwatch.BackgroundFlag : 0) | (cluster.Skin ? ColorSwatch.SkinFlag : 0), cluster.L, cluster.A, cluster.B))
            .ToArray();
    return new ColorProfile(
            AlgorithmVersion,
            swatches,
            dominant.Hex,
            dominant.Hsv,
            ColorNames.Families[dominant.Category],
            dominant.Category,
            dominant.Shade,
            ColorNames.HueSegment(dominant.Category, dominant.Hsv[0]),
            ColorNames.Temperature(dominant.Hsv[0], dominant.Hsv[1]),
            Kelvin(x0, y0, z0),
            (int)ColorSpaces.Round(saturationSum / n * 100),
            (int)ColorSpaces.Round(lMean),
            (int)ColorSpaces.Round(lDeviation),
            ColorSpaces.Round(range * 10) / 10,
            (int)ColorSpaces.Round(colorfulness),
            variety,
            blackAndWhite,
            key,
            TileColor(swatches));
  }

  /// <summary>
  /// The colour a tile shows while its thumbnail loads: the palette's Lab mean weighted by share,
  /// as sRGB hex; black for an empty palette.
  /// </summary>
  public static string TileColor(IReadOnlyList<ColorSwatch> palette)
  {
    ArgumentNullException.ThrowIfNull(palette);
    double l = 0, a = 0, b = 0, total = 0;
    foreach (var swatch in palette)
    {
      l += swatch.L * swatch.Share;
      a += swatch.A * swatch.Share;
      b += swatch.B * swatch.Share;
      total += swatch.Share;
    }

    var (red, green, blue) = total == 0 ? (0, 0, 0) : ColorSpaces.LabToRgb(l / total, a / total, b / total);
    return ColorSpaces.Hex(red, green, blue);
  }

  /// <summary>McCamy's correlated colour temperature of summed XYZ, clamped to 1,500 to 15,000 K in steps of 50; null for black.</summary>
  public static int? Kelvin(double x, double y, double z)
  {
    var sum = x + y + z;
    if (sum == 0)
    {
      return null;
    }

    var n = (x / sum - 0.332) / (0.1858 - y / sum);
    var cct = 449 * Math.Pow(n, 3) + 3525 * Math.Pow(n, 2) + 6823.3 * n + 5520.33;
    return (int)(ColorSpaces.Round(Math.Min(15000, Math.Max(1500, cct)) / 50) * 50);
  }

  /// <summary>Weighted k-means++ seeding in Lab, then the draws that pick each next centre.</summary>
  private static List<double[]> Cluster(float[] lab, float[] weight, int n, uint seed)
  {
    var k = Math.Min(Clusters, n);
    var state = seed == 0 ? 1u : seed;
    double Draw()
    {
      state = unchecked(state * 1664525u + 1013904223u);
      return state / 4294967296d;
    }

    var centres = new List<double[]>(k);
    var nearest = new double[n];
    Array.Fill(nearest, double.PositiveInfinity);
    var pick = (int)Math.Floor(Draw() * n);
    for (var c = 0; c < k; c++)
    {
      var centre = new double[] { lab[pick * 3], lab[pick * 3 + 1], lab[pick * 3 + 2] };
      centres.Add(centre);
      var total = 0d;
      for (var i = 0; i < n; i++)
      {
        var d = Square(lab[i * 3] - centre[0]) + Square(lab[i * 3 + 1] - centre[1]) + Square(lab[i * 3 + 2] - centre[2]);
        if (d < nearest[i])
        {
          nearest[i] = d;
        }

        total += nearest[i] * weight[i];
      }

      var target = Draw() * total;
      pick = n - 1;
      for (var i = 0; i < n; i++)
      {
        target -= nearest[i] * weight[i];
        if (target <= 0)
        {
          pick = i;
          break;
        }
      }
    }

    return centres;
  }

  /// <summary>Fifteen rounds: each pixel to its nearest centre (ties to the lower centre), each centre to its pixels' weighted mean.</summary>
  private static byte[] Assign(float[] lab, float[] weight, int n, List<double[]> centres)
  {
    var assignment = new byte[n];
    var sums = new double[centres.Count * 4];
    for (var round = 0; round < Iterations; round++)
    {
      Array.Clear(sums);
      for (var i = 0; i < n; i++)
      {
        var best = 0;
        var bestDistance = double.PositiveInfinity;
        for (var c = 0; c < centres.Count; c++)
        {
          var centre = centres[c];
          var d = Square(lab[i * 3] - centre[0]) + Square(lab[i * 3 + 1] - centre[1]) + Square(lab[i * 3 + 2] - centre[2]);
          if (d < bestDistance)
          {
            bestDistance = d;
            best = c;
          }
        }

        assignment[i] = (byte)best;
        sums[best * 4] += (double)lab[i * 3] * weight[i];
        sums[best * 4 + 1] += (double)lab[i * 3 + 1] * weight[i];
        sums[best * 4 + 2] += (double)lab[i * 3 + 2] * weight[i];
        sums[best * 4 + 3] += weight[i];
      }

      for (var c = 0; c < centres.Count; c++)
      {
        var total = sums[c * 4 + 3];
        if (total != 0)
        {
          centres[c] = new[] { sums[c * 4] / total, sums[c * 4 + 1] / total, sums[c * 4 + 2] / total };
        }
      }
    }

    return assignment;
  }

  private static List<ClusterColor> Describe(List<double[]> centres, byte[] assignment, float[] centrality, bool[] edge, int n)
  {
    var counts = new int[centres.Count];
    var centralitySums = new double[centres.Count];
    var edges = new int[centres.Count];
    for (var i = 0; i < n; i++)
    {
      var c = assignment[i];
      counts[c]++;
      centralitySums[c] += centrality[i];
      edges[c] += edge[i] ? 1 : 0;
    }

    var clusters = new List<ClusterColor>(centres.Count);
    for (var c = 0; c < centres.Count; c++)
    {
      if (counts[c] == 0)
      {
        continue;
      }

      var centre = centres[c];
      var (r, g, b) = ColorSpaces.LabToRgb(centre[0], centre[1], centre[2]);
      var (h, s, v) = ColorSpaces.RgbToHsv(r, g, b);
      var share = (double)counts[c] / n;
      var skin = h >= 10 && h <= 40 && s >= 0.3 && s <= 0.7 && v >= 0.5 && v <= 0.9;
      var background = share >= 0.2 && s < 0.25 && (double)edges[c] / counts[c] > 0.45;
      var clusterWeight = counts[c] * (centralitySums[c] / counts[c]) * (1 + s * 0.5) * (skin ? 0.3 : 1) * (background ? 0.5 : 1);
      var (shade, category) = ColorNames.Shade(h, s, v);
      clusters.Add(new ClusterColor
      {
        Hex = ColorSpaces.Hex(r, g, b),
        L = ColorSpaces.Round(centre[0] * 10) / 10,
        A = ColorSpaces.Round(centre[1] * 10) / 10,
        B = ColorSpaces.Round(centre[2] * 10) / 10,
        Hsv = new[] { ColorSpaces.Round(h), ColorSpaces.Round(s * 100) / 100, ColorSpaces.Round(v * 100) / 100 },
        Share = share,
        Weight = clusterWeight,
        Skin = skin,
        Background = background,
        Shade = shade,
        Category = category,
      });
    }

    return clusters;
  }

  private static double Square(double value) => value * value;

  private sealed class ClusterColor
  {
    public required string Hex { get; init; }
    public required double L { get; init; }
    public required double A { get; init; }
    public required double B { get; init; }
    public required double[] Hsv { get; init; }
    public required double Share { get; set; }
    public required double Weight { get; set; }
    public required bool Skin { get; init; }
    public required bool Background { get; init; }
    public required string Shade { get; init; }
    public required string Category { get; init; }
  }
}
