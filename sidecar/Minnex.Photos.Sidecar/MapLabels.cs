using System.Collections.Concurrent;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>A named point label of the offline map: a settlement, a named spot or an island.</summary>
public sealed class MapLabel
{
  // The index of the admin-1 region the label lies in: -2 until looked up, -1 for none.
  private int region = -2;

  public MapLabel(string layer, string kind, string? kindDetail, string name, string? englishName, string? latinName, ulong? id, double lat, double lon, long? population = null, int? minZoom = null, string? code = null)
  {
    Code = code;
    Population = population;
    MinZoom = minZoom;
    Layer = layer;
    Kind = kind;
    KindDetail = kindDetail;
    Name = name;
    EnglishName = englishName;
    LatinName = latinName;
    Id = id;
    Lat = lat;
    Lon = lon;
    DisplayName = PlaceText.LabelName(name, englishName, latinName);
  }

  public string Layer { get; }
  public string Kind { get; }
  public string? KindDetail { get; }
  public string Name { get; }
  public string? EnglishName { get; }
  public string? LatinName { get; }
  public ulong? Id { get; }

  /// <summary>How many live there, when the map data says.</summary>
  public long? Population { get; }

  /// <summary>The zoom from which the map writes the name: the lower, the more a place is known.</summary>
  public int? MinZoom { get; }

  /// <summary>An airport's three-letter IATA code, when the map has one.</summary>
  public string? Code { get; }

  public double Lat { get; }
  public double Lon { get; }

  /// <summary>The name to show, by the name language rule of <see cref="PlaceText.LabelName"/>.</summary>
  public string DisplayName { get; }

  /// <summary>A stable id from the map data: the layer and the feature id, else the layer, kind and name.</summary>
  public string SourceId => Id is { } id ? $"map:{Layer}:{id}" : $"map:{Layer}:{Kind}:{Name}";

  /// <summary>The admin-1 region the label lies in (the coastal ring rule included), looked up once.</summary>
  public AdminRegion? Region(AdminRegions regions)
  {
    var known = Volatile.Read(ref region);
    if (known == -2)
    {
      known = regions.Nearby(Lat, Lon)?.Index ?? -1;
      Volatile.Write(ref region, known);
    }

    return known < 0 ? null : regions.Regions[known];
  }
}

/// <summary>
/// The place labels of the offline map archives at zoom 14 around a position, read from the first
/// street-level vector archive (maximum zoom 14 or more) whose bounds hold the position and that
/// has labels there. Kept: settlements (locality, macrohood, neighbourhood), islands (island, islet,
/// archipelago, from the land layer) and the named spots that naming abroad knows. Decoded tiles
/// are cached, up to <see cref="TileCacheLimit"/>; the oldest go first.
/// </summary>
public sealed class MapLabels : IDisposable
{
  public const int LabelZoom = 14;

  /// <summary>The zoom the cities around a position are read at: 3 × 3 tiles span about a hundred kilometres.</summary>
  public const int CityZoom = 10;
  public const int TileCacheLimit = 6_000;

  private static readonly IReadOnlySet<string> Layers = new HashSet<string>(StringComparer.Ordinal) { "places", "pois", "earth" };
  private static readonly IReadOnlySet<string> Keys = new HashSet<string>(StringComparer.Ordinal) { "name", "name:en", "name:latin", "kind", "kind_detail", "population", "min_zoom", "iata" };

  /// <summary>An airport names the places within this many metres of its point; a big international one further out.</summary>
  public const int AirportReach = 1_200;

  public const int InternationalAirportReach = 2_500;
  private static readonly IReadOnlySet<string> SettlementKinds = new HashSet<string>(StringComparer.Ordinal) { "locality", "macrohood", "neighbourhood" };
  private static readonly IReadOnlySet<string> IslandKinds = new HashSet<string>(StringComparer.Ordinal) { "island", "islet", "archipelago" };

  private readonly PmTilesArchive[] archives;
  private readonly ConcurrentDictionary<(int Archive, int Z, int X, int Y), Lazy<MapLabel[]>> tiles = new();
  private readonly ConcurrentQueue<(int Archive, int Z, int X, int Y)> tileOrder = new();
  private int tileCount;

  /// <summary>Takes the archives that have vector tiles at the label zoom and disposes the others.</summary>
  public MapLabels(IEnumerable<PmTilesArchive> archives)
  {
    var kept = new List<PmTilesArchive>();
    foreach (var archive in archives)
    {
      if (archive.Header.TileType == PmTilesHeader.TileTypeVector && archive.Header.MaxZoom >= LabelZoom && archive.Header.MinZoom <= LabelZoom)
      {
        kept.Add(archive);
      }
      else
      {
        archive.Dispose();
      }
    }

    this.archives = [.. kept.OrderBy(archive => Path.GetFileName(archive.Path), StringComparer.Ordinal)];
  }

