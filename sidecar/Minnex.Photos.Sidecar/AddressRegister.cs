using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>One address of the address register; <see cref="Metres"/> is set for lookups near a position.</summary>
public sealed record AddressRecord(
        double Lat,
        double Lon,
        string Text,
        string Postcode,
        string PostTown,
        string Municipality,
        string MunicipalityNumber,
        string? BuiltUpArea,
        string? LocalArea,
        string? LocalAreaNumber,
        int? Metres = null);

/// <summary>An address in view, for house numbers on a street map.</summary>
public sealed record AddressLabel(double Lat, double Lon, string HouseNumber, string Text);

/// <summary>
/// Norway's national address register (Kartverket, Matrikkelen – Adresse, EPSG:4258 CSV) as a compact
/// in-memory index: positions on a grid of 0.005° latitude × 0.01° longitude for lookups near a point
/// and in a box, and the lower-case parts of "address postcode post town" for text search. Rows are
/// stored in grid order. Repeated values (postcodes, post towns, municipalities, built-up areas and
/// local statistical areas) are kept once in tables.
/// </summary>
public sealed class AddressRegister
{
  public const string SourceName = "Kartverket, Matrikkelen – Adresse (CC BY 4.0)";
  public const int DefaultReverseRadiusMetres = 150;
  public const int DefaultReverseLimit = 5;
  public const int DefaultBoxLimit = 4_000;
  public const int DefaultSearchLimit = 8;

  /// <summary>Text search scores at most this many matching rows, in stored order.</summary>
  public const int SearchHitLimit = 20_000;

  private const string IndexKind = "addresses";
  private const int IndexVersion = 1;
  private const double CellsPerDegreeLat = 200;
  private const double CellsPerDegreeLon = 100;
  private const long CellOffset = 36_000;
  private const long CellStride = 100_000;

  private readonly int[] latE6;
  private readonly int[] lonE6;
  private readonly byte[] text;
  private readonly int[] textStart;
  private readonly ushort[] postcode;
  private readonly ushort[] postTown;
  private readonly ushort[] municipality;
  private readonly ushort[] builtUpArea;
  private readonly ushort[] localArea;
  private readonly string[] postcodes;
  private readonly string[] postTowns;
  private readonly string[] municipalityNumbers;
  private readonly string[] municipalityNames;
  private readonly string[] builtUpAreas;
  private readonly string[] localAreaNumbers;
  private readonly string[] localAreaNames;
  private readonly string[] tokens;
  private readonly int[] rowTokenStart;
  private readonly int[] rowTokens;
  private readonly int[] postcodeToken;
  private readonly int[] postTownTokenStart;
  private readonly int[] postTownTokens;
  private readonly long[] cellKeys;
  private readonly int[] cellStart;

  // The address that stands for each municipality and each local statistical area: the one
  // nearest the median position of their addresses, and the number of addresses in each.
  private readonly int[] municipalityRepresentative;
  private readonly int[] municipalityAddressCount;
  private readonly int[] localAreaRepresentative;
  private readonly Dictionary<(ushort Municipality, ushort PostTown), int> postTownRepresentative;
  private readonly Lazy<TextSearchIndex> searchIndex;

  private AddressRegister(Builder built)
  {
    latE6 = built.LatE6;
    lonE6 = built.LonE6;
    text = built.Text;
    textStart = built.TextStart;
    postcode = built.Postcode;
    postTown = built.PostTown;
    municipality = built.Municipality;
    builtUpArea = built.BuiltUpArea;
    localArea = built.LocalArea;
    postcodes = built.Postcodes;
    postTowns = built.PostTowns;
    municipalityNumbers = built.MunicipalityNumbers;
    municipalityNames = built.MunicipalityNames;
    builtUpAreas = built.BuiltUpAreas;
    localAreaNumbers = built.LocalAreaNumbers;
    localAreaNames = built.LocalAreaNames;
    tokens = built.Tokens;
    rowTokenStart = built.RowTokenStart;
    rowTokens = built.RowTokens;
    postcodeToken = built.PostcodeToken;
    postTownTokenStart = built.PostTownTokenStart;
    postTownTokens = built.PostTownTokens;
    cellKeys = built.CellKeys;
    cellStart = built.CellStart;
    municipalityRepresentative = built.MunicipalityRepresentative;
    municipalityAddressCount = built.MunicipalityAddressCount;
    localAreaRepresentative = built.LocalAreaRepresentative;
    postTownRepresentative = built.PostTownRepresentative;
    searchIndex = new Lazy<TextSearchIndex>(BuildSearchIndex);
  }

