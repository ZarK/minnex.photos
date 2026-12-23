namespace Minnex.Photos.Sidecar;

/// <summary>A named shade: its category, label, hue, saturation and value ranges, and a reference hex.</summary>
public sealed record ColorShade(string Id, string Category, string Label, double HueMin, double HueMax, double SatMin, double SatMax, double ValMin, double ValMax, string Hex);

/// <summary>
/// Colour names at four levels: family (colourful, earth tones, neutrals), 12 categories, 44 named
/// shades, and 36 hue segments of 10 degrees with the three neutrals. All tests work on HSV with
/// hue in degrees and saturation and value from 0 to 1.
/// </summary>
public static class ColorNames
{
  public const string Chromatic = "chromatic";
  public const string Earth = "earth";
  public const string Neutral = "neutral";

  public static IReadOnlyList<string> Categories { get; } = new[] { "red", "orange", "yellow", "green", "cyan", "blue", "purple", "pink", "brown", "white", "gray", "black" };

  /// <summary>The family of each category.</summary>
  public static IReadOnlyDictionary<string, string> Families { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["red"] = Chromatic, ["orange"] = Chromatic, ["yellow"] = Chromatic, ["green"] = Chromatic, ["cyan"] = Chromatic, ["blue"] = Chromatic,
    ["purple"] = Chromatic, ["pink"] = Chromatic, ["brown"] = Earth, ["white"] = Neutral, ["gray"] = Neutral, ["black"] = Neutral,
  };

  /// <summary>The named shades. Some rows lie in another category's hues, and many muted colours fall in no row.</summary>
  public static IReadOnlyList<ColorShade> Shades { get; } = new ColorShade[]
  {
    new("scarlet", "red", "Scarlet", 0, 10, 0.7, 1, 0.5, 1, "#FF2400"), new("crimson", "red", "Crimson", 348, 360, 0.6, 1, 0.3, 0.8, "#DC143C"),
    new("rose", "red", "Rose", 330, 348, 0.3, 0.7, 0.6, 1, "#FF007F"), new("coral", "red", "Coral", 10, 20, 0.5, 0.9, 0.7, 1, "#FF7F50"),
    new("tangerine", "orange", "Tangerine", 20, 30, 0.7, 1, 0.8, 1, "#FF9966"), new("amber", "orange", "Amber", 30, 40, 0.7, 1, 0.6, 0.9, "#FFBF00"),
    new("peach", "orange", "Peach", 20, 35, 0.3, 0.6, 0.8, 1, "#FFCBA4"),
    new("gold", "yellow", "Gold", 45, 52, 0.7, 1, 0.7, 1, "#FFD700"), new("lemon", "yellow", "Lemon", 52, 60, 0.6, 1, 0.8, 1, "#FFF44F"),
    new("cream", "yellow", "Cream", 45, 60, 0.1, 0.4, 0.9, 1, "#FFFDD0"),
    new("lime", "green", "Lime", 70, 90, 0.6, 1, 0.7, 1, "#32CD32"), new("mint", "green", "Mint", 140, 160, 0.3, 0.6, 0.8, 1, "#98FF98"),
    new("forest", "green", "Forest", 100, 140, 0.5, 0.9, 0.2, 0.5, "#228B22"), new("olive", "green", "Olive", 60, 80, 0.3, 0.7, 0.3, 0.6, "#808000"),
    new("emerald", "green", "Emerald", 140, 165, 0.6, 1, 0.4, 0.8, "#50C878"), new("sage", "green", "Sage", 80, 120, 0.2, 0.5, 0.5, 0.7, "#9DC183"),
    new("teal", "cyan", "Teal", 170, 190, 0.5, 1, 0.3, 0.6, "#008080"), new("aqua", "cyan", "Aqua", 175, 190, 0.5, 0.9, 0.7, 1, "#00FFFF"),
    new("turquoise", "cyan", "Turquoise", 165, 180, 0.4, 0.8, 0.5, 0.9, "#40E0D0"),
    new("sky", "blue", "Sky Blue", 190, 210, 0.4, 0.8, 0.7, 1, "#87CEEB"), new("azure", "blue", "Azure", 195, 215, 0.5, 1, 0.6, 0.95, "#007FFF"),
    new("cobalt", "blue", "Cobalt", 215, 235, 0.7, 1, 0.4, 0.7, "#0047AB"), new("navy", "blue", "Navy", 220, 250, 0.5, 1, 0.1, 0.4, "#000080"),
    new("indigo", "blue", "Indigo", 250, 270, 0.5, 0.9, 0.2, 0.5, "#4B0082"), new("powder", "blue", "Powder Blue", 185, 210, 0.2, 0.5, 0.8, 1, "#B0E0E6"),
    new("violet", "purple", "Violet", 270, 285, 0.5, 1, 0.4, 0.8, "#8F00FF"), new("lavender", "purple", "Lavender", 260, 280, 0.2, 0.5, 0.7, 1, "#E6E6FA"),
    new("plum", "purple", "Plum", 280, 300, 0.3, 0.6, 0.3, 0.6, "#8E4585"), new("grape", "purple", "Grape", 275, 295, 0.5, 0.9, 0.4, 0.7, "#6F2DA8"),
    new("magenta", "pink", "Magenta", 300, 320, 0.7, 1, 0.5, 1, "#FF00FF"), new("blush", "pink", "Blush", 340, 355, 0.2, 0.5, 0.8, 1, "#DE5D83"),
    new("salmon", "pink", "Salmon", 5, 20, 0.4, 0.7, 0.7, 1, "#FA8072"), new("fuchsia", "pink", "Fuchsia", 315, 335, 0.8, 1, 0.5, 0.9, "#FF00FF"),
    new("chocolate", "brown", "Chocolate", 15, 35, 0.5, 0.9, 0.15, 0.4, "#7B3F00"), new("tan", "brown", "Tan", 25, 45, 0.3, 0.6, 0.5, 0.8, "#D2B48C"),
    new("beige", "brown", "Beige", 35, 50, 0.1, 0.3, 0.8, 1, "#F5F5DC"), new("sienna", "brown", "Sienna", 10, 25, 0.6, 0.9, 0.3, 0.55, "#A0522D"),
    new("snow", "white", "Snow White", 0, 360, 0, 0.05, 0.95, 1, "#FFFAFA"), new("ivory", "white", "Ivory", 40, 60, 0.05, 0.15, 0.9, 1, "#FFFFF0"),
    new("silver", "gray", "Silver", 0, 360, 0, 0.1, 0.7, 0.85, "#C0C0C0"), new("charcoal", "gray", "Charcoal", 0, 360, 0, 0.15, 0.2, 0.4, "#36454F"),
    new("slate", "gray", "Slate", 200, 220, 0.05, 0.2, 0.4, 0.6, "#708090"),
    new("jet", "black", "Jet Black", 0, 360, 0, 0.1, 0, 0.15, "#0A0A0A"), new("onyx", "black", "Onyx", 0, 360, 0, 0.15, 0.1, 0.25, "#353839"),
  };

