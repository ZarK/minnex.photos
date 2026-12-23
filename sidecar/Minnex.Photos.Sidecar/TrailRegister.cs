using System.Globalization;
using System.Text.Json;
using System.Xml;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Norway's marked hiking, ski, cycling and other routes (Kartverket, Tur- og friluftsruter, EPSG:4258
/// GML) for detailed maps. Each route keeps its kind, up to three names, whether it is marked, its
/// grade, its extent and its line, without the points closer than 6 m to the point kept before them.
/// Routes sit on a grid of 0.1° cells in every cell their extent touches.
/// </summary>
public sealed class TrailRegister
{
  public const string SourceName = "Kartverket, Turrutebasen (CC BY 4.0)";

  /// <summary>Views larger than this (square degrees) get no routes.</summary>
  public const double MaxViewSquareDegrees = 6;

  /// <summary>At most this many routes are returned for one view.</summary>
  public const int MaxRoutes = 8_000;

  private const string IndexKind = "trails";
  private const int IndexVersion = 1;
  private const double ThinMetres = 6;
  private const double CellsPerDegree = 10;
  private const double PointSpacingDegrees = 0.00006;
  private const long CellOffset = 2_000;
  private const long CellStride = 10_000;

  private static readonly Dictionary<string, string> Kinds = new(StringComparer.Ordinal)
  {
    ["Fotrute"] = "foot",
    ["Skiløype"] = "ski",
    ["Sykkelrute"] = "bike",
    ["AnnenRute"] = "other",
  };

  private readonly byte[] kind;
  private readonly string[] kinds;
  private readonly string[] names;
  private readonly bool[] marked;
  private readonly string[] grades;
  private readonly int[] offset;
  private readonly int[] count;
  private readonly float[] bounds;
  private readonly float[] lonLat;
  private readonly long[] cellKeys;
  private readonly int[] cellStart;
  private readonly int[] cellMembers;

  private TrailRegister(
          byte[] kind, string[] kinds, string[] names, bool[] marked, string[] grades, int[] offset, int[] count,
          float[] bounds, float[] lonLat, long[] cellKeys, int[] cellStart, int[] cellMembers)
  {
    this.kind = kind;
    this.kinds = kinds;
    this.names = names;
    this.marked = marked;
    this.grades = grades;
    this.offset = offset;
    this.count = count;
    this.bounds = bounds;
    this.lonLat = lonLat;
    this.cellKeys = cellKeys;
    this.cellStart = cellStart;
    this.cellMembers = cellMembers;
  }

  public int RouteCount => kind.Length;
  public int PointCount => lonLat.Length / 2;

  public static string? FindSource(string trailsDirectory) => PlaceNameRegister.FindGml(trailsDirectory);

  public static TrailRegister Load(string source, string indexPath)
  {
    var signature = GeodataIndexFile.SourceSignature([source]);
    using (var reader = GeodataIndexFile.OpenReader(indexPath, IndexKind, IndexVersion, signature))
    {
      if (reader is not null)
      {
        return new TrailRegister(
                reader.ReadArray<byte>(), reader.ReadStrings(), reader.ReadStrings(), reader.ReadArray<bool>(), reader.ReadStrings(),
                reader.ReadArray<int>(), reader.ReadArray<int>(), reader.ReadArray<float>(), reader.ReadArray<float>(),
                reader.ReadArray<long>(), reader.ReadArray<int>(), reader.ReadArray<int>());
      }
    }

    var register = Build(source);
    GeodataIndexFile.Write(indexPath, IndexKind, IndexVersion, signature, writer =>
    {
      writer.WriteArray(register.kind);
      writer.WriteStrings(register.kinds);
      writer.WriteStrings(register.names);
      writer.WriteArray(register.marked);
      writer.WriteStrings(register.grades);
      writer.WriteArray(register.offset);
      writer.WriteArray(register.count);
      writer.WriteArray(register.bounds);
      writer.WriteArray(register.lonLat);
      writer.WriteArray(register.cellKeys);
      writer.WriteArray(register.cellStart);
      writer.WriteArray(register.cellMembers);
    });
    return register;
  }

  public static TrailRegister Build(string source)
  {
    using var stream = PlaceNameRegister.OpenGml(source, out var owner);
    using (owner)
    {
      return Build(stream);
    }
  }