  public int Count => latE6.Length;

  /// <summary>
  /// The address register CSV under <paramref name="addressesDirectory"/>: an extracted .csv whose
  /// header names adresseTekst, else the first .zip that holds a .csv.
  /// </summary>
  public static string? FindSource(string addressesDirectory)
  {
    if (!Directory.Exists(addressesDirectory))
    {
      return null;
    }

    foreach (var csv in Directory.EnumerateFiles(addressesDirectory, "*.csv", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
    {
      using var reader = new StreamReader(csv, Encoding.UTF8);
      if (reader.ReadLine()?.Contains("adresseTekst", StringComparison.Ordinal) == true)
      {
        return csv;
      }
    }

    foreach (var zip in Directory.EnumerateFiles(addressesDirectory, "*.zip", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
    {
      using var archive = ZipFile.OpenRead(zip);
      if (archive.Entries.Any(entry => entry.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)))
      {
        return zip;
      }
    }

    return null;
  }

  /// <summary>Loads the index of <paramref name="source"/> from <paramref name="indexPath"/>, building and saving it first when it is missing or stale.</summary>
  public static AddressRegister Load(string source, string indexPath)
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

  /// <summary>Parses the register CSV (or the first CSV inside a zip) into an index.</summary>
  public static AddressRegister Build(string source)
  {
    if (source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
    {
      using var archive = ZipFile.OpenRead(source);
      var entry = archive.Entries.First(entry => entry.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
      using var stream = entry.Open();
      return Build(stream);
    }

    using var file = File.OpenRead(source);
    return Build(file);
  }

  public static AddressRegister Build(Stream csv) => new(Builder.Read(csv));

  public AddressRecord Record(int row, double? metres = null) => new(
          latE6[row] / 1e6,
          lonE6[row] / 1e6,
          Text(row),
          postcodes[postcode[row]],
          postTowns[postTown[row]],
          municipalityNames[municipality[row]],
          municipalityNumbers[municipality[row]],
          NullIfEmpty(builtUpAreas[builtUpArea[row]]),
          NullIfEmpty(localAreaNames[localArea[row]]),
          NullIfEmpty(localAreaNumbers[localArea[row]]),
          metres is null ? null : (int)Math.Round(metres.Value));

  public double Lat(int row) => latE6[row] / 1e6;
  public double Lon(int row) => lonE6[row] / 1e6;
  public string Text(int row) => Encoding.UTF8.GetString(text, textStart[row], textStart[row + 1] - textStart[row]);
  public string PostTown(int row) => postTowns[postTown[row]];
  public string MunicipalityNumber(int row) => municipalityNumbers[municipality[row]];
  public string MunicipalityName(int row) => municipalityNames[municipality[row]];
  public string? LocalArea(int row) => NullIfEmpty(localAreaNames[localArea[row]]);
  public string? LocalAreaNumber(int row) => NullIfEmpty(localAreaNumbers[localArea[row]]);

  /// <summary>The address that stands for a municipality (by number): the one nearest the median position of its addresses.</summary>
  public int? MunicipalityRepresentative(string municipalityNumber)
  {
    var index = Array.IndexOf(municipalityNumbers, municipalityNumber);
    return index < 0 || municipalityRepresentative[index] < 0 ? null : municipalityRepresentative[index];
  }

  /// <summary>The number of addresses in a municipality (by number).</summary>
  public int MunicipalityAddressCount(string municipalityNumber)
  {
    var index = Array.IndexOf(municipalityNumbers, municipalityNumber);
    return index < 0 ? 0 : municipalityAddressCount[index];
  }

  /// <summary>The municipality numbers of the register, with the register's name of each.</summary>
  public IEnumerable<(string Number, string Name)> Municipalities() => municipalityNumbers
          .Select((number, index) => (number, municipalityNames[index]))
          .Where(pair => pair.number.Length > 0);

  /// <summary>The address that stands for the local statistical area of <paramref name="row"/>.</summary>
  public int LocalAreaRepresentative(int row) => localAreaRepresentative[localArea[row]];

  /// <summary>The address that stands for the post town of <paramref name="row"/> within its municipality.</summary>
  public int PostTownRepresentative(int row) =>
          postTownRepresentative.TryGetValue((municipality[row], postTown[row]), out var representative) ? representative : row;

  /// <summary>
  /// The nearest address within <paramref name="maxMetres"/>: first looked for within 300 m, where a
  /// town's cells hold thousands of addresses, then within the whole distance.
  /// </summary>
  public (int Row, double Metres)? Nearest(double lat, double lon, double maxMetres)
  {
    var close = NearestWithin(lat, lon, Math.Min(maxMetres, 300));
    return close ?? (maxMetres > 300 ? NearestWithin(lat, lon, maxMetres) : null);
  }

  /// <summary>Addresses within <paramref name="radiusMetres"/>, nearest first, at most <paramref name="limit"/>.</summary>
  public IReadOnlyList<AddressRecord> Reverse(double lat, double lon, double radiusMetres = DefaultReverseRadiusMetres, int limit = DefaultReverseLimit)
  {
    var found = new List<(double Metres, int Row)>();
    ForEachCandidate(lat, lon, radiusMetres, row =>
    {
      var metres = GeoMath.Metres(lat, lon, Lat(row), Lon(row));
      if (metres <= radiusMetres)
      {
        found.Add((metres, row));
      }
    });
    return found
            .OrderBy(hit => hit.Metres)
            .ThenBy(hit => hit.Row)
            .Take(Math.Max(0, limit))
            .Select(hit => Record(hit.Row, hit.Metres))
            .ToList();
  }

  /// <summary>Every address in the box with its house number (the trailing number and letter of its text), at most <paramref name="limit"/>.</summary>
  public IReadOnlyList<AddressLabel> InBox(double south, double west, double north, double east, int limit = DefaultBoxLimit)
  {
    var labels = new List<AddressLabel>();
    if (!(south <= north && west <= east) || limit <= 0)
    {
      return labels;
    }

    var southE6 = (int)Math.Floor(south * 1e6);
    var northE6 = (int)Math.Ceiling(north * 1e6);
    var westE6 = (int)Math.Floor(west * 1e6);
    var eastE6 = (int)Math.Ceiling(east * 1e6);
    var (y0, x0) = CellOf(south, west);
    var (y1, x1) = CellOf(north, east);
    for (var y = y0; y <= y1 && labels.Count < limit; y++)
    {
      foreach (var row in RowsInCellRange(y, x0, x1))
      {
        if (latE6[row] < southE6 || latE6[row] > northE6 || lonE6[row] < westE6 || lonE6[row] > eastE6)
        {
          continue;
        }

        var address = Text(row);
        labels.Add(new AddressLabel(latE6[row] / 1e6, lonE6[row] / 1e6, HouseNumber(address), address));
        if (labels.Count >= limit)
        {
          break;
        }
      }
    }

    return labels;
  }

  /// <summary>
  /// Text search: the text is split at spaces and commas, and every word must appear in
  /// "address postcode post town" (case ignored). A word scores 3 when it is a whole part, 2 when a
  /// part starts with it, 1 when it is inside a part. Results are ordered by score, then by the
  /// shorter text. At most <see cref="SearchHitLimit"/> matching rows are scored.
  /// </summary>
  public IReadOnlyList<AddressRecord> Search(string query, int limit = DefaultSearchLimit)
  {
    var words = SearchWords(query);
    if (words.Length == 0 || limit <= 0)
    {
      return [];
    }

    return searchIndex.Value.Search(words, SearchHitLimit)
            .Select(hit => (hit.Row, hit.Score, Length: SearchTextLength(hit.Row)))
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Length)
            .Take(limit)
            .Select(hit => Record(hit.Row))
            .ToList();
  }

  /// <summary>Builds the search index now instead of on the first search.</summary>
  public void PrepareSearch() => _ = searchIndex.Value;

  /// <summary>The words of a search text: lower case, split at white space and commas.</summary>
  public static string[] SearchWords(string? query) => (query ?? string.Empty)
          .ToLowerInvariant()
          .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
          .SelectMany(part => part.Split(',', StringSplitOptions.RemoveEmptyEntries))
          .ToArray();

  /// <summary>The house number of an address text: its trailing number and letter, without spaces.</summary>
  public static string HouseNumber(string address)
  {
    var end = address.Length;
    var start = end;
    if (start > 0 && char.IsAsciiLetter(address[start - 1]))
    {
      start--;
    }

    var letterStart = start;
    while (start > 0 && char.IsWhiteSpace(address[start - 1]))
    {
      start--;
    }

    var digitsEnd = start;
    while (start > 0 && char.IsAsciiDigit(address[start - 1]))
    {
      start--;
    }

    if (start == digitsEnd)
    {
      // No digits right before the letter: try the trailing digits alone.
      start = end;
      while (start > 0 && char.IsAsciiDigit(address[start - 1]))
      {
        start--;
      }

      return address[start..end];
    }

    return address[start..digitsEnd] + address[letterStart..end];
  }

  public static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

  internal void Save(BinaryWriter writer)
  {
    writer.WriteArray(latE6);
    writer.WriteArray(lonE6);
    writer.WriteArray(text);
    writer.WriteArray(textStart);
    writer.WriteArray(postcode);
    writer.WriteArray(postTown);
    writer.WriteArray(municipality);
    writer.WriteArray(builtUpArea);
    writer.WriteArray(localArea);
    writer.WriteStrings(postcodes);
    writer.WriteStrings(postTowns);
    writer.WriteStrings(municipalityNumbers);
    writer.WriteStrings(municipalityNames);
    writer.WriteStrings(builtUpAreas);
    writer.WriteStrings(localAreaNumbers);
    writer.WriteStrings(localAreaNames);
    writer.WriteStrings(tokens);
    writer.WriteArray(rowTokenStart);
    writer.WriteArray(rowTokens);
    writer.WriteArray(postcodeToken);
    writer.WriteArray(postTownTokenStart);
    writer.WriteArray(postTownTokens);
    writer.WriteArray(cellKeys);
    writer.WriteArray(cellStart);
    writer.WriteArray(municipalityRepresentative);
    writer.WriteArray(municipalityAddressCount);
    writer.WriteArray(localAreaRepresentative);
    writer.Write(postTownRepresentative.Count);
    foreach (var ((m, p), row) in postTownRepresentative)
    {
      writer.Write(m);
      writer.Write(p);
      writer.Write(row);
    }
  }

  // Reads an index in the order Save writes it.
  private static AddressRegister Read(BinaryReader reader) => new(new Builder
  {
    LatE6 = reader.ReadArray<int>(),
    LonE6 = reader.ReadArray<int>(),
    Text = reader.ReadArray<byte>(),
    TextStart = reader.ReadArray<int>(),
    Postcode = reader.ReadArray<ushort>(),
    PostTown = reader.ReadArray<ushort>(),
    Municipality = reader.ReadArray<ushort>(),
    BuiltUpArea = reader.ReadArray<ushort>(),
    LocalArea = reader.ReadArray<ushort>(),
    Postcodes = reader.ReadStrings(),
    PostTowns = reader.ReadStrings(),
    MunicipalityNumbers = reader.ReadStrings(),
    MunicipalityNames = reader.ReadStrings(),
    BuiltUpAreas = reader.ReadStrings(),
    LocalAreaNumbers = reader.ReadStrings(),
    LocalAreaNames = reader.ReadStrings(),
    Tokens = reader.ReadStrings(),
    RowTokenStart = reader.ReadArray<int>(),
    RowTokens = reader.ReadArray<int>(),
    PostcodeToken = reader.ReadArray<int>(),
    PostTownTokenStart = reader.ReadArray<int>(),
    PostTownTokens = reader.ReadArray<int>(),
    CellKeys = reader.ReadArray<long>(),
    CellStart = reader.ReadArray<int>(),
    MunicipalityRepresentative = reader.ReadArray<int>(),
    MunicipalityAddressCount = reader.ReadArray<int>(),
    LocalAreaRepresentative = reader.ReadArray<int>(),
    PostTownRepresentative = ReadPairMap(reader),
  });

  private static Dictionary<(ushort, ushort), int> ReadPairMap(BinaryReader reader)
  {
    var count = reader.ReadInt32();
    var map = new Dictionary<(ushort, ushort), int>(count);
    for (var i = 0; i < count; i++)
    {
      map[(reader.ReadUInt16(), reader.ReadUInt16())] = reader.ReadInt32();
    }

    return map;
  }

  private (int Row, double Metres)? NearestWithin(double lat, double lon, double radiusMetres)
  {
    var best = -1;
    var bestMetres = radiusMetres;
    ForEachCandidate(lat, lon, radiusMetres, row =>
    {
      var metres = GeoMath.Metres(lat, lon, Lat(row), Lon(row));
      if (metres < bestMetres)
      {
        bestMetres = metres;
        best = row;
      }
    });
    return best < 0 ? null : (best, bestMetres);
  }

  private void ForEachCandidate(double lat, double lon, double radiusMetres, Action<int> visit)
  {
    var dLat = GeoMath.LatitudeDegrees(radiusMetres);
    var dLon = GeoMath.LongitudeDegrees(radiusMetres, lat);
    var (y0, x0) = CellOf(lat - dLat, lon - dLon);
    var (y1, x1) = CellOf(lat + dLat, lon + dLon);
    for (var y = y0; y <= y1; y++)
    {
      foreach (var row in RowsInCellRange(y, x0, x1))
      {
        visit(row);
      }
    }
  }

  // The rows of the cells (y, x0) to (y, x1): one contiguous run in grid order.
  private IEnumerable<int> RowsInCellRange(long y, long x0, long x1)
  {
    var first = LowerBound(cellKeys, Key(y, x0));
    var last = LowerBound(cellKeys, Key(y, x1) + 1);
    if (first >= last)
    {
      yield break;
    }

    for (var row = cellStart[first]; row < cellStart[last]; row++)
    {
      yield return row;
    }
  }

  private static int LowerBound(long[] keys, long key)
  {
    var low = 0;
    var high = keys.Length;
    while (low < high)
    {
      var middle = (low + high) >>> 1;
      if (keys[middle] < key)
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

  private static (long Y, long X) CellOf(double lat, double lon) =>
          ((long)Math.Floor(lat * CellsPerDegreeLat), (long)Math.Floor(lon * CellsPerDegreeLon));

  private static long Key(long y, long x) => ((y + CellOffset) * CellStride) + x + CellOffset;

  private int SearchTextLength(int row) =>
          Encoding.UTF8.GetCharCount(text, textStart[row], textStart[row + 1] - textStart[row])
          + 1 + postcodes[postcode[row]].Length + 1 + postTowns[postTown[row]].Length;

  private TextSearchIndex BuildSearchIndex() => new(
          Count,
          tokens,
          rowTokenStart,
          rowTokens,
          [
                  new SearchField(postcodes.Length, row => postcode[row], PostcodeTokenStart(), postcodeToken.Where(token => token >= 0).ToArray()),
                  new SearchField(postTowns.Length, row => postTown[row], postTownTokenStart, postTownTokens),
          ]);

  // Each postcode has at most one token (none for an empty postcode).
  private int[] PostcodeTokenStart()
  {
    var start = new int[postcodeToken.Length + 1];
    for (var p = 0; p < postcodeToken.Length; p++)
    {
      start[p + 1] = start[p] + (postcodeToken[p] >= 0 ? 1 : 0);
    }

    return start;
  }

  /// <summary>The lower-case parts of a text, split at white space and commas.</summary>
  internal static IEnumerable<string> Parts(string value) => SearchWords(value);

  /// <summary>
  /// Title case as the register's upper-case post towns and municipalities need it: a letter after
  /// a letter is lower case, any other letter upper case ("NORD-ODAL" → "Nord-Odal").
  /// </summary>
  public static string TitleCase(string value)
  {
    var chars = value.ToCharArray();
    var afterLetter = false;
    for (var i = 0; i < chars.Length; i++)
    {
      if (char.IsLetter(chars[i]))
      {
        chars[i] = afterLetter ? char.ToLowerInvariant(chars[i]) : char.ToUpperInvariant(chars[i]);
        afterLetter = true;
      }
      else
      {
        afterLetter = false;
      }
    }

    return new string(chars);
  }

  private sealed class Builder
  {
    public int[] LatE6 = [];
    public int[] LonE6 = [];
    public byte[] Text = [];
    public int[] TextStart = [];
    public ushort[] Postcode = [];
    public ushort[] PostTown = [];
    public ushort[] Municipality = [];
    public ushort[] BuiltUpArea = [];
    public ushort[] LocalArea = [];
    public string[] Postcodes = [];
    public string[] PostTowns = [];
    public string[] MunicipalityNumbers = [];
    public string[] MunicipalityNames = [];
    public string[] BuiltUpAreas = [];
    public string[] LocalAreaNumbers = [];
    public string[] LocalAreaNames = [];
    public string[] Tokens = [];
    public int[] RowTokenStart = [];
    public int[] RowTokens = [];
    public int[] PostcodeToken = [];
    public int[] PostTownTokenStart = [];
    public int[] PostTownTokens = [];
    public long[] CellKeys = [];
    public int[] CellStart = [];
    public int[] MunicipalityRepresentative = [];
    public int[] MunicipalityAddressCount = [];
    public int[] LocalAreaRepresentative = [];
    public Dictionary<(ushort, ushort), int> PostTownRepresentative = [];

    public static Builder Read(Stream csv)
    {
      using var reader = new StreamReader(csv, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 20);
      var header = (reader.ReadLine() ?? throw new InvalidDataException("The address register CSV is empty.")).TrimStart('﻿').Split(';');
      int Column(string name)
      {
        var index = Array.IndexOf(header, name);
        return index >= 0 ? index : throw new InvalidDataException($"The address register CSV has no '{name}' column.");
      }

      var columns = new[]
      {
              Column("Nord"), Column("Øst"), Column("adresseTekst"), Column("postnummer"), Column("poststed"),
              Column("kommunenavn"), Column("kommunenummer"), Column("tettstednavn"), Column("grunnkretsnummer"),
              Column("grunnkretsnavn"), Column("EPSG-kode"),
      };
      var wanted = new int[header.Length];
      Array.Fill(wanted, -1);
      for (var i = 0; i < columns.Length; i++)
      {
        wanted[columns[i]] = i;
      }

      var rows = new List<RawRow>(2_700_000);
      var postcodes = new Table();
      var postTowns = new Table();
      var municipalities = new Table();
      var municipalityNames = new List<string>();
      var builtUp = new Table();
      var localAreas = new Table();
      var localAreaNames = new List<string>();
      var values = new string[columns.Length];
      string? line;
      while ((line = reader.ReadLine()) is not null)
      {
        if (line.Length == 0)
        {
          continue;
        }

        Array.Clear(values);
        var column = 0;
        var start = 0;
        for (var i = 0; i <= line.Length; i++)
        {
          if (i < line.Length && line[i] != ';')
          {
            continue;
          }

          if (column < wanted.Length && wanted[column] >= 0)
          {
            values[wanted[column]] = line[start..i];
          }

          column++;
          start = i + 1;
        }

        if (values[10] is { Length: > 0 } epsg && epsg != "4258")
        {
          continue;
        }

        if (!double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
                || !double.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
                || !GeoMath.IsPosition(lat, lon))
        {
          continue;
        }

        var municipalityIndex = municipalities.Index(values[6] ?? string.Empty);
        if (municipalityIndex == municipalityNames.Count)
        {
          municipalityNames.Add(TitleCase(values[5] ?? string.Empty));
        }

        var localAreaIndex = localAreas.Index(values[8] ?? string.Empty);
        if (localAreaIndex == localAreaNames.Count)
        {
          localAreaNames.Add((values[9] ?? string.Empty).Replace('\t', ' '));
        }

        rows.Add(new RawRow(
                (int)Math.Round(lat * 1e6),
                (int)Math.Round(lon * 1e6),
                (values[2] ?? string.Empty).Replace('\t', ' '),
                postcodes.Index(values[3] ?? string.Empty),
                postTowns.Index(TitleCase(values[4] ?? string.Empty)),
                municipalityIndex,
                builtUp.Index(values[7] ?? string.Empty),
                localAreaIndex));
      }

      if (Math.Max(Math.Max(postcodes.Count, postTowns.Count), Math.Max(Math.Max(municipalities.Count, builtUp.Count), localAreas.Count)) > ushort.MaxValue)
      {
        throw new InvalidDataException("The address register has more distinct values than the index can hold.");
      }

      return Assemble(rows, postcodes.Values, postTowns.Values, municipalities.Values, [.. municipalityNames], builtUp.Values, localAreas.Values, [.. localAreaNames]);
    }

    private static Builder Assemble(
            List<RawRow> rows,
            string[] postcodes,
            string[] postTowns,
            string[] municipalityNumbers,
            string[] municipalityNames,
            string[] builtUpAreas,
            string[] localAreaNumbers,
            string[] localAreaNames)
    {
      var keyed = new (long Key, int Index)[rows.Count];
      for (var i = 0; i < rows.Count; i++)
      {
        var (y, x) = CellOf(rows[i].LatE6 / 1e6, rows[i].LonE6 / 1e6);
        keyed[i] = (AddressRegister.Key(y, x), i);
      }

      Array.Sort(keyed);
      var n = rows.Count;
      var built = new Builder
      {
        LatE6 = new int[n],
        LonE6 = new int[n],
        TextStart = new int[n + 1],
        Postcode = new ushort[n],
        PostTown = new ushort[n],
        Municipality = new ushort[n],
        BuiltUpArea = new ushort[n],
        LocalArea = new ushort[n],
        Postcodes = postcodes,
        PostTowns = postTowns,
        MunicipalityNumbers = municipalityNumbers,
        MunicipalityNames = municipalityNames,
        BuiltUpAreas = builtUpAreas,
        LocalAreaNumbers = localAreaNumbers,
        LocalAreaNames = localAreaNames,
        RowTokenStart = new int[n + 1],
      };
      var textBytes = new MemoryStream();
      var tokenIndex = new Table();
      var rowTokens = new List<int>(n * 3);
      var cellKeys = new List<long>();
      var cellStart = new List<int>();
      for (var row = 0; row < n; row++)
      {
        var raw = rows[keyed[row].Index];
        if (cellKeys.Count == 0 || cellKeys[^1] != keyed[row].Key)
        {
          cellKeys.Add(keyed[row].Key);
          cellStart.Add(row);
        }

        built.LatE6[row] = raw.LatE6;
        built.LonE6[row] = raw.LonE6;
        built.TextStart[row] = (int)textBytes.Length;
        textBytes.Write(Encoding.UTF8.GetBytes(raw.Text));
        built.Postcode[row] = (ushort)raw.Postcode;
        built.PostTown[row] = (ushort)raw.PostTown;
        built.Municipality[row] = (ushort)raw.Municipality;
        built.BuiltUpArea[row] = (ushort)raw.BuiltUpArea;
        built.LocalArea[row] = (ushort)raw.LocalArea;
        built.RowTokenStart[row] = rowTokens.Count;
        foreach (var part in Parts(raw.Text).Distinct(StringComparer.Ordinal))
        {
          rowTokens.Add(tokenIndex.Index(part));
        }
      }

      built.TextStart[n] = (int)textBytes.Length;
      built.RowTokenStart[n] = rowTokens.Count;
      cellStart.Add(n);
      built.Text = textBytes.ToArray();
      built.RowTokens = [.. rowTokens];
      built.CellKeys = [.. cellKeys];
      built.CellStart = [.. cellStart];

      built.PostcodeToken = postcodes.Select(code => Parts(code).FirstOrDefault() is { } part ? tokenIndex.Index(part) : -1).ToArray();
      var townTokens = new List<int>();
      built.PostTownTokenStart = new int[postTowns.Length + 1];
      for (var p = 0; p < postTowns.Length; p++)
      {
        built.PostTownTokenStart[p] = townTokens.Count;
        townTokens.AddRange(Parts(postTowns[p]).Distinct(StringComparer.Ordinal).Select(tokenIndex.Index));
      }

      built.PostTownTokenStart[postTowns.Length] = townTokens.Count;
      built.PostTownTokens = [.. townTokens];
      built.Tokens = tokenIndex.Values;

      built.MunicipalityRepresentative = Representatives(built, municipalityNumbers.Length, row => built.Municipality[row]);
      built.MunicipalityAddressCount = new int[municipalityNumbers.Length];
      foreach (var m in built.Municipality)
      {
        built.MunicipalityAddressCount[m]++;
      }

      built.LocalAreaRepresentative = Representatives(built, localAreaNumbers.Length, row => built.LocalArea[row]);
      var pairs = new Dictionary<(ushort, ushort), int>();
      for (var row = 0; row < n; row++)
      {
        pairs.TryAdd((built.Municipality[row], built.PostTown[row]), pairs.Count);
      }

      var pairRepresentative = Representatives(built, pairs.Count, row => pairs[(built.Municipality[row], built.PostTown[row])]);
      foreach (var (pair, index) in pairs)
      {
        built.PostTownRepresentative[pair] = pairRepresentative[index];
      }

      return built;
    }

    // Per group: the row nearest the median latitude and median longitude of the group's rows.
    private static int[] Representatives(Builder built, int groups, Func<int, int> groupOf)
    {
      var members = new List<int>[groups];
      for (var row = 0; row < built.LatE6.Length; row++)
      {
        (members[groupOf(row)] ??= []).Add(row);
      }

      var representative = new int[groups];
      for (var g = 0; g < groups; g++)
      {
        var rows = members[g];
        if (rows is null || rows.Count == 0)
        {
          representative[g] = -1;
          continue;
        }

        var lats = rows.Select(row => built.LatE6[row]).Order().ToArray();
        var lons = rows.Select(row => built.LonE6[row]).Order().ToArray();
        var medianLat = lats[lats.Length / 2] / 1e6;
        var medianLon = lons[lons.Length / 2] / 1e6;
        representative[g] = rows.MinBy(row => GeoMath.Metres(medianLat, medianLon, built.LatE6[row] / 1e6, built.LonE6[row] / 1e6));
      }

      return representative;
    }
  }

  private readonly record struct RawRow(int LatE6, int LonE6, string Text, int Postcode, int PostTown, int Municipality, int BuiltUpArea, int LocalArea);

  private sealed class Table
  {
    private readonly Dictionary<string, int> index = new(StringComparer.Ordinal);
    private readonly List<string> values = [];

    public int Count => values.Count;
    public string[] Values => [.. values];

    public int Index(string value)
    {
      if (!index.TryGetValue(value, out var i))
      {
        i = values.Count;
        index[value] = i;
        values.Add(value);
      }

      return i;
    }
  }
}