  public int ArchiveCount => archives.Length;

  /// <summary>The labels of the 3 × 3 tiles around the position with their distance in metres.</summary>
  public IReadOnlyList<(MapLabel Label, double Metres)> Around(double lat, double lon) => Around(lat, lon, LabelZoom);

  /// <summary>
  /// The airport a position is at: the position lies in the airport's own land on the map (its runways, aprons and
  /// terminals), no named hotel or event place is right there (a night at the airport hotel is at the hotel), and an
  /// airport with an IATA code is within reach of its point. Null when any of that is not so. Small airports are on
  /// the map only from zoom 14 and big ones from zoom 10, so it looks at zoom 14 and 13 around the position.
  /// </summary>
  public (MapLabel Label, double Metres)? AirportAround(double lat, double lon)
  {
    (MapLabel Label, double Metres)? best = null;
    foreach (var z in new[] { LabelZoom, LabelZoom - 1 })
    {
      foreach (var hit in Around(lat, lon, z))
      {
        if (hit.Label.Layer == "pois" && IsAirport(hit.Label.Kind, hit.Label.Code)
            && hit.Metres <= (hit.Label.KindDetail == "international" ? InternationalAirportReach : AirportReach)
            && (best is null || hit.Metres < best.Value.Metres))
        {
          best = hit;
        }
      }
    }

    return best is { } airport && InAirportLand(lat, lon) ? airport : null;
  }

  /// <summary>Places that are where someone was, even inside an airport's land: a hotel, a conference or an event.</summary>
  private static readonly HashSet<string> NotTheAirport = new(StringComparer.Ordinal)
  {
    "hotel", "motel", "hostel", "guest_house", "apartment", "conference_centre", "events_venue", "exhibition_centre", "stadium", "arena", "theatre", "concert_hall",
  };

  /// <summary>The metres within which a hotel or event place keeps a position from being the airport.</summary>
  public const int NotTheAirportMetres = 120;

  private bool InAirportLand(double lat, double lon)
  {
    foreach (var archive in archives)
    {
      if (!archive.Header.Contains(lat, lon))
      {
        continue;
      }

      var (x, y) = PmTilesArchive.TileOf(lat, lon, LabelZoom);
      byte[]? tile;
      try
      {
        tile = archive.ReadTileDecompressed(LabelZoom, x, y);
      }
      catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
      {
        continue;
      }

      if (tile is null)
      {
        continue;
      }

      if (!VectorTilePoints.AreaKindsAt(tile, LabelZoom, x, y, "landuse", lat, lon).Contains("aerodrome"))
      {
        return false;
      }

      return !VectorTilePoints.Read(tile, LabelZoom, x, y, PoiLayer, KindKeys)
          .Any(point => point.Text("kind") is { } kind && NotTheAirport.Contains(kind) && GeoMath.Metres(lat, lon, point.Lat, point.Lon) <= NotTheAirportMetres);
    }

    return false;
  }

  private static readonly IReadOnlySet<string> PoiLayer = new HashSet<string>(StringComparer.Ordinal) { "pois" };
  private static readonly IReadOnlySet<string> KindKeys = new HashSet<string>(StringComparer.Ordinal) { "kind", "name" };

  private static bool IsAirport(string kind, string? code) => kind == "aerodrome" && !string.IsNullOrWhiteSpace(code);

  private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

  /// <summary>The cities (settlements the map calls a city) of the 3 × 3 tiles at <see cref="CityZoom"/> around the position, with their distance.</summary>
  public IReadOnlyList<(MapLabel Label, double Metres)> CitiesAround(double lat, double lon) =>
      [.. Around(lat, lon, CityZoom).Where(hit => hit.Label.Layer == "places" && hit.Label.KindDetail == "city")];

  private IReadOnlyList<(MapLabel Label, double Metres)> Around(double lat, double lon, int z)
  {
    for (var a = 0; a < archives.Length; a++)
    {
      if (!archives[a].Header.Contains(lat, lon))
      {
        continue;
      }

      var (cx, cy) = PmTilesArchive.TileOf(lat, lon, z);
      var found = new List<(MapLabel, double)>();
      for (var dy = -1; dy <= 1; dy++)
      {
        for (var dx = -1; dx <= 1; dx++)
        {
          foreach (var label in Tile(a, z, cx + dx, cy + dy))
          {
            found.Add((label, GeoMath.Metres(lat, lon, label.Lat, label.Lon)));
          }
        }
      }

      if (found.Count > 0)
      {
        return found;
      }
    }

    return [];
  }

