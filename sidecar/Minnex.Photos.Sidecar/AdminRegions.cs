using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A first-level region (a county, state or province) of Natural Earth's admin-1 outlines, with its
/// ISO 3166-2 code when the outlines give one (DE-BY, FR-75, CH-ZH).
/// </summary>
public sealed record AdminRegion(
        int Index,
        string Code,
        string Name,
        string? CountryCode,
        string CountryName,
        double Lat,
        double Lon,
        string? Iso = null);

/// <summary>
/// Polygons with a fast point-in-polygon test: each ring's edges are bucketed in latitude bands, so
/// a test casts its ray only through the edges of one band. A polygon holds a point when its outer
/// ring does and none of its holes does (even-odd rule per ring).
/// </summary>
public sealed class PolygonSet
{
  private const double BandHeightDegrees = 0.05;

  private readonly List<Ring> rings = [];
  private readonly List<(int First, int Count)> polygons = [];

  public int Count => polygons.Count;

  /// <summary>Adds a polygon from GeoJSON-style rings of [lon, lat] pairs (outer ring first); returns its index.</summary>
  public int Add(IReadOnlyList<double[]> ringsOfPolygon)
  {
    var first = rings.Count;
    foreach (var ring in ringsOfPolygon)
    {
      rings.Add(new Ring(ring));
    }

    polygons.Add((first, ringsOfPolygon.Count));
    return polygons.Count - 1;
  }

  public (double MinLon, double MinLat, double MaxLon, double MaxLat) Bounds(int polygon)
  {
    var outer = rings[polygons[polygon].First];
    return (outer.MinX, outer.MinY, outer.MaxX, outer.MaxY);
  }

  public bool Contains(int polygon, double lat, double lon)
  {
    var (first, count) = polygons[polygon];
    if (count == 0 || !rings[first].Contains(lon, lat))
    {
      return false;
    }

    for (var hole = first + 1; hole < first + count; hole++)
    {
      if (rings[hole].Contains(lon, lat))
      {
        return false;
      }
    }

    return true;
  }

  private sealed class Ring
  {
    private readonly double[] xy;
    private readonly int[] bandStart;
    private readonly int[] bandEdges;

    public Ring(double[] xy)
    {
      this.xy = xy;
      var points = xy.Length / 2;
      MinX = MinY = double.PositiveInfinity;
      MaxX = MaxY = double.NegativeInfinity;
      for (var i = 0; i < points; i++)
      {
        MinX = Math.Min(MinX, xy[2 * i]);
        MaxX = Math.Max(MaxX, xy[2 * i]);
        MinY = Math.Min(MinY, xy[(2 * i) + 1]);
        MaxY = Math.Max(MaxY, xy[(2 * i) + 1]);
      }

      var bands = points == 0 ? 1 : Math.Max(1, (int)Math.Ceiling((MaxY - MinY) / BandHeightDegrees));
      var lists = new List<int>[bands];
      for (int i = 0, j = points - 1; i < points; j = i++)
      {
        var (b0, b1) = (Band(Math.Min(xy[(2 * i) + 1], xy[(2 * j) + 1]), bands), Band(Math.Max(xy[(2 * i) + 1], xy[(2 * j) + 1]), bands));
        for (var b = b0; b <= b1; b++)
        {
          (lists[b] ??= []).Add(i);
        }
      }

      bandStart = new int[bands + 1];
      var edges = new List<int>();
      for (var b = 0; b < bands; b++)
      {
        bandStart[b] = edges.Count;
        if (lists[b] is { } list)
        {
          edges.AddRange(list);
        }
      }

      bandStart[bands] = edges.Count;
      bandEdges = [.. edges];
    }

    public double MinX { get; }
    public double MinY { get; }
    public double MaxX { get; }
    public double MaxY { get; }