  public static TrailRegister Build(Stream gml)
  {
    var kindIndex = new List<string>();
    var kinds = new List<byte>();
    var names = new List<string>();
    var marked = new List<bool>();
    var grades = new List<string>();
    var offsets = new List<int>();
    var counts = new List<int>();
    var bounds = new List<float>();
    var points = new List<float>();
    var cells = new List<(long Key, int Route)>();

    using var reader = XmlReader.Create(gml, new XmlReaderSettings { IgnoreComments = true, IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Ignore });
    string? routeKind = null;
    var routeDepth = -1;
    List<(double Lat, double Lon)>? line = null;
    var routeNames = new List<string>();
    string? grade = null;
    string? marking = null;
    while (!reader.EOF)
    {
      if (reader.NodeType == XmlNodeType.Element)
      {
        if (routeKind is null && Kinds.TryGetValue(reader.LocalName, out var kindName))
        {
          routeKind = kindName;
          routeDepth = reader.Depth;
          line = null;
          routeNames.Clear();
          grade = null;
          marking = null;
          reader.Read();
          continue;
        }

        if (routeKind is not null)
        {
          switch (reader.LocalName)
          {
            case "posList" when line is null:
              line = ParseLine(reader.ReadElementContentAsString());
              continue;
            case "rutenavn":
              {
                // "Ukjent" (unknown) is what the register says when a route has no name.
                var value = reader.ReadElementContentAsString().Trim();
                if (value.Length > 0 && !value.Equals("ukjent", StringComparison.OrdinalIgnoreCase) && !routeNames.Contains(value))
                {
                  routeNames.Add(value);
                }

                continue;
              }

            case "gradering":
              {
                var value = reader.ReadElementContentAsString().Trim();
                grade ??= value.Length > 0 ? value : null;
                continue;
              }

            case "merking":
              {
                var value = reader.ReadElementContentAsString().Trim();
                marking ??= value;
                continue;
              }

          }
        }
      }
      else if (reader.NodeType == XmlNodeType.EndElement && routeKind is not null && reader.Depth == routeDepth)
      {
        if (line is { Count: > 0 })
        {
          var kept = Thin(line);
          var route = kinds.Count;
          var k = kindIndex.IndexOf(routeKind);
          if (k < 0)
          {
            k = kindIndex.Count;
            kindIndex.Add(routeKind);
          }

          kinds.Add((byte)k);
          names.Add(string.Join(" · ", routeNames.Take(3)));
          marked.Add(marking == "JA");
          grades.Add(grade ?? string.Empty);
          offsets.Add(points.Count / 2);
          counts.Add(kept.Count);
          double west = 180, south = 90, east = -180, north = -90;
          foreach (var (lat, lon) in kept)
          {
            points.Add((float)lon);
            points.Add((float)lat);
            west = Math.Min(west, lon);
            east = Math.Max(east, lon);
            south = Math.Min(south, lat);
            north = Math.Max(north, lat);
          }

          bounds.AddRange([(float)west, (float)south, (float)east, (float)north]);
          for (var x = (long)Math.Floor(west * CellsPerDegree); x <= (long)Math.Floor(east * CellsPerDegree); x++)
          {
            for (var y = (long)Math.Floor(south * CellsPerDegree); y <= (long)Math.Floor(north * CellsPerDegree); y++)
            {
              cells.Add((Key(x, y), route));
            }
          }
        }

        routeKind = null;
        routeDepth = -1;
      }

      reader.Read();
    }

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

      members[c] = cells[c].Route;
    }