  private static readonly IReadOnlyDictionary<string, ColorShade> ShadesById = Shades.ToDictionary(shade => shade.Id, StringComparer.Ordinal);

  /// <summary>The category from HSV, with the neutral checks first; brown is a dark or muted red, orange or yellow.</summary>
  public static string Category(double h, double s, double v)
  {
    if (v < 0.2)
    {
      return "black";
    }

    if (s < 0.1)
    {
      return v > 0.8 ? "white" : "gray";
    }

    if (h >= 10 && h < 50 && (v < 0.55 || s < 0.45))
    {
      return s < 0.15 ? (v > 0.8 ? "white" : "gray") : "brown";
    }

    return h < 15 || h >= 345 ? "red"
        : h < 45 ? "orange"
        : h < 70 ? "yellow"
        : h < 150 ? "green"
        : h < 190 ? "cyan"
        : h < 260 ? "blue"
        : h < 290 ? "purple"
        : "pink";
  }

  /// <summary>
  /// The shade and its category: among the shades whose ranges hold the colour, the one whose
  /// centre is nearest, which also names the category; else the nearest shade of the colour's own
  /// category by how far it lies outside the ranges; else <c>&lt;category&gt;_other</c>.
  /// </summary>
  public static (string Shade, string Category) Shade(double h, double s, double v)
  {
    ColorShade? best = null;
    var bestDistance = double.PositiveInfinity;
    foreach (var row in Shades)
    {
      if (h < row.HueMin || h > row.HueMax || s < row.SatMin || s > row.SatMax || v < row.ValMin || v > row.ValMax)
      {
        continue;
      }

      var hueCentre = (row.HueMin + row.HueMax) / 2;
      var distance = (row.HueMax - row.HueMin >= 360 ? 0 : Math.Abs(h - hueCentre) / 180) + Math.Abs(s - (row.SatMin + row.SatMax) / 2) + Math.Abs(v - (row.ValMin + row.ValMax) / 2);
      if (distance < bestDistance)
      {
        bestDistance = distance;
        best = row;
      }
    }

    if (best is not null)
    {
      return (best.Id, best.Category);
    }

    var category = Category(h, s, v);
    static double Outside(double x, double low, double high) => x < low ? low - x : x > high ? x - high : 0;
    foreach (var row in Shades)
    {
      if (row.Category != category)
      {
        continue;
      }

      var hueDistance = row.HueMax - row.HueMin >= 360 || (h >= row.HueMin && h <= row.HueMax)
          ? 0
          : Math.Min(Math.Min(Math.Abs(h - row.HueMin), 360 - Math.Abs(h - row.HueMin)), Math.Min(Math.Abs(h - row.HueMax), 360 - Math.Abs(h - row.HueMax))) / 180;
      var distance = hueDistance + Outside(s, row.SatMin, row.SatMax) + Outside(v, row.ValMin, row.ValMax);
      if (distance < bestDistance)
      {
        bestDistance = distance;
        best = row;
      }
    }

    return best is not null ? (best.Id, category) : ($"{category}_other", category);
  }

  /// <summary>The label of a shade id; a <c>&lt;category&gt;_other</c> id reads "Other &lt;category&gt;".</summary>
  public static string ShadeLabel(string shadeId) =>
          ShadesById.TryGetValue(shadeId, out var shade) ? shade.Label
          : shadeId.EndsWith("_other", StringComparison.Ordinal) ? $"Other {shadeId[..^"_other".Length]}"
          : shadeId;

  /// <summary>Warm, cool or neutral from a colour's hue and saturation.</summary>
  public static string Temperature(double h, double s) =>
          s < 0.1 ? "neutral"
          : h < 60 || h >= 330 ? "warm"
          : h >= 150 && h < 270 ? "cool"
          : h >= 60 && h < 150 ? "neutral"
          : "cool";

  /// <summary>The hue segment of a dominant colour: its neutral for white, gray and black, else floor(hue / 10) mod 36.</summary>
  public static string HueSegment(string category, double hue) =>
          category is "white" or "gray" or "black" ? category : ((int)Math.Floor(hue / 10) % 36).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
