using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Minnex.Photos.Sidecar;

/// <summary>A named place of the place-name register near a position, with its distance.</summary>
public sealed record NamedPlaceHit(
        int Index,
        string Name,
        string Type,
        long PlaceNumber,
        string? MunicipalityNumber,
        double Lat,
        double Lon,
        double Metres,
        double Score);

/// <summary>A municipality of the place-name register with its county.</summary>
public sealed record RegisterMunicipality(string Number, string Name, string? CountyNumber, string? CountyName);

/// <summary>
/// Norway's official place names (Kartverket, Stedsnavn, EPSG:4258 GML) for naming positions: the
/// settlements a position is in or near (farms, hamlets, built-up areas, summer farms), the named
/// spots out in nature (peaks, waterfalls, beaches, churches) and the named areas it lies in (lakes,
/// fjords, bays, islands, valleys, glaciers, protected areas). Roads and other kinds are not kept.
/// Each place has its register number, a representative point, its extent, its kind and its
/// municipality. Places sit on a grid of 1/50° latitude × 1/25° longitude in every cell their
/// extent touches, or only in their point's cell when the extent is larger than 0.05 square degrees.
/// </summary>
public sealed class PlaceNameRegister
{
  public const string SourceName = "Kartverket, Stedsnavn (CC BY 4.0)";

  /// <summary>How far a kind of settlement names its surroundings, in metres; 0 marks a kind that names only what lies inside its extent (a town, a city district).</summary>
  public static readonly IReadOnlyDictionary<string, int> SettlementReach = new Dictionary<string, int>(StringComparer.Ordinal)
  {
    ["gard"] = 450,
    ["navnegard"] = 450,
    ["grend"] = 1_200,
    ["bygdelagBygd"] = 2_500,
    ["boligfelt"] = 500,
    ["tettbebyggelse"] = 1_000,
    ["seterStøl"] = 400,
    ["hyttefelt"] = 700,
    ["bruk"] = 250,
    ["tettsted"] = 0,
    ["bydel"] = 0,
  };

  /// <summary>Named spots a position is at when it is close, with their reach in metres.</summary>
  public static readonly IReadOnlyDictionary<string, int> SpotReach = new Dictionary<string, int>(StringComparer.Ordinal)
  {
    ["topp"] = 350,
    ["foss"] = 300,
    ["turisthytte"] = 300,
    ["kirke"] = 150,
    ["fyrlykt"] = 250,
    ["strand"] = 250,
    ["strandISjø"] = 250,
    ["bru"] = 120,
    ["idrettsanlegg"] = 250,
    ["seterStøl"] = 300,
    ["fjell"] = 900,
    ["stup"] = 200,
    ["grotte"] = 150,
    ["skar"] = 300,
    ["rygg"] = 350,
    ["varde"] = 200,
    ["utsiktspunkt"] = 250,
    ["alpinanlegg"] = 500,
    ["skiheis"] = 250,
    ["badeplass"] = 250,
    ["campingplass"] = 300,
    ["museumGalleriBibliotek"] = 150,
  };

  /// <summary>Named areas a position is in when their extent holds it.</summary>
  public static readonly IReadOnlySet<string> AreaTypes = new HashSet<string>(StringComparer.Ordinal)
  {
    "vann", "innsjø", "tjern", "fjord", "vikISjø", "vik", "bukt", "øy", "øyISjø", "holmeISjø", "holme", "dal", "isbre", "fonn",
    "verneområde", "sundISjø", "vågISjø", "halvøy", "halvøyISjø", "hei", "fjellområde",
  };

  /// <summary>Water-body areas stored only as bounding boxes: kept as secondary features, never promoted into the local place over dry-land town or county names.</summary>
  public static readonly IReadOnlySet<string> SecondaryOnlyAreaTypes = new HashSet<string>(StringComparer.Ordinal)
  {
    "fjord", "sundISjø",
  };