    cellStart.Add(cells.Count);
    return new TrailRegister(
            [.. kinds], [.. kindIndex], [.. names], [.. marked], [.. grades], [.. offsets], [.. counts],
            [.. bounds], [.. points], [.. cellKeys], [.. cellStart], members);
  }

  /// <summary>
  /// The routes crossing the view as a GeoJSON FeatureCollection of LineStrings with kind, name,
  /// marked and grade. Views over <see cref="MaxViewSquareDegrees"/> get none. Wider views keep
  /// fewer points of each line: about one per 1/400 of the view's width. At most <see cref="MaxRoutes"/> routes.
  /// </summary>
  public byte[] InViewGeoJson(double south, double west, double north, double east)
  {
    using var buffer = new MemoryStream();
    using (var json = new Utf8JsonWriter(buffer))
    {
      json.WriteStartObject();
      json.WriteString("type", "FeatureCollection");
      json.WriteString("source", SourceName);
      json.WriteStartArray("features");
      foreach (var route in RoutesInView(south, west, north, east))
      {
        var step = Math.Max(1, (int)Math.Round((east - west) / 400 / PointSpacingDegrees, MidpointRounding.AwayFromZero));
        json.WriteStartObject();
        json.WriteString("type", "Feature");
        json.WriteStartObject("geometry");
        json.WriteString("type", "LineString");
        json.WriteStartArray("coordinates");
        var first = offset[route];
        var n = count[route];
        for (var i = 0; i < n - 1; i += step)
        {
          WritePoint(json, first + i);
        }

        WritePoint(json, first + n - 1);
        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteStartObject("properties");
        json.WriteString("kind", kinds[kind[route]]);
        json.WriteString("name", names[route]);
        json.WriteBoolean("marked", marked[route]);
        json.WriteString("grade", grades[route]);
        json.WriteEndObject();
        json.WriteEndObject();
      }

      json.WriteEndArray();
      json.WriteEndObject();
    }

    return buffer.ToArray();
  }

  /// <summary>The routes whose extent meets the view, each once, at most <see cref="MaxRoutes"/>; none for a view that is too large or not finite.</summary>
  public IReadOnlyList<int> RoutesInView(double south, double west, double north, double east)
  {
    var routes = new List<int>();
    if (!(double.IsFinite(south) && double.IsFinite(west) && double.IsFinite(north) && double.IsFinite(east))
            || north < south || east < west || (north - south) * (east - west) > MaxViewSquareDegrees)
    {
      return routes;
    }

    var seen = new HashSet<int>();
    for (var x = (long)Math.Floor(west * CellsPerDegree); x <= (long)Math.Floor(east * CellsPerDegree); x++)
    {
      var first = LowerBound(Key(x, (long)Math.Floor(south * CellsPerDegree)));
      var last = LowerBound(Key(x, (long)Math.Floor(north * CellsPerDegree)) + 1);
      for (var c = first; c < last; c++)
      {
        for (var m = cellStart[c]; m < cellStart[c + 1]; m++)
        {
          var route = cellMembers[m];
          if (!seen.Add(route))
          {
            continue;
          }

          var b = route * 4;
          if (bounds[b + 2] < west || bounds[b] > east || bounds[b + 3] < south || bounds[b + 1] > north)
          {
            continue;
          }

          routes.Add(route);
          if (routes.Count >= MaxRoutes)
          {
            return routes;
          }
        }
      }
    }

    return routes;
  }

  public string RouteName(int route) => names[route];
  public string RouteKind(int route) => kinds[kind[route]];

  private void WritePoint(Utf8JsonWriter json, int point)
  {
    json.WriteStartArray();
    json.WriteRawValue(Math.Round(lonLat[2 * point], 5).ToString("0.#####", CultureInfo.InvariantCulture), skipInputValidation: true);
    json.WriteRawValue(Math.Round(lonLat[(2 * point) + 1], 5).ToString("0.#####", CultureInfo.InvariantCulture), skipInputValidation: true);
    json.WriteEndArray();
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

  private static long Key(long x, long y) => ((x + CellOffset) * CellStride) + y + CellOffset;

  // Keeps the first and last point, and each point at least 6 m from the last kept one.
  private static List<(double Lat, double Lon)> Thin(List<(double Lat, double Lon)> line)
  {
    var kept = new List<(double Lat, double Lon)>(line.Count) { line[0] };
    for (var i = 1; i < line.Count - 1; i++)
    {
      var (lat, lon) = line[i];
      var (keptLat, keptLon) = kept[^1];
      var dy = (lat - keptLat) * 110_540;
      var dx = (lon - keptLon) * 111_320 * Math.Cos(lat * Math.PI / 180);
      if ((dx * dx) + (dy * dy) >= ThinMetres * ThinMetres)
      {
        kept.Add(line[i]);
      }
    }

    if (line.Count > 1)
    {
      kept.Add(line[^1]);
    }

    return kept;
  }

  // A posList in EPSG:4258 lists latitude first.
  private static List<(double Lat, double Lon)> ParseLine(string text)
  {
    var line = new List<(double Lat, double Lon)>();
    var span = text.AsSpan();
    double? pending = null;
    foreach (var range in span.SplitAny(" \t\r\n"))
    {
      if (span[range] is { IsEmpty: false } token && double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
      {
        if (pending is { } lat)
        {
          line.Add((lat, value));
          pending = null;
        }
        else
        {
          pending = value;
        }
      }
    }

    return line;
  }
}