    public bool Contains(double x, double y)
    {
      if (x < MinX || x > MaxX || y < MinY || y > MaxY)
      {
        return false;
      }

      var points = xy.Length / 2;
      var band = Band(y, bandStart.Length - 1);
      var inside = false;
      for (var e = bandStart[band]; e < bandStart[band + 1]; e++)
      {
        var i = bandEdges[e];
        var j = i == 0 ? points - 1 : i - 1;
        double xi = xy[2 * i], yi = xy[(2 * i) + 1], xj = xy[2 * j], yj = xy[(2 * j) + 1];
        if ((yi > y) != (yj > y) && x < ((xj - xi) * (y - yi) / (yj - yi)) + xi)
        {
          inside = !inside;
        }
      }

      return inside;
    }

    private int Band(double y, int bands) => Math.Clamp((int)((y - MinY) / BandHeightDegrees), 0, bands - 1);
  }
}

/// <summary>
/// Natural Earth's first-level regions (admin-1, public domain) with the country each belongs to.
/// A position is in the region whose outline contains it. Off a coast, where the outlines (drawn at
/// 1:10 million) cut the shore short, <see cref="Nearby"/> finds the nearest region on rings of
/// 0.02°, 0.05°, 0.1° and 0.2° around the position (16 bearings each, about 25 km at most).
/// </summary>
public sealed class AdminRegions
{
  public const string SourceName = "Natural Earth admin-1 (public domain)";

  private const double GridDegrees = 1;
  private const string IndexKind = "regions";
  private const int IndexVersion = 2;

  private readonly List<AdminRegion> regions = [];
  private readonly List<int> polygonRegion = [];
  private readonly List<List<double[]>> polygonRings = [];
  private readonly PolygonSet polygons = new();
  private readonly Dictionary<(int Y, int X), List<int>> grid = [];

  public IReadOnlyList<AdminRegion> Regions => regions;

  /// <summary>The admin-1 GeoJSON in <paramref name="root"/> (ne_*_admin_1_*.geojson).</summary>
  public static string? FindSource(string root) => Directory.Exists(root)
          ? Directory.EnumerateFiles(root, "ne_*admin_1*.geojson").Order(StringComparer.Ordinal).FirstOrDefault()
          : null;

  public static AdminRegions Load(string path) => Load(File.ReadAllBytes(path));

  /// <summary>Loads the regions of <paramref name="path"/> from <paramref name="indexPath"/>, parsing the GeoJSON and writing the index first when it is missing or stale.</summary>
  public static AdminRegions Load(string path, string indexPath)
  {
    var signature = GeodataIndexFile.SourceSignature([path]);
    using (var reader = GeodataIndexFile.OpenReader(indexPath, IndexKind, IndexVersion, signature))
    {
      if (reader is not null)
      {
        var read = new AdminRegions();
        var regionCount = reader.ReadInt32();
        for (var i = 0; i < regionCount; i++)
        {
          var code = reader.ReadString();
          var name = reader.ReadString();
          var countryCode = reader.ReadString();
          var countryName = reader.ReadString();
          var lat = reader.ReadDouble();
          var lon = reader.ReadDouble();
          var iso = reader.ReadString();
          read.regions.Add(new AdminRegion(i, code, name, countryCode.Length == 0 ? null : countryCode, countryName, lat, lon, iso.Length == 0 ? null : iso));
        }

        var polygonCount = reader.ReadInt32();
        for (var p = 0; p < polygonCount; p++)
        {
          var region = reader.ReadInt32();
          var ringCount = reader.ReadInt32();
          var rings = new List<double[]>(ringCount);
          for (var r = 0; r < ringCount; r++)
          {
            rings.Add(reader.ReadArray<double>());
          }

          read.AddPolygon(region, rings);
        }

        return read;
      }
    }

    var loaded = Load(path);
    GeodataIndexFile.Write(indexPath, IndexKind, IndexVersion, signature, writer =>
    {
      writer.Write(loaded.regions.Count);
      foreach (var region in loaded.regions)
      {
        writer.Write(region.Code);
        writer.Write(region.Name);
        writer.Write(region.CountryCode ?? string.Empty);
        writer.Write(region.CountryName);
        writer.Write(region.Lat);
        writer.Write(region.Lon);
        writer.Write(region.Iso ?? string.Empty);
      }

      writer.Write(loaded.polygonRings.Count);
      for (var p = 0; p < loaded.polygonRings.Count; p++)
      {
        writer.Write(loaded.polygonRegion[p]);
        writer.Write(loaded.polygonRings[p].Count);
        foreach (var ring in loaded.polygonRings[p])
        {
          writer.WriteArray(ring);
        }
      }
    });
    return loaded;
  }