  /// <summary>The English kind of a named feature.</summary>
  public static readonly IReadOnlyDictionary<string, string> EnglishKind = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["topp"] = "peak",
    ["fjell"] = "mountain",
    ["foss"] = "waterfall",
    ["turisthytte"] = "tourist cabin",
    ["kirke"] = "church",
    ["fyrlykt"] = "lighthouse",
    ["strand"] = "beach",
    ["strandISjø"] = "beach",
    ["bru"] = "bridge",
    ["idrettsanlegg"] = "sports ground",
    ["seterStøl"] = "summer farm",
    ["stup"] = "cliff",
    ["grotte"] = "cave",
    ["skar"] = "pass",
    ["rygg"] = "ridge",
    ["varde"] = "cairn",
    ["utsiktspunkt"] = "viewpoint",
    ["alpinanlegg"] = "ski area",
    ["skiheis"] = "ski lift",
    ["badeplass"] = "bathing place",
    ["campingplass"] = "campsite",
    ["museumGalleriBibliotek"] = "museum",
    ["vann"] = "lake",
    ["innsjø"] = "lake",
    ["tjern"] = "tarn",
    ["fjord"] = "fjord",
    ["vikISjø"] = "bay",
    ["vik"] = "bay",
    ["bukt"] = "bay",
    ["øy"] = "island",
    ["øyISjø"] = "island",
    ["holmeISjø"] = "islet",
    ["holme"] = "islet",
    ["dal"] = "valley",
    ["isbre"] = "glacier",
    ["fonn"] = "glacier",
    ["verneområde"] = "protected area",
    ["sundISjø"] = "strait",
    ["vågISjø"] = "bay",
    ["halvøy"] = "peninsula",
    ["halvøyISjø"] = "peninsula",
    ["hei"] = "moor",
    ["fjellområde"] = "mountains",
  };

  private const string IndexKind = "place-names";
  private const int IndexVersion = 2;
  private const double CellsPerDegreeLat = 50;
  private const double CellsPerDegreeLon = 25;
  private const long CellOffset = 20_000;
  private const long CellStride = 100_000;

  // A named area whose extent is this small is a point in the register, never an area.
  private const double PointHeightDegrees = 0.0002;
  private const double PointWidthDegrees = 0.0004;
  private const double AreaMarginDegrees = 0.0005;

  private readonly int[] latE6;
  private readonly int[] lonE6;
  private readonly int[] southE6;
  private readonly int[] westE6;
  private readonly int[] northE6;
  private readonly int[] eastE6;
  private readonly byte[] nameBytes;
  private readonly int[] nameStart;
  private readonly byte[] type;
  private readonly long[] placeNumber;
  private readonly short[] municipality;
  private readonly string[] types;
  private readonly RegisterMunicipality[] municipalities;
  private readonly long[] cellKeys;
  private readonly int[] cellStart;
  private readonly int[] cellMembers;
  private readonly Dictionary<string, RegisterMunicipality> municipalityByNumber;
  private readonly Lazy<TextSearchIndex> searchIndex;

  private PlaceNameRegister(
          int[] latE6, int[] lonE6, int[] southE6, int[] westE6, int[] northE6, int[] eastE6,
          byte[] nameBytes, int[] nameStart, byte[] type, long[] placeNumber, short[] municipality,
          string[] types, RegisterMunicipality[] municipalities, long[] cellKeys, int[] cellStart, int[] cellMembers)
  {
    this.latE6 = latE6;
    this.lonE6 = lonE6;
    this.southE6 = southE6;
    this.westE6 = westE6;
    this.northE6 = northE6;
    this.eastE6 = eastE6;
    this.nameBytes = nameBytes;
    this.nameStart = nameStart;
    this.type = type;
    this.placeNumber = placeNumber;
    this.municipality = municipality;
    this.types = types;
    this.municipalities = municipalities;
    this.cellKeys = cellKeys;
    this.cellStart = cellStart;
    this.cellMembers = cellMembers;
    municipalityByNumber = municipalities.ToDictionary(m => m.Number, StringComparer.Ordinal);
    searchIndex = new Lazy<TextSearchIndex>(() => BuildSearchIndex(this));
  }

  public int Count => latE6.Length;

  /// <summary>The place-name GML under <paramref name="namesDirectory"/>: an extracted .gml, else the first .zip that holds one.</summary>
  public static string? FindSource(string namesDirectory) => FindGml(namesDirectory);

  internal static string? FindGml(string directory)
  {
    if (!Directory.Exists(directory))
    {
      return null;
    }

    return Directory.EnumerateFiles(directory, "*.gml", SearchOption.AllDirectories).Order(StringComparer.Ordinal).FirstOrDefault()
            ?? Directory.EnumerateFiles(directory, "*.zip", SearchOption.AllDirectories).Order(StringComparer.Ordinal).FirstOrDefault(zip =>
            {
              using var archive = ZipFile.OpenRead(zip);
              return archive.Entries.Any(entry => entry.FullName.EndsWith(".gml", StringComparison.OrdinalIgnoreCase));
            });
  }

  internal static Stream OpenGml(string source, out IDisposable? owner)
  {
    if (source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
    {
      var archive = ZipFile.OpenRead(source);
      owner = archive;
      return archive.Entries.First(entry => entry.FullName.EndsWith(".gml", StringComparison.OrdinalIgnoreCase)).Open();
    }

    owner = null;
    return File.OpenRead(source);
  }

  public static PlaceNameRegister Load(string source, string indexPath)
  {
    var signature = GeodataIndexFile.SourceSignature([source]);
    using (var reader = GeodataIndexFile.OpenReader(indexPath, IndexKind, IndexVersion, signature))
    {
      if (reader is not null)
      {
        return Read(reader);
      }
    }

    var register = Build(source);
    GeodataIndexFile.Write(indexPath, IndexKind, IndexVersion, signature, register.Save);
    return register;
  }

  public static PlaceNameRegister Build(string source)
  {
    using var stream = OpenGml(source, out var owner);
    using (owner)
    {
      return Build(stream);
    }
  }

  public static PlaceNameRegister Build(Stream gml)
  {
    var places = new List<RawPlace>(1_000_000);
    var municipalities = new Dictionary<string, RegisterMunicipality>(StringComparer.Ordinal);
    foreach (var place in ReadPlaces(gml))
    {
      if (place.MunicipalityNumber is { Length: > 0 } number && !municipalities.ContainsKey(number) && place.MunicipalityName is { Length: > 0 })
      {
        municipalities[number] = new RegisterMunicipality(number, place.MunicipalityName, NullIfEmpty(place.CountyNumber), NullIfEmpty(place.CountyName));
      }

      if (SettlementReach.ContainsKey(place.Type) || SpotReach.ContainsKey(place.Type) || AreaTypes.Contains(place.Type))
      {
        places.Add(place);
      }
    }

    return Assemble(places, municipalities.Values.OrderBy(m => m.Number, StringComparer.Ordinal).ToArray());
  }

  public string Name(int index) => Encoding.UTF8.GetString(nameBytes, nameStart[index], nameStart[index + 1] - nameStart[index]);
  public string Type(int index) => types[type[index]];
  public long PlaceNumber(int index) => placeNumber[index];
  public double Lat(int index) => latE6[index] / 1e6;
  public double Lon(int index) => lonE6[index] / 1e6;
  public string? MunicipalityNumber(int index) => municipality[index] < 0 ? null : municipalities[municipality[index]].Number;

  public RegisterMunicipality? Municipality(string? number) =>
          number is not null && municipalityByNumber.TryGetValue(number, out var found) ? found : null;

  public IReadOnlyList<RegisterMunicipality> Municipalities => municipalities;

  /// <summary>
  /// The settlement a position is in or close to: the lowest distance ÷ reach, at most 1. A town or
  /// city district names a position inside its extent with a score of 0.5, so a farm close by still wins.
  /// </summary>
  public NamedPlaceHit? Settlement(double lat, double lon)
  {
    NamedPlaceHit? best = null;
    foreach (var i in Near(lat, lon))
    {
      if (!SettlementReach.TryGetValue(Type(i), out var reach))
      {
        continue;
      }

      var metres = GeoMath.Metres(lat, lon, Lat(i), Lon(i));
      var score = reach == 0 ? (Inside(i, lat, lon, 0) ? 0.5 : double.PositiveInfinity) : metres / reach;
      if (score <= 1 && (best is null || score < best.Score))
      {
        best = Hit(i, metres, score);
      }
    }

    return best;
  }

  /// <summary>
  /// The named feature a position out in nature is at: the named spot with the lowest distance ÷
  /// reach (at most 1), else the smallest named area whose extent (plus 0.0005°) holds it. Area kinds
  /// whose register entry is only a point are never areas.
  /// </summary>
  public NamedPlaceHit? Feature(double lat, double lon)
  {
    NamedPlaceHit? spot = null;
    NamedPlaceHit? area = null;
    var areaSize = double.PositiveInfinity;
    foreach (var i in Near(lat, lon))
    {
      var kind = Type(i);
      var isArea = AreaTypes.Contains(kind);
      var isPoint = IsPoint(i);
      if (SpotReach.TryGetValue(kind, out var reach) && (isPoint || !isArea))
      {
        var metres = GeoMath.Metres(lat, lon, Lat(i), Lon(i));
        var score = metres / reach;
        if (score <= 1 && (spot is null || score < spot.Score))
        {
          spot = Hit(i, metres, score);
        }
      }

      if (isArea && !isPoint && Inside(i, lat, lon, AreaMarginDegrees))
      {
        var size = (northE6[i] - southE6[i]) / 1e6 * ((eastE6[i] - westE6[i]) / 1e6);
        if (size < areaSize)
        {
          areaSize = size;
          area = Hit(i, GeoMath.Metres(lat, lon, Lat(i), Lon(i)), 0);
        }
      }
    }

    return spot ?? area;
  }

  /// <summary>The nearest named place within <paramref name="maxMetres"/> that knows its municipality.</summary>
  public NamedPlaceHit? NearestWithMunicipality(double lat, double lon, double maxMetres = 6_000)
  {
    NamedPlaceHit? best = null;
    var bestMetres = maxMetres;
    foreach (var i in Near(lat, lon))
    {
      if (municipality[i] < 0)
      {
        continue;
      }

      var metres = GeoMath.Metres(lat, lon, Lat(i), Lon(i));
      if (metres < bestMetres)
      {
        bestMetres = metres;
        best = Hit(i, metres, 0);
      }
    }

    return best;
  }

  /// <summary>
  /// Places whose "name municipality" holds every word of <paramref name="query"/> (case ignored),
  /// scored like address search: 3 for a whole part, 2 for a part that starts with the word, 1 for a
  /// word inside a part; then the shorter text. At most <see cref="AddressRegister.SearchHitLimit"/>
  /// matches are scored. The word index is built on the first search.
  /// </summary>
  public IReadOnlyList<NamedPlaceHit> Search(string query, int limit)
  {
    var words = AddressRegister.SearchWords(query);
    if (words.Length == 0 || limit <= 0)
    {
      return [];
    }

    return searchIndex.Value.Search(words, AddressRegister.SearchHitLimit)
            .Select(hit => (hit.Row, hit.Score, Length: Name(hit.Row).Length + 1 + (municipality[hit.Row] < 0 ? 0 : municipalities[municipality[hit.Row]].Name.Length)))
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Length)
            .Take(limit)
            .Select(hit => Hit(hit.Row, 0, 0))
            .ToList();
  }

  /// <summary>Builds the search index now instead of on the first search.</summary>
  public void PrepareSearch() => _ = searchIndex.Value;

  private NamedPlaceHit Hit(int i, double metres, double score) =>
          new(i, Name(i), Type(i), placeNumber[i], MunicipalityNumber(i), Lat(i), Lon(i), metres, score);

  private bool IsPoint(int i) =>
          (northE6[i] - southE6[i]) / 1e6 < PointHeightDegrees && (eastE6[i] - westE6[i]) / 1e6 < PointWidthDegrees;

  private bool Inside(int i, double lat, double lon, double margin) =>
          lat >= (southE6[i] / 1e6) - margin && lat <= (northE6[i] / 1e6) + margin
          && lon >= (westE6[i] / 1e6) - margin && lon <= (eastE6[i] / 1e6) + margin;

  // The places of the 5 × 3 cells around the position, each once.
  private IEnumerable<int> Near(double lat, double lon)
  {
    var cy = (long)Math.Floor(lat * CellsPerDegreeLat);
    var cx = (long)Math.Floor(lon * CellsPerDegreeLon);
    var seen = new HashSet<int>();
    for (var y = cy - 2; y <= cy + 2; y++)
    {
      var first = LowerBound(Key(y, cx - 1));
      var last = LowerBound(Key(y, cx + 1) + 1);
      for (var c = first; c < last; c++)
      {
        for (var m = cellStart[c]; m < cellStart[c + 1]; m++)
        {
          if (seen.Add(cellMembers[m]))
          {
            yield return cellMembers[m];
          }
        }
      }
    }
  }

  private int LowerBound(long key)
  {
    var low = 0;
    var high = cellKeys.Length;
    while (low < high)
    {
      var middle = (low + high) >>> 1;
      if (cellKeys[middle] < key)
      {
        low = middle + 1;
      }
      else
      {
        high = middle;
      }
    }

    return low;
  }

  private static long Key(long y, long x) => ((y + CellOffset) * CellStride) + x + CellOffset;

  private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

  private static PlaceNameRegister Assemble(List<RawPlace> places, RegisterMunicipality[] municipalities)
  {
    var n = places.Count;
    var latE6 = new int[n];
    var lonE6 = new int[n];
    var southE6 = new int[n];
    var westE6 = new int[n];
    var northE6 = new int[n];
    var eastE6 = new int[n];
    var nameStart = new int[n + 1];
    var typeIndex = new byte[n];
    var numbers = new long[n];
    var municipalityIndex = new short[n];
    var types = new List<string>();
    var municipalityOf = municipalities.Select((m, i) => (m.Number, i)).ToDictionary(pair => pair.Number, pair => (short)pair.i, StringComparer.Ordinal);
    var names = new MemoryStream();
    var cells = new List<(long Key, int Member)>(n * 2);
    for (var i = 0; i < n; i++)
    {
      var place = places[i];
      latE6[i] = E6(place.Lat);
      lonE6[i] = E6(place.Lon);
      southE6[i] = E6(place.South);
      westE6[i] = E6(place.West);
      northE6[i] = E6(place.North);
      eastE6[i] = E6(place.East);
      nameStart[i] = (int)names.Length;
      names.Write(Encoding.UTF8.GetBytes(place.Name));
      var t = types.IndexOf(place.Type);
      if (t < 0)
      {
        t = types.Count;
        types.Add(place.Type);
      }

      typeIndex[i] = (byte)t;
      numbers[i] = place.PlaceNumber;
      municipalityIndex[i] = place.MunicipalityNumber is { } number && municipalityOf.TryGetValue(number, out var m) ? m : (short)-1;

      if ((place.North - place.South) * (place.East - place.West) < 0.05)
      {
        for (var y = (long)Math.Floor(place.South * CellsPerDegreeLat); y <= (long)Math.Floor(place.North * CellsPerDegreeLat); y++)
        {
          for (var x = (long)Math.Floor(place.West * CellsPerDegreeLon); x <= (long)Math.Floor(place.East * CellsPerDegreeLon); x++)
          {
            cells.Add((Key(y, x), i));
          }
        }
      }
      else
      {
        cells.Add((Key((long)Math.Floor(place.Lat * CellsPerDegreeLat), (long)Math.Floor(place.Lon * CellsPerDegreeLon)), i));
      }
    }

    nameStart[n] = (int)names.Length;
    cells.Sort();
    var cellKeys = new List<long>();
    var cellStart = new List<int>();
    var members = new int[cells.Count];
    for (var c = 0; c < cells.Count; c++)
    {
      if (cellKeys.Count == 0 || cellKeys[^1] != cells[c].Key)
      {
        cellKeys.Add(cells[c].Key);
        cellStart.Add(c);
      }

      members[c] = cells[c].Member;
    }

    cellStart.Add(cells.Count);
    return new PlaceNameRegister(
            latE6, lonE6, southE6, westE6, northE6, eastE6, names.ToArray(), nameStart, typeIndex, numbers, municipalityIndex,
            [.. types], municipalities, [.. cellKeys], [.. cellStart], members);
  }

  private static int E6(double degrees) => (int)Math.Round(degrees * 1e6);

  private void Save(BinaryWriter writer)
  {
    writer.WriteArray(latE6);
    writer.WriteArray(lonE6);
    writer.WriteArray(southE6);
    writer.WriteArray(westE6);
    writer.WriteArray(northE6);
    writer.WriteArray(eastE6);
    writer.WriteArray(nameBytes);
    writer.WriteArray(nameStart);
    writer.WriteArray(type);
    writer.WriteArray(placeNumber);
    writer.WriteArray(municipality);
    writer.WriteStrings(types);
    writer.Write(municipalities.Length);
    foreach (var m in municipalities)
    {
      writer.Write(m.Number);
      writer.Write(m.Name);
      writer.Write(m.CountyNumber ?? string.Empty);
      writer.Write(m.CountyName ?? string.Empty);
    }

    writer.WriteArray(cellKeys);
    writer.WriteArray(cellStart);
    writer.WriteArray(cellMembers);
  }

  private static PlaceNameRegister Read(BinaryReader reader)
  {
    var latE6 = reader.ReadArray<int>();
    var lonE6 = reader.ReadArray<int>();
    var southE6 = reader.ReadArray<int>();
    var westE6 = reader.ReadArray<int>();
    var northE6 = reader.ReadArray<int>();
    var eastE6 = reader.ReadArray<int>();
    var nameBytes = reader.ReadArray<byte>();
    var nameStart = reader.ReadArray<int>();
    var type = reader.ReadArray<byte>();
    var numbers = reader.ReadArray<long>();
    var municipality = reader.ReadArray<short>();
    var types = reader.ReadStrings();
    var municipalities = new RegisterMunicipality[reader.ReadInt32()];
    for (var i = 0; i < municipalities.Length; i++)
    {
      municipalities[i] = new RegisterMunicipality(reader.ReadString(), reader.ReadString(), NullIfEmpty(reader.ReadString()), NullIfEmpty(reader.ReadString()));
    }

    return new PlaceNameRegister(
            latE6, lonE6, southE6, westE6, northE6, eastE6, nameBytes, nameStart, type, numbers, municipality,
            types, municipalities, reader.ReadArray<long>(), reader.ReadArray<int>(), reader.ReadArray<int>());
  }

  internal sealed record RawPlace(
          double Lat,
          double Lon,
          double South,
          double West,
          double North,
          double East,
          string Name,
          string Type,
          long PlaceNumber,
          string? MunicipalityNumber,
          string? MunicipalityName,
          string? CountyNumber,
          string? CountyName);

  /// <summary>
  /// Streams the places of a Stedsnavn GML file. Each place gets its main name (a main name before a
  /// side name, a Norwegian one before other languages), its register number, its first
  /// municipality and county, its extent and a point to stand for it: the point itself, the middle
  /// point of a road or river line, else the middle of the extent.
  /// </summary>
  internal static IEnumerable<RawPlace> ReadPlaces(Stream gml)
  {
    using var reader = XmlReader.Create(gml, new XmlReaderSettings { IgnoreComments = true, IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Ignore });
    var coordinates = new List<(double Lat, double Lon)>();
    PlaceBuilder? place = null;
    var nameDepth = -1;
    var municipalityDepth = -1;
    var inFirstMunicipality = false;
    while (!reader.EOF)
    {
      if (reader.NodeType == XmlNodeType.Element)
      {
        var name = reader.LocalName;
        if (name == "Sted")
        {
          place = new PlaceBuilder();
          coordinates.Clear();
          reader.Read();
          continue;
        }

        if (place is not null)
        {
          switch (name)
          {
            case "Stedsnavn":
              place.BeginName();
              nameDepth = reader.Depth;
              reader.Read();
              continue;
            case "navnestatus" when nameDepth >= 0:
              place.NameStatus = reader.ReadElementContentAsString().Trim();
              continue;
            case "språk" when nameDepth >= 0:
              place.NameLanguage = reader.ReadElementContentAsString().Trim();
              continue;
            case "komplettskrivemåte" when nameDepth >= 0:
              {
                // The first spelling of a name holds; read every one to move past it.
                var spelling = reader.ReadElementContentAsString().Trim();
                place.NameText ??= spelling;
                continue;
              }

            case "pos" or "posList":
              ParseCoordinates(reader.ReadElementContentAsString(), coordinates);
              continue;
            case "navneobjekttype":
              place.Type = reader.ReadElementContentAsString().Trim();
              continue;
            case "navneobjektgruppe":
              place.Group = reader.ReadElementContentAsString().Trim();
              continue;
            case "stedsnummer":
              place.PlaceNumber = long.TryParse(reader.ReadElementContentAsString().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
              continue;
            case "Kommune":
              inFirstMunicipality = place.MunicipalityNumber is null;
              municipalityDepth = reader.Depth;
              reader.Read();
              continue;
            case "kommunenummer" when municipalityDepth >= 0 && inFirstMunicipality:
              place.MunicipalityNumber = reader.ReadElementContentAsString().Trim();
              continue;
            case "kommunenavn" when municipalityDepth >= 0 && inFirstMunicipality:
              place.MunicipalityName = reader.ReadElementContentAsString().Trim();
              continue;
            case "fylkesnummer" when municipalityDepth >= 0 && inFirstMunicipality:
              place.CountyNumber = reader.ReadElementContentAsString().Trim();
              continue;
            case "fylkesnavn" when municipalityDepth >= 0 && inFirstMunicipality:
              place.CountyName = reader.ReadElementContentAsString().Trim();
              continue;
          }
        }
      }
      else if (reader.NodeType == XmlNodeType.EndElement && place is not null)
      {
        if (reader.LocalName == "Stedsnavn" && reader.Depth == nameDepth)
        {
          place.EndName();
          nameDepth = -1;
        }
        else if (reader.LocalName == "Kommune" && reader.Depth == municipalityDepth)
        {
          municipalityDepth = -1;
          inFirstMunicipality = false;
        }
        else if (reader.LocalName == "Sted")
        {
          if (place.Finish(coordinates) is { } finished)
          {
            yield return finished;
          }

          place = null;
        }
      }

      reader.Read();
    }
  }

  private static void ParseCoordinates(string text, List<(double Lat, double Lon)> coordinates)
  {
    var span = text.AsSpan();
    double? pending = null;
    foreach (var range in span.SplitAny(" \t\r\n"))
    {
      var token = span[range];
      if (token.IsEmpty || !double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
      {
        continue;
      }

      if (pending is { } lat)
      {
        coordinates.Add((lat, value));
        pending = null;
      }
      else
      {
        pending = value;
      }
    }
  }

  private sealed class PlaceBuilder
  {
    private (bool NotMain, bool NotNorwegian)? bestRank;

    public string? NameStatus { get; set; }
    public string? NameLanguage { get; set; }
    public string? NameText { get; set; }
    public string? BestName { get; private set; }
    public string Type { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public long PlaceNumber { get; set; }
    public string? MunicipalityNumber { get; set; }
    public string? MunicipalityName { get; set; }
    public string? CountyNumber { get; set; }
    public string? CountyName { get; set; }

    public void BeginName()
    {
      NameStatus = null;
      NameLanguage = null;
      NameText = null;
    }

    public void EndName()
    {
      var status = NameStatus ?? string.Empty;
      if (string.IsNullOrEmpty(NameText) || status is not ("hovednavn" or "sidenavn" or ""))
      {
        return;
      }

      var rank = (status != "hovednavn", (NameLanguage ?? string.Empty) != "norsk");
      if (bestRank is null || rank.CompareTo(bestRank.Value) < 0)
      {
        bestRank = rank;
        BestName = NameText.Replace('\t', ' ');
      }
    }

    public RawPlace? Finish(List<(double Lat, double Lon)> coordinates)
    {
      if (BestName is null || coordinates.Count == 0 || Type == "adressenavn")
      {
        return null;
      }

      double south = 90, west = 180, north = -90, east = -180;
      foreach (var (lat, lon) in coordinates)
      {
        south = Math.Min(south, lat);
        north = Math.Max(north, lat);
        west = Math.Min(west, lon);
        east = Math.Max(east, lon);
      }

      var (pointLat, pointLon) = coordinates.Count == 1
              ? coordinates[0]
              : Group is "veg" or "elv" && coordinates.Distinct().Take(3).Count() > 2
                      ? coordinates[coordinates.Count / 2]
                      : ((south + north) / 2, (west + east) / 2);
      return new RawPlace(pointLat, pointLon, south, west, north, east, BestName, Type, PlaceNumber, MunicipalityNumber, MunicipalityName, CountyNumber, CountyName);
    }
  }

  // The lower-case parts of every name, with the municipality's parts as a shared field.
  private static TextSearchIndex BuildSearchIndex(PlaceNameRegister register)
  {
    var tokenIndex = new Dictionary<string, int>(StringComparer.Ordinal);
    var tokens = new List<string>();
    int TokenOf(string part)
    {
      if (!tokenIndex.TryGetValue(part, out var t))
      {
        t = tokens.Count;
        tokenIndex[part] = t;
        tokens.Add(part);
      }

      return t;
    }

    var rowTokenStart = new int[register.Count + 1];
    var rowTokens = new List<int>(register.Count * 2);
    for (var i = 0; i < register.Count; i++)
    {
      rowTokenStart[i] = rowTokens.Count;
      rowTokens.AddRange(AddressRegister.Parts(register.Name(i)).Distinct(StringComparer.Ordinal).Select(TokenOf));
    }

    rowTokenStart[register.Count] = rowTokens.Count;
    var municipalityTokenStart = new int[register.municipalities.Length + 1];
    var municipalityTokens = new List<int>();
    for (var m = 0; m < register.municipalities.Length; m++)
    {
      municipalityTokenStart[m] = municipalityTokens.Count;
      municipalityTokens.AddRange(AddressRegister.Parts(register.municipalities[m].Name).Distinct(StringComparer.Ordinal).Select(TokenOf));
    }

    municipalityTokenStart[register.municipalities.Length] = municipalityTokens.Count;
    return new TextSearchIndex(
            register.Count,
            [.. tokens],
            rowTokenStart,
            [.. rowTokens],
            [new SearchField(register.municipalities.Length, row => register.municipality[row], municipalityTokenStart, [.. municipalityTokens])]);
  }
}
