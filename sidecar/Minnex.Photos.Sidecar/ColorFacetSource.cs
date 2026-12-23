using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Feeds the Colors, Hue and Tone filter dimensions from each minnex item's colour profile. Colors
/// is family, category and shade, with "Not analyzed" for an item without a current profile; Hue
/// (not listed in the panel) is the 36 hue segments and three neutrals of the dominant colour; Tone
/// is the tone bands. Each Colors and Hue node shows a swatch: the mean, in Lab, of the dominant
/// colours of the library's items under it.
/// </summary>
internal sealed class ColorFacetSource : IFacetSource
{
  public const string Color = "color";
  public const string Hue = "hue";
  public const string Tone = "tone";
  public const string NotAnalyzed = "color:none";

  private const int ChunkSize = 4096;

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(Color, "Colors", "Color", FacetDimensionKind.Hierarchy, FacetDimensionOptions.None, FacetPresentation.Swatches),
    new FacetDimensionDefinition(Hue, "Hue", "Hue", FacetDimensionKind.Flat, FacetDimensionOptions.Hidden, FacetPresentation.Swatches),
    new FacetDimensionDefinition(Tone, "Tone", "Tone", FacetDimensionKind.Grouped, FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued),
  };

  internal static readonly (string Family, string Label)[] Families =
  {
    (ColorNames.Chromatic, "Colorful"), (ColorNames.Earth, "Earth tones"), (ColorNames.Neutral, "Neutrals"),
  };

  internal static readonly IReadOnlyDictionary<string, string> CategoryLabels = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["red"] = "Red", ["orange"] = "Orange", ["yellow"] = "Yellow", ["green"] = "Green", ["cyan"] = "Cyan", ["blue"] = "Blue",
    ["purple"] = "Purple", ["pink"] = "Pink", ["brown"] = "Brown", ["white"] = "White", ["gray"] = "Gray", ["black"] = "Black",
  };

  /// <summary>The tone groups and their bands in designed order; band ids are those of <see cref="ColorBands.ToneLeaves"/>.</summary>
  internal static readonly (string Group, string Label, (string Band, string Label)[] Bands)[] ToneGroups =
  {
    ("warmth", "Warm or cool", new[] { ("t:warm", "Warm"), ("t:cool", "Cool"), ("t:neutral", "Neutral") }),
    ("kelvin", "Color temperature", new[] { ("k:1", "Under 3,500 K"), ("k:2", "3,500–5,000 K"), ("k:3", "5,000–6,500 K"), ("k:4", "6,500–8,000 K"), ("k:5", "8,000 K and up") }),
    ("vivid", "Vividness", new[]
    {
      ("v:0", "Not colorful"), ("v:1", "Slightly colorful"), ("v:2", "Moderately colorful"), ("v:3", "Averagely colorful"),
      ("v:4", "Quite colorful"), ("v:5", "Highly colorful"), ("v:6", "Extremely colorful"),
    }),
    ("bright", "Brightness", new[] { ("b:1", "Dark"), ("b:2", "Dim"), ("b:3", "Medium"), ("b:4", "Bright"), ("b:5", "Very bright") }),
    ("key", "Key", new[] { ("y:high", "High-key"), ("y:low", "Low-key") }),
    ("contrast", "Contrast", new[] { ("o:low", "Low"), ("o:normal", "Normal"), ("o:high", "High") }),
    ("mono", "Black and white", new[] { ("m:bw", "Black and white") }),
    ("variety", "Color variety", new[] { ("r:monochromatic", "One color"), ("r:limited", "Two colors"), ("r:moderate", "A few colors"), ("r:diverse", "Many colors") }),
    ("range", "Dynamic range", new[] { ("d:1", "Under 6 EV"), ("d:2", "6–8 EV"), ("d:3", "8–10 EV"), ("d:4", "10 EV and up") }),
  };

  public static string ShadeNode(string shade) => $"color:shade:{shade}";

  public static string CategoryNode(string category) => $"color:{category}";

  public static string FamilyNode(string family) => $"color:family:{family}";

  public static string HueNode(string segment) => $"hue:{segment}";

  public static string ToneNode(string band) => $"tone:{band}";

  /// <summary>The category a shade belongs to: its row's category, or the category of a <c>&lt;category&gt;_other</c> id.</summary>
  internal static string CategoryOfShade(string shade) =>
      ColorNames.Shades.FirstOrDefault(row => row.Id == shade)?.Category
      ?? (shade.EndsWith("_other", StringComparison.Ordinal) ? shade[..^"_other".Length] : shade);

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    var rows = new Dictionary<string, ColorFacetRow>(StringComparer.Ordinal);
    for (var start = 0; start < items.Count; start += ChunkSize)
    {
      cancellationToken.ThrowIfCancellationRequested();
      foreach (var (id, row) in ReadRows(connection, items.Skip(start).Take(ChunkSize).Select(item => item.MinnexItemId)))
      {
        rows[id] = row;
      }
    }

    var shades = rows.Values.Select(row => row.Shade).Distinct(StringComparer.Ordinal).ToArray();
    var categories = shades.Select(CategoryOfShade).Distinct(StringComparer.Ordinal).ToArray();
    var families = categories.Select(category => ColorNames.Families.GetValueOrDefault(category, ColorNames.Neutral)).Distinct(StringComparer.Ordinal).ToArray();
    var segments = rows.Values.Select(row => row.HueSegment).Distinct(StringComparer.Ordinal).ToArray();
    var means = ReadMeans(connection, categories, segments);

    foreach (var family in families)
    {
      var index = Array.FindIndex(Families, entry => entry.Family == family);
      batch.UpsertNode(Color, new FacetNodeSpec(FamilyNode(family), index < 0 ? family : Families[index].Label, Order: index < 0 ? Families.Length : index, Swatch: means.Families.GetValueOrDefault(family)));
    }

    foreach (var category in categories)
    {
      var family = ColorNames.Families.GetValueOrDefault(category, ColorNames.Neutral);
      batch.UpsertNode(Color, new FacetNodeSpec(CategoryNode(category), CategoryLabels.GetValueOrDefault(category, category), FamilyNode(family), ColorNames.Categories.ToList().IndexOf(category), Swatch: means.Categories.GetValueOrDefault(category)));
    }

    foreach (var shade in shades)
    {
      var order = ColorNames.Shades.Select(row => row.Id).ToList().IndexOf(shade);
      batch.UpsertNode(Color, new FacetNodeSpec(ShadeNode(shade), ColorNames.ShadeLabel(shade), CategoryNode(CategoryOfShade(shade)), order < 0 ? ColorNames.Shades.Count : order, Swatch: means.Shades.GetValueOrDefault(shade)));
    }

    batch.UpsertNode(Color, new FacetNodeSpec(NotAnalyzed, "Not analyzed", Order: Families.Length, Flags: FacetNodeFlags.Missing));

    foreach (var segment in segments)
    {
      batch.UpsertNode(Hue, new FacetNodeSpec(HueNode(segment), HueLabel(segment), Order: HueOrder(segment), Swatch: means.Segments.GetValueOrDefault(segment)));
    }

    var toneNodes = new HashSet<string>(StringComparer.Ordinal);
    foreach (var item in items)
    {
      if (!rows.TryGetValue(item.MinnexItemId, out var row))
      {
        batch.SetLeaves(item.Ordinal, Color, new[] { NotAnalyzed });
        batch.SetLeaves(item.Ordinal, Hue, Array.Empty<string>());
        batch.SetLeaves(item.Ordinal, Tone, Array.Empty<string>());
        continue;
      }

      batch.SetLeaves(item.Ordinal, Color, new[] { ShadeNode(row.Shade) });
      batch.SetLeaves(item.Ordinal, Hue, new[] { HueNode(row.HueSegment) });
      var leaves = ColorBands.ToneLeaves(row.Profile);
      foreach (var band in leaves)
      {
        if (toneNodes.Add(band))
        {
          UpsertTone(batch, band);
        }
      }

      batch.SetLeaves(item.Ordinal, Tone, leaves.Select(ToneNode).ToArray());
    }
  }

  internal static string HueLabel(string segment) =>
      int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
          ? string.Create(CultureInfo.InvariantCulture, $"Hue {index * 10}–{index * 10 + 10}°")
          : CategoryLabels.GetValueOrDefault(segment, segment);

  private static int HueOrder(string segment) =>
      int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ? index : 36 + Array.IndexOf(new[] { "white", "gray", "black" }, segment);

  private static void UpsertTone(FacetIndexBatch batch, string band)
  {
    for (var groupIndex = 0; groupIndex < ToneGroups.Length; groupIndex++)
    {
      var (group, groupLabel, bands) = ToneGroups[groupIndex];
      var bandIndex = Array.FindIndex(bands, entry => entry.Band == band);
      if (bandIndex < 0)
      {
        continue;
      }

      var groupId = $"tone:{group}";
      batch.UpsertNode(Tone, new FacetNodeSpec(groupId, groupLabel, Order: groupIndex));
      batch.UpsertNode(Tone, new FacetNodeSpec(ToneNode(band), bands[bandIndex].Label, groupId, bandIndex));
      return;
    }

    throw new InvalidOperationException($"The tone band '{band}' has no group.");
  }

  /// <summary>The hex of the mean of Lab sums over a count.</summary>
  private static string MeanHex(double l, double a, double b, long count)
  {
    var (red, green, blue) = ColorSpaces.LabToRgb(l / count, a / count, b / count);
    return ColorSpaces.Hex(red, green, blue);
  }

  /// <summary>
  /// The swatches of the given categories (with their shades and families) and hue segments: the
  /// Lab mean of the dominant colours of every analysed minnex item under each node.
  /// </summary>
  private static SwatchMeans ReadMeans(SqliteConnection connection, IReadOnlyList<string> categories, IReadOnlyList<string> segments)
  {
    var means = new SwatchMeans();
    if (categories.Count == 0)
    {
      return means;
    }

    // Every shade of the affected families, so each family's mean covers its whole library.
    var familySet = categories.Select(category => ColorNames.Families.GetValueOrDefault(category, ColorNames.Neutral)).ToHashSet(StringComparer.Ordinal);
    var familyCategories = ColorNames.Categories.Where(category => familySet.Contains(ColorNames.Families[category])).ToHashSet(StringComparer.Ordinal);
    var shades = ColorNames.Shades.Where(row => familyCategories.Contains(row.Category)).Select(row => row.Id)
        .Concat(familyCategories.Select(category => $"{category}_other"))
        .ToArray();
    var byShade = Sums(connection, "idx_color_profiles_shade", "shade", shades);
    var sums = new Dictionary<string, (double L, double A, double B, long N)>(StringComparer.Ordinal);
    void Add(string key, (double L, double A, double B, long N) value)
    {
      var current = sums.GetValueOrDefault(key);
      sums[key] = (current.L + value.L, current.A + value.A, current.B + value.B, current.N + value.N);
    }

    foreach (var (shade, sum) in byShade)
    {
      means.Shades[shade] = MeanHex(sum.L, sum.A, sum.B, sum.N);
      var category = CategoryOfShade(shade);
      Add("c:" + category, sum);
      Add("f:" + ColorNames.Families.GetValueOrDefault(category, ColorNames.Neutral), sum);
    }

    foreach (var (key, sum) in sums)
    {
      (key.StartsWith("c:", StringComparison.Ordinal) ? means.Categories : means.Families)[key[2..]] = MeanHex(sum.L, sum.A, sum.B, sum.N);
    }

    foreach (var (segment, sum) in Sums(connection, "idx_color_profiles_hue", "hue_segment", segments))
    {
      means.Segments[segment] = MeanHex(sum.L, sum.A, sum.B, sum.N);
    }

    return means;
  }

  private static Dictionary<string, (double L, double A, double B, long N)> Sums(SqliteConnection connection, string index, string column, IReadOnlyList<string> keys)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT {column}, SUM(dominant_l), SUM(dominant_a), SUM(dominant_b), COUNT(*)
        FROM color_profiles INDEXED BY {index}
        WHERE {column} IN (SELECT value FROM json_each($keys))
        GROUP BY {column};
        """;
    command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
    var sums = new Dictionary<string, (double, double, double, long)>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      sums[reader.GetString(0)] = (reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3), reader.GetInt64(4));
    }

    return sums;
  }

  private static IEnumerable<(string MinnexItemId, ColorFacetRow Row)> ReadRows(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT p.minnex_item_id, p.shade, p.hue_segment, p.temperature, p.kelvin, p.colorfulness, p.brightness, p.tone_key,
               p.contrast, p.black_and_white, p.variety, p.dynamic_range
        FROM color_profiles AS p
        JOIN minnex_items AS m ON m.id = p.minnex_item_id
        WHERE p.minnex_item_id IN (SELECT value FROM json_each($ids)) AND {ColorProfileStore.CurrentCondition};
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    using var reader = command.ExecuteReader();
    var rows = new List<(string, ColorFacetRow)>();
    while (reader.Read())
    {
      // The tone bands read only the whole-image measures, so the profile document is not parsed.
      var tone = new ColorProfile(
          ColorAnalysis.AlgorithmVersion,
          Array.Empty<ColorSwatch>(),
          string.Empty,
          Array.Empty<double>(),
          string.Empty,
          string.Empty,
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetInt32(4),
          0,
          reader.GetInt32(6),
          reader.GetInt32(8),
          reader.GetDouble(11),
          reader.GetInt32(5),
          reader.GetString(10),
          reader.GetInt64(9) == 1,
          reader.IsDBNull(7) ? null : reader.GetString(7),
          string.Empty);
      rows.Add((reader.GetString(0), new ColorFacetRow(reader.GetString(1), reader.GetString(2), tone)));
    }

    return rows;
  }

  /// <summary>An item's shade, hue segment, and a profile holding the measures its tone bands read.</summary>
  private sealed record ColorFacetRow(string Shade, string HueSegment, ColorProfile Profile);

  private sealed class SwatchMeans
  {
    public Dictionary<string, string> Shades { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Categories { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Families { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Segments { get; } = new(StringComparer.Ordinal);
  }
}