  public static AdminRegions Load(byte[] geojson)
  {
    var result = new AdminRegions();
    GeoJson.ForEachFeature(geojson, feature =>
    {
      if (!feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Object)
      {
        return;
      }

      var properties = feature.GetProperty("properties");
      var name = GeoJson.Text(properties, "name_en") ?? GeoJson.Text(properties, "name");
      var country = GeoJson.Text(properties, "admin");
      if (name is null || country is null)
      {
        return;
      }

      var iso = GeoJson.Text(properties, "iso_a2");
      var countryCode = iso is { Length: 2 } && char.IsAsciiLetterUpper(iso[0]) ? iso : null;
      var subdivision = GeoJson.Text(properties, "iso_3166_2");
      var region = new AdminRegion(
              result.regions.Count,
              GeoJson.Text(properties, "adm1_code") ?? $"{country}:{name}",
              name,
              countryCode,
              country,
              GeoJson.Number(properties, "latitude") ?? double.NaN,
              GeoJson.Number(properties, "longitude") ?? double.NaN,
              countryCode is not null && subdivision is { Length: > 3 } && subdivision.StartsWith(countryCode + "-", StringComparison.Ordinal) ? subdivision : null);
      result.regions.Add(region);
      foreach (var polygon in GeoJson.Polygons(geometry))
      {
        result.AddPolygon(region.Index, polygon);
      }
    });

    return result;
  }

  private void AddPolygon(int region, List<double[]> rings)
  {
    var index = polygons.Add(rings);
    polygonRegion.Add(region);
    polygonRings.Add(rings);
    var (minLon, minLat, maxLon, maxLat) = polygons.Bounds(index);
    for (var y = (int)Math.Floor(minLat / GridDegrees); y <= (int)Math.Floor(maxLat / GridDegrees); y++)
    {
      for (var x = (int)Math.Floor(minLon / GridDegrees); x <= (int)Math.Floor(maxLon / GridDegrees); x++)
      {
        if (!grid.TryGetValue((y, x), out var list))
        {
          grid[(y, x)] = list = [];
        }

        list.Add(index);
      }
    }
  }

  /// <summary>The region whose outline contains the position, or null.</summary>
  public AdminRegion? At(double lat, double lon)
  {
    if (!grid.TryGetValue(((int)Math.Floor(lat / GridDegrees), (int)Math.Floor(lon / GridDegrees)), out var candidates))
    {
      return null;
    }

    foreach (var polygon in candidates)
    {
      if (polygons.Contains(polygon, lat, lon))
      {
        return regions[polygonRegion[polygon]];
      }
    }

    return null;
  }

  /// <summary>The region at the position, else the nearest one found on rings around it (about 25 km at most).</summary>
  public AdminRegion? Nearby(double lat, double lon)
  {
    if (At(lat, lon) is { } region)
    {
      return region;
    }

    foreach (var radius in (ReadOnlySpan<double>)[0.02, 0.05, 0.1, 0.2])
    {
      for (var k = 0; k < 16; k++)
      {
        var angle = k / 16.0 * 2 * Math.PI;
        var hit = At(lat + (radius * Math.Sin(angle)), lon + (radius * Math.Cos(angle) / Math.Cos(lat * Math.PI / 180)));
        if (hit is not null)
        {
          return hit;
        }
      }
    }

    return null;
  }
}

/// <summary>
/// One name per country, keyed by its ISO 3166-1 alpha-2 code: the long name of Natural Earth's
/// admin-0 countries (ISO_A2_EH, which also codes France, Norway and Kosovo), else the country name
/// the admin-1 regions give, with the country's label point.
/// </summary>
public sealed class CountryList
{
  private readonly Dictionary<string, (string Name, double Lat, double Lon)> countries = new(StringComparer.Ordinal);

