using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// Colour analysis against the results of an independent reference implementation on the same
/// 64 px RGB bytes, and the rules the reference results alone do not show.
/// </summary>
internal static class ColorAnalysisTests
{
  public static void Run(string repoRoot)
  {
    MatchesTheReferenceResults(repoRoot);
    TheSameInputGivesTheSameProfile();
    UniformGreyIsOneNeutralLowContrastColour();
    PureBlackHasNoKelvin();
    DimWarmScenesAreNotBlackAndWhite();
    NamesFollowTheShadeTable();
    ColourMatchUsesShareBackgroundAndDistance();
    TileColourIsThePaletteMean();
    ReadsTheSmallTierIntoA64PixelCopy();
    SeedsComeFromTheItemId();
  }

  private static void MatchesTheReferenceResults(string repoRoot)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "expected", "color", "reference-results.json")));
    var synthetic = Synthetic().ToDictionary(item => $"synthetic-{item.Name}", item => item.Rgb, StringComparer.Ordinal);
    var corpus = 0;
    foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
    {
      var name = item.GetProperty("name").GetString()!;
      byte[] rgb;
      if (item.GetProperty("source").GetString() is { } source)
      {
        using var image = Image.NewFromFile(Path.Combine(repoRoot, "testdata", "corpora", source.Replace('/', Path.DirectorySeparatorChar)));
        rgb = ColorThumbnailPixels.From(image).Rgb;
        corpus++;
      }
      else
      {
        rgb = synthetic[name];
      }

      Require(Convert.ToHexString(SHA256.HashData(rgb)).ToLowerInvariant() == item.GetProperty("input_sha256").GetString(), $"The 64 px input of {name} changed; the reference results describe other bytes.");
      var profile = ColorAnalysis.Analyze(rgb, item.GetProperty("width").GetInt32(), item.GetProperty("height").GetInt32(), ColorAnalysis.SeedOf(item.GetProperty("id").GetString()!));
      var expected = item.GetProperty("expected");
      var palette = profile.Palette.Select(swatch => new object[] { swatch.Hex, swatch.Share, swatch.Flags, swatch.L, swatch.A, swatch.B });
      void Same(string field, object? actual) => Require(
              JsonSerializer.Serialize(actual) == expected.GetProperty(field).GetRawText().Replace(" ", string.Empty).Replace("\n", string.Empty),
              $"{name}: {field} is {JsonSerializer.Serialize(actual)}, the reference says {expected.GetProperty(field).GetRawText()}.");
      Same("palette", palette);
      Same("dominant", profile.Dominant);
      Same("dominant_hsv", profile.DominantHsv);
      Same("category", profile.Category);
      Same("shade", profile.Shade);
      Same("temperature", profile.Temperature);
      Same("kelvin", profile.Kelvin);
      Same("saturation", profile.Saturation);
      Same("brightness", profile.Brightness);
      Same("contrast", profile.Contrast);
      Same("dynamic_range", profile.DynamicRange);
      Same("colorfulness", profile.Colorfulness);
      Same("variety", profile.Variety);
      Same("black_and_white", profile.BlackAndWhite);
      Same("key", profile.Key);
    }

    Require(corpus >= 20 && synthetic.Count >= 12, $"The reference results should cover corpus and synthetic inputs; got {corpus} corpus inputs.");
  }

  private static void TheSameInputGivesTheSameProfile()
  {
    var (_, width, height, rgb) = Synthetic().Single(item => item.Name == "noise");
    var first = ColorAnalysis.Serialize(ColorAnalysis.Analyze(rgb, width, height, ColorAnalysis.SeedOf("minnex-item-1")));
    var second = ColorAnalysis.Serialize(ColorAnalysis.Analyze(rgb, width, height, ColorAnalysis.SeedOf("minnex-item-1")));
    Require(first == second, "Analysing the same thumbnail twice gives byte-identical profiles.");
    Require(ColorAnalysis.Serialize(ColorAnalysis.Deserialize(first)) == first, "A stored profile reads back as it was written.");
    Require(ColorAnalysis.Serialize(ColorAnalysis.Analyze(rgb, width, height, ColorAnalysis.SeedOf("minnex-item-2"))) != first, "Another item id seeds other draws.");
  }

  private static void UniformGreyIsOneNeutralLowContrastColour()
  {
    var (_, width, height, rgb) = Synthetic().Single(item => item.Name == "grey");
    var grey = ColorAnalysis.Analyze(rgb, width, height, 1);
    Require(grey is { Category: "gray", Family: "neutral", BlackAndWhite: true, Variety: "monochromatic", HueSegment: "gray", Temperature: "neutral" }, $"Uniform grey is one neutral black-and-white colour; got {ColorAnalysis.Serialize(grey)}.");
    Require(ColorBands.ToneLeaves(grey).Contains("o:low") && ColorBands.ToneLeaves(grey).Contains("r:monochromatic") && ColorBands.ToneLeaves(grey).Contains("m:bw"), "It has low contrast, one colour and black and white.");
    Require(grey.Palette.Count == 1 && grey.Palette[0].Share == 100, "Identical centres merge into one palette colour of 100%.");
  }

  private static void PureBlackHasNoKelvin()
  {
    var (_, width, height, rgb) = Synthetic().Single(item => item.Name == "black");
    var black = ColorAnalysis.Analyze(rgb, width, height, 1);
    Require(black.Kelvin is null && black.Category == "black", "A pure black image has no kelvin value.");
    Require(!ColorBands.ToneLeaves(black).Any(leaf => leaf.StartsWith("k:", StringComparison.Ordinal)), "Without kelvin there is no colour temperature band.");
    Require(ColorAnalysis.Serialize(black).Contains("\"kelvin\"", StringComparison.Ordinal) is false, "The stored profile leaves the unknown kelvin out.");
  }

  private static void DimWarmScenesAreNotBlackAndWhite()
  {
    var (_, width, height, rgb) = Synthetic().Single(item => item.Name == "dim-warm");
    var warm = ColorAnalysis.Analyze(rgb, width, height, 1);
    Require(!warm.BlackAndWhite && warm.Temperature == "warm", $"A dim warm scene is not black and white; got {ColorAnalysis.Serialize(warm)}.");
    var json = ColorAnalysis.Serialize(warm);
    Require(!json.Contains("sepia", StringComparison.OrdinalIgnoreCase), "No toned or sepia value exists.");
  }

  private static void NamesFollowTheShadeTable()
  {
    Require(ColorNames.Shades.Count == 44 && ColorNames.Categories.Count == 12 && ColorNames.Shades.Select(shade => shade.Category).Distinct().Count() == 12, "44 shades over 12 categories, each with at least one shade.");
    Require(ColorNames.Shade(12, 0.55, 0.9) == ("salmon", "pink"), "A salmon in the red hues is named pink by its shade.");
    Require(ColorNames.Shade(205, 0.6, 0.9).Shade is "sky" or "azure" && ColorNames.Shade(205, 0.6, 0.9).Category == "blue", "A bright blue is a named blue.");
    var muted = ColorNames.Shade(100, 0.3, 0.35);
    Require(muted.Category == "green" && ColorNames.Shades.Any(shade => shade.Id == muted.Shade && shade.Category == "green"), "A muted colour between the ranges takes the nearest shade of its own category.");
    Require(ColorNames.Category(30, 0.6, 0.4) == "brown" && ColorNames.Category(30, 0.1, 0.9) == "white" && ColorNames.Category(200, 0.5, 0.1) == "black", "Neutrals are tested first, then brown, then hue.");
    Require(ColorNames.ShadeLabel("green_other") == "Other green" && ColorNames.ShadeLabel("sky") == "Sky Blue", "Shade labels, and 'Other <category>' for a category without a shade.");
    Require(ColorNames.Temperature(20, 0.5) == "warm" && ColorNames.Temperature(200, 0.5) == "cool" && ColorNames.Temperature(100, 0.5) == "neutral" && ColorNames.Temperature(300, 0.5) == "cool" && ColorNames.Temperature(20, 0.05) == "neutral", "Warm, cool and neutral by hue.");
    Require(ColorNames.HueSegment("blue", 215) == "21" && ColorNames.HueSegment("gray", 215) == "gray", "Hue segments of 10 degrees and the neutrals.");
    Require(Math.Abs(ColorSpaces.DeltaE00(50, 2.6772, -79.7751, 50, 0, -82.7485) - 2.0425) < 1e-4, "CIEDE2000 matches the published test pair.");
  }

  private static void ColourMatchUsesShareBackgroundAndDistance()
  {
    var target = (L: 60d, A: 20d, B: 30d);
    double LightnessAt(double distance)
    {
      double low = 0, high = 25;
      for (var i = 0; i < 200; i++)
      {
        var middle = (low + high) / 2;
        if (ColorSpaces.DeltaE00(target.L + middle, target.A, target.B, target.L, target.A, target.B) <= distance)
        {
          low = middle;
        }
        else
        {
          high = middle;
        }
      }

      return target.L + low;
    }

    ColorProfile With(double share, int flags, double l) => new(
            1, new[] { new ColorSwatch("#000000", share, flags, l, target.A, target.B) }, "#000000", new[] { 0d, 0, 0 }, "chromatic", "red", "coral", "0", "warm", 5000, 0, 0, 0, 0, 0, "limited", false, null, "#000000");
    var atTen = LightnessAt(10);
    Require(ColorBands.MatchesColor(With(8.0, 0, atTen), target.L, target.A, target.B), "A share of 8.0% at CIEDE2000 10.0 matches.");
    Require(!ColorBands.MatchesColor(With(7.9, 0, atTen), target.L, target.A, target.B), "A share of 7.9% does not.");
    Require(!ColorBands.MatchesColor(With(8.0, 0, LightnessAt(10.1)), target.L, target.A, target.B), "CIEDE2000 10.1 does not.");
    Require(!ColorBands.MatchesColor(With(50, ColorSwatch.BackgroundFlag, target.L), target.L, target.A, target.B), "A background colour never matches.");
  }

  private static void TileColourIsThePaletteMean()
  {
    var palette = new[] { new ColorSwatch("#ffffff", 50, 0, 100, 0, 0), new ColorSwatch("#000000", 50, 0, 0, 0, 0) };
    Require(ColorAnalysis.TileColor(palette) == ColorSpaces.Hex(ColorSpaces.LabToRgb(50, 0, 0).R, ColorSpaces.LabToRgb(50, 0, 0).G, ColorSpaces.LabToRgb(50, 0, 0).B), "The tile colour is the share-weighted Lab mean.");
    var (_, width, height, rgb) = Synthetic().Single(item => item.Name == "grey");
    Require(ColorAnalysis.Analyze(rgb, width, height, 1).TileColor == "#808080", "A grey photo's tile is its grey.");
  }

  private static void ReadsTheSmallTierIntoA64PixelCopy()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "color-tier", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var jpeg = Path.Combine(root, "small.jpg");
      using (var tier = Image.Black(256, 171) + new[] { 40d, 120d, 200d })
      {
        tier.Cast(Enums.BandFormat.Uchar).Jpegsave(jpeg, q: 82);
      }

      var pixels = ColorThumbnailPixels.Read(jpeg);
      Require(pixels is { Width: 64, Height: 43 } && pixels.Rgb.Length == 64 * 43 * 3, $"A 256 x 171 tier fits 64 x 43; got {pixels.Width} x {pixels.Height}.");
      Require(Math.Abs(pixels.Rgb[0] - 40) <= 2 && Math.Abs(pixels.Rgb[1] - 120) <= 2 && Math.Abs(pixels.Rgb[2] - 200) <= 2, "The pixels keep their colour in RGB order.");

      var png = Path.Combine(root, "small.png");
      using (var transparent = (Image.Black(100, 256, bands: 4)).Cast(Enums.BandFormat.Uchar))
      {
        transparent.Copy(interpretation: Enums.Interpretation.Srgb).Pngsave(png);
      }

      var flattened = ColorThumbnailPixels.Read(png);
      Require(flattened is { Width: 25, Height: 64 } && flattened.Rgb.All(value => value == 255), "A transparent tier is flattened on white and keeps its shape.");

      var grey = Path.Combine(root, "grey.jpg");
      using (var mono = Image.Black(64, 64) + 90)
      {
        mono.Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Bw).Jpegsave(grey);
      }

      Require(ColorThumbnailPixels.Read(grey).Rgb.Length == 64 * 64 * 3, "A greyscale tier becomes three RGB bands.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void SeedsComeFromTheItemId()
  {
    Require(ColorAnalysis.SeedOf("abc") == 304891u && ColorAnalysis.SeedOf(string.Empty) == 7u, "The seed is 7, then a x 31 + code for each character.");
    Require(ColorAnalysis.SeedOf(new string('z', 40)) == ColorAnalysis.SeedOf(new string('z', 40)), "The seed wraps at 2^32 and is stable.");
  }

  /// <summary>Synthetic 64 px inputs whose reference results are recorded; each is made the same way every time.</summary>
  internal static IEnumerable<(string Name, int Width, int Height, byte[] Rgb)> Synthetic()
  {
    yield return ("grey", 64, 64, Fill(64, 64, (x, y) => (128, 128, 128)));
    yield return ("black", 64, 48, Fill(64, 48, (x, y) => (0, 0, 0)));
    yield return ("white", 64, 64, Fill(64, 64, (x, y) => (255, 255, 255)));
    yield return ("split", 64, 64, Fill(64, 64, (x, y) => x < 32 ? (200, 30, 30) : (30, 60, 200)));
    yield return ("gradient", 64, 64, Fill(64, 64, (x, y) => (x * 4, y * 4, 128)));
    var state = 12345u;
    int Next()
    {
      state = unchecked(state * 1103515245u + 12345u);
      return (int)((state >> 16) & 255);
    }

    yield return ("noise", 64, 64, Fill(64, 64, (x, y) => (Next(), Next(), Next())));
    yield return ("portrait", 48, 64, Fill(48, 64, (x, y) => Math.Pow((x - 24) / 14.0, 2) + Math.Pow((y - 30) / 20.0, 2) <= 1 ? (224, 172, 140) : (225, 225, 230)));
    yield return ("sunset", 64, 40, Fill(64, 40, (x, y) => (250 - y * 5, 150 - y * 110 / 39, 60 + y * 30 / 39)));
    yield return ("tiny", 1, 1, new byte[] { 10, 200, 30 });
    yield return ("strip", 3, 2, new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 255, 250, 250, 250, 5, 5, 5, 128, 64, 0 });
    state = 777u;
    yield return ("dim-warm", 64, 64, Fill(64, 64, (x, y) =>
    {
      var d = Next() % 21 - 10;
      return (90 + d, 70 + d, 50 + d);
    }));
    yield return ("near-grey", 64, 64, Fill(64, 64, (x, y) => (120, 118, 116)));
  }

  private static byte[] Fill(int width, int height, Func<int, int, (int R, int G, int B)> pixel)
  {
    var bytes = new byte[width * height * 3];
    for (var y = 0; y < height; y++)
    {
      for (var x = 0; x < width; x++)
      {
        var (r, g, b) = pixel(x, y);
        var i = (y * width + x) * 3;
        bytes[i] = (byte)Math.Clamp(r, 0, 255);
        bytes[i + 1] = (byte)Math.Clamp(g, 0, 255);
        bytes[i + 2] = (byte)Math.Clamp(b, 0, 255);
      }
    }

    return bytes;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