  public void Dispose()
  {
    foreach (var archive in archives)
    {
      archive.Dispose();
    }
  }

  private MapLabel[] Tile(int archive, int z, int x, int y)
  {
    var n = 1 << z;
    if (x < 0 || y < 0 || x >= n || y >= n)
    {
      return [];
    }

    var key = (archive, z, x, y);
    if (tiles.TryGetValue(key, out var cached))
    {
      return cached.Value;
    }

    var created = new Lazy<MapLabel[]>(() => Decode(archives[archive], z, x, y));
    var lazy = tiles.GetOrAdd(key, created);
    if (ReferenceEquals(lazy, created))
    {
      // ConcurrentDictionary.Count takes every lock of the dictionary: keep a count of our own.
      tileOrder.Enqueue(key);
      if (Interlocked.Increment(ref tileCount) > TileCacheLimit && tileOrder.TryDequeue(out var oldest) && tiles.TryRemove(oldest, out _))
      {
        Interlocked.Decrement(ref tileCount);
      }
    }

    return lazy.Value;
  }

  /// <summary>A whole number property of a point, however the tile wrote it.</summary>
  private static long? Whole(VectorTilePoint point, string key) => point.Properties.TryGetValue(key, out var value)
      ? value switch
      {
        long whole => whole,
        double real => (long)Math.Round(real),
        string text when long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
      }
      : null;

  // A tile that cannot be read or decoded gives no labels; it is not asked for again while it is cached.
  private static MapLabel[] Decode(PmTilesArchive archive, int z, int x, int y)
  {
    List<VectorTilePoint> points;
    try
    {
      var tile = archive.ReadTileDecompressed(z, x, y);
      if (tile is null)
      {
        return [];
      }

      points = VectorTilePoints.Read(tile, z, x, y, Layers, Keys);
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or ArgumentOutOfRangeException or IndexOutOfRangeException)
    {
      return [];
    }

    var labels = new List<MapLabel>();
    foreach (var point in points)
    {
      var name = point.Text("name");
      var kind = point.Text("kind");
      if (string.IsNullOrEmpty(name) || kind is null)
      {
        continue;
      }

      var keep = point.Layer switch
      {
        "places" => SettlementKinds.Contains(kind),
        "earth" => IslandKinds.Contains(kind),
        _ => PlaceNamer.SpotReachAbroad.ContainsKey(kind) || IsAirport(kind, point.Text("iata")),
      };
      if (keep)
      {
        labels.Add(new MapLabel(point.Layer, kind, point.Text("kind_detail"), name, point.Text("name:en"), point.Text("name:latin"), point.Id, point.Lat, point.Lon, Whole(point, "population"), (int?)Whole(point, "min_zoom"), NullIfEmpty(point.Text("iata"))));
      }
    }

    return [.. labels];
  }
}

/// <summary>Text rules for place names: the name language of map labels, Greek transliteration and title case.</summary>
public static class PlaceText
{
  private static readonly Dictionary<char, string> Greek = new()
  {
    ['α'] = "a", ['β'] = "v", ['γ'] = "g", ['δ'] = "d", ['ε'] = "e", ['ζ'] = "z", ['η'] = "i", ['θ'] = "th", ['ι'] = "i", ['κ'] = "k",
    ['λ'] = "l", ['μ'] = "m", ['ν'] = "n", ['ξ'] = "x", ['ο'] = "o", ['π'] = "p", ['ρ'] = "r", ['σ'] = "s", ['ς'] = "s", ['τ'] = "t",
    ['υ'] = "y", ['φ'] = "f", ['χ'] = "ch", ['ψ'] = "ps", ['ω'] = "o", ['ά'] = "a", ['έ'] = "e", ['ή'] = "i", ['ί'] = "i", ['ό'] = "o",
    ['ύ'] = "y", ['ώ'] = "o", ['ϊ'] = "i", ['ϋ'] = "y", ['ΐ'] = "i", ['ΰ'] = "y",
  };

  /// <summary>
  /// A map label's name as people read it: the name when it is written in Latin letters (digits and
  /// common punctuation allowed); else the English name, else the Latin name; a Greek name without
  /// either is transliterated; any other name stays as it is.
  /// </summary>
  public static string LabelName(string name, string? englishName, string? latinName)
  {
    if (IsLatinText(name))
    {
      return name;
    }

    return englishName ?? latinName ?? (HasGreek(name) ? GreekToLatin(name) : name);
  }