  /// <summary>The admin-0 countries GeoJSON in <paramref name="root"/> (a *countries*.geojson).</summary>
  public static string? FindSource(string root) => Directory.Exists(root)
          ? Directory.EnumerateFiles(root, "*countries*.geojson").Order(StringComparer.Ordinal).FirstOrDefault()
          : null;

  public static CountryList Load(string? countriesPath, AdminRegions? regions)
  {
    var list = new CountryList();
    if (countriesPath is not null)
    {
      GeoJson.ForEachFeature(File.ReadAllBytes(countriesPath), feature =>
      {
        var properties = feature.GetProperty("properties");
        var code = new[] { GeoJson.Text(properties, "ISO_A2_EH"), GeoJson.Text(properties, "ISO_A2") }
                .FirstOrDefault(value => value is { Length: 2 } && char.IsAsciiLetterUpper(value[0]));
        var name = GeoJson.Text(properties, "NAME_LONG") ?? GeoJson.Text(properties, "NAME");
        if (code is not null && name is not null)
        {
          list.countries.TryAdd(code, (name, GeoJson.Number(properties, "LABEL_Y") ?? double.NaN, GeoJson.Number(properties, "LABEL_X") ?? double.NaN));
        }
      });
    }

    if (regions is not null)
    {
      foreach (var group in regions.Regions.Where(region => region.CountryCode is not null).GroupBy(region => region.CountryCode!))
      {
        // The region data may put overseas parts under the same code ("Netherlands" and
        // "Caribbean Netherlands"): the most common country name holds.
        var name = group.GroupBy(region => region.CountryName).MaxBy(names => names.Count())!.Key;
        var main = group.Where(region => region.CountryName == name).ToList();
        list.countries.TryAdd(group.Key, (name, main.Average(region => region.Lat), main.Average(region => region.Lon)));
      }
    }

    return list;
  }

  public string? Name(string? code) => code is not null && countries.TryGetValue(code, out var country) ? country.Name : null;

  public (double Lat, double Lon)? Point(string? code) =>
          code is not null && countries.TryGetValue(code, out var country) && double.IsFinite(country.Lat) && double.IsFinite(country.Lon)
                  ? (country.Lat, country.Lon)
                  : null;
}

/// <summary>Small readers for GeoJSON properties and geometries.</summary>
internal static class GeoJson
{
  /// <summary>
  /// Visits each feature of a FeatureCollection one at a time, so a large file never becomes one
  /// document in memory.
  /// </summary>
  public static void ForEachFeature(byte[] utf8, Action<JsonElement> visit)
  {
    var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
    if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
    {
      throw new JsonException("A GeoJSON file must hold an object.");
    }

    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
    {
      if (!reader.ValueTextEquals("features"u8))
      {
        reader.Read();
        reader.Skip();
        continue;
      }

      reader.Read();
      if (reader.TokenType != JsonTokenType.StartArray)
      {
        throw new JsonException("GeoJSON features must be an array.");
      }

      while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
      {
        using var feature = JsonDocument.ParseValue(ref reader);
        visit(feature.RootElement);
      }
    }
  }

  /// <summary>
  /// Visits each feature of a FeatureCollection read from a stream, one at a time: the stream is read in blocks,
  /// and only the feature being read is held in memory whole.
  /// </summary>
  public static void ForEachFeature(Stream stream, Action<JsonElement> visit)
  {
    var buffer = new byte[1 << 20];
    var length = 0;
    var final = false;
    var state = new JsonReaderState(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
    var phase = ReadPhase.Document;
    Fill(stream, ref buffer, ref length, ref final, 0);
    while (true)
    {
      var reader = new Utf8JsonReader(buffer.AsSpan(0, length), final, state);
      long restart;
      while (true)
      {
        var before = reader.CurrentState;
        var at = reader.BytesConsumed;
        var step = ReadUnit(ref reader, ref phase, buffer, visit);
        if (step == UnitResult.Finished)
        {
          return;
        }

        if (step == UnitResult.NeedsMore)
        {
          state = before;
          restart = at;
          break;
        }
      }

      if (final)
      {
        throw new JsonException("A GeoJSON file ends inside its features.");
      }

      Fill(stream, ref buffer, ref length, ref final, (int)restart);
    }
  }

  private enum ReadPhase
  {
    Document,
    Properties,
    Features,
  }

  private enum UnitResult
  {
    Read,
    NeedsMore,
    Finished,
  }

  /// <summary>Reads one whole unit: the document start, one property of the collection with its value, or one feature.</summary>
  private static UnitResult ReadUnit(ref Utf8JsonReader reader, ref ReadPhase phase, byte[] buffer, Action<JsonElement> visit)
  {
    if (!reader.Read())
    {
      return UnitResult.NeedsMore;
    }

    switch (phase)
    {
      case ReadPhase.Document:
        if (reader.TokenType != JsonTokenType.StartObject)
        {
          throw new JsonException("A GeoJSON file must hold an object.");
        }

        phase = ReadPhase.Properties;
        return UnitResult.Read;
      case ReadPhase.Properties:
        if (reader.TokenType == JsonTokenType.EndObject)
        {
          return UnitResult.Finished;
        }

        var features = reader.ValueTextEquals("features"u8);
        if (!reader.Read())
        {
          return UnitResult.NeedsMore;
        }

        if (features)
        {
          if (reader.TokenType != JsonTokenType.StartArray)
          {
            throw new JsonException("GeoJSON features must be an array.");
          }

          phase = ReadPhase.Features;
          return UnitResult.Read;
        }

        return reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip() ? UnitResult.NeedsMore : UnitResult.Read;
      default:
        if (reader.TokenType == JsonTokenType.EndArray)
        {
          phase = ReadPhase.Properties;
          return UnitResult.Read;
        }

        var start = (int)reader.TokenStartIndex;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
          return reader.TokenType == JsonTokenType.StartArray && !reader.TrySkip() ? UnitResult.NeedsMore : UnitResult.Read;
        }

        if (!reader.TrySkip())
        {
          return UnitResult.NeedsMore;
        }

        using (var feature = JsonDocument.Parse(buffer.AsMemory(start, (int)reader.BytesConsumed - start)))
        {
          visit(feature.RootElement);
        }

        return UnitResult.Read;
    }
  }

  /// <summary>Keeps the bytes from <paramref name="keep"/> on, at the start of the buffer (grown when full), and reads more after them.</summary>
  private static void Fill(Stream stream, ref byte[] buffer, ref int length, ref bool final, int keep)
  {
    Buffer.BlockCopy(buffer, keep, buffer, 0, length - keep);
    length -= keep;
    if (length == buffer.Length)
    {
      Array.Resize(ref buffer, buffer.Length * 2);
    }

    while (length < buffer.Length)
    {
      var read = stream.Read(buffer, length, buffer.Length - length);
      if (read == 0)
      {
        final = true;
        return;
      }

      length += read;
    }
  }

  public static string? Text(JsonElement properties, string name) =>
          properties.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
                  ? text
                  : null;

  public static double? Number(JsonElement properties, string name) =>
          properties.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

  /// <summary>The polygons of a Polygon or MultiPolygon geometry, each as rings of flat [lon, lat, lon, lat, …] arrays.</summary>
  public static IEnumerable<List<double[]>> Polygons(JsonElement geometry)
  {
    var type = Text(geometry, "type");
    if (!geometry.TryGetProperty("coordinates", out var coordinates))
    {
      yield break;
    }

    if (type == "Polygon")
    {
      yield return Rings(coordinates);
    }
    else if (type == "MultiPolygon")
    {
      foreach (var polygon in coordinates.EnumerateArray())
      {
        yield return Rings(polygon);
      }
    }
  }

  private static List<double[]> Rings(JsonElement polygon)
  {
    var rings = new List<double[]>();
    foreach (var ring in polygon.EnumerateArray())
    {
      var flat = new double[ring.GetArrayLength() * 2];
      var i = 0;
      foreach (var point in ring.EnumerateArray())
      {
        flat[i++] = point[0].GetDouble();
        flat[i++] = point[1].GetDouble();
      }

      rings.Add(flat);
    }

    return rings;
  }
}