  /// <summary>True when every character is a Latin letter, a number, white space or one of ' ’ . , ( ) - / &amp;.</summary>
  public static bool IsLatinText(string value)
  {
    if (value.Length == 0)
    {
      return false;
    }

    foreach (var c in value)
    {
      if (!(IsLatinLetter(c) || char.IsNumber(c) || char.IsWhiteSpace(c) || c is '\'' or '’' or '.' or ',' or '(' or ')' or '-' or '/' or '&'))
      {
        return false;
      }
    }

    return true;
  }

  /// <summary>Greek words in Latin letters (ELOT 743, simplified): digraphs first, then letter by letter; each word capitalised.</summary>
  public static string GreekToLatin(string value)
  {
    var builder = new StringBuilder(value.Length + 8);
    var start = 0;
    while (start < value.Length)
    {
      var space = char.IsWhiteSpace(value[start]);
      var end = start;
      while (end < value.Length && char.IsWhiteSpace(value[end]) == space)
      {
        end++;
      }

      var word = value[start..end];
      if (space)
      {
        builder.Append(word);
      }
      else
      {
        var t = word.ToLowerInvariant()
                .Replace("ου", "ou").Replace("ού", "ou")
                .Replace("αι", "ai").Replace("αί", "ai")
                .Replace("ει", "ei").Replace("εί", "ei")
                .Replace("οι", "oi").Replace("οί", "oi");
        if (t.StartsWith("μπ", StringComparison.Ordinal))
        {
          t = "b" + t[2..];
        }

        t = t.Replace("μπ", "mb");
        if (t.StartsWith("ντ", StringComparison.Ordinal))
        {
          t = "d" + t[2..];
        }

        t = t.Replace("ντ", "nt").Replace("γκ", "g").Replace("γγ", "ng");
        var latin = new StringBuilder(t.Length);
        foreach (var c in t)
        {
          latin.Append(Greek.TryGetValue(c, out var mapped) ? mapped : c.ToString());
        }

        if (latin.Length > 0)
        {
          latin[0] = char.ToUpperInvariant(latin[0]);
        }

        builder.Append(latin);
      }

      start = end;
    }

    return builder.ToString();
  }

  /// <summary>Lower case with a capital at the start and after white space or a hyphen ("SANDVED-HOLE" → "Sandved-Hole").</summary>
  public static string WordCase(string value)
  {
    var chars = value.ToLowerInvariant().ToCharArray();
    for (var i = 0; i < chars.Length; i++)
    {
      if (char.IsLetter(chars[i]) && (i == 0 || char.IsWhiteSpace(chars[i - 1]) || chars[i - 1] == '-'))
      {
        chars[i] = char.ToUpperInvariant(chars[i]);
      }
    }

    return new string(chars);
  }

  private static bool HasGreek(string value) => value.Any(c => c is >= 'Ͱ' and <= 'Ͽ' or >= 'ἀ' and <= '῿');

  // Letters of the Latin script.
  private static bool IsLatinLetter(char c) => c switch
  {
    >= 'A' and <= 'Z' or >= 'a' and <= 'z' => true,
    'ª' or 'º' => true,
    >= 'À' and <= 'ɏ' => c is not '×' and not '÷',
    >= 'ɐ' and <= 'ʸ' => true,
    >= 'ˠ' and <= 'ˤ' => true,
    >= 'ᴀ' and <= 'ᴥ' or >= 'ᴬ' and <= 'ᵜ' or >= 'ᵢ' and <= 'ᵥ' or >= 'ᵫ' and <= 'ᵷ' or >= 'ᵹ' and <= 'ᶾ' => true,
    >= 'Ḁ' and <= 'ỿ' => true,
    'ⁱ' or 'ⁿ' or >= 'ₐ' and <= 'ₜ' => true,
    'K' or 'Å' or 'Ⅎ' or 'ⅎ' or >= 'Ⅰ' and <= 'ↈ' => true,
    >= 'Ⱡ' and <= 'Ɀ' => true,
    >= 'Ꜣ' and <= 'ꞇ' or >= 'Ꞌ' and <= 'ꟿ' => true,
    >= 'ꬰ' and <= 'ꭚ' or >= 'ꭜ' and <= 'ꭤ' or >= 'ꭦ' and <= 'ꭩ' => true,
    >= 'ﬀ' and <= 'ﬆ' => true,
    >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ' => true,
    _ => false,
  };
}
