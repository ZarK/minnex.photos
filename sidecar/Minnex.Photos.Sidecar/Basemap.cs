using System.Buffers.Binary;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The outlines of land and lakes for the canvas map, from Natural Earth (public domain): land from
/// ne_*_land (.shp or .geojson), else the country outlines; lakes from ne_*_lakes. Coordinates are
/// rounded to 0.01°; each ring keeps its bounding box first and needs at least 4 points:
/// { land: [[minLon, minLat, maxLon, maxLat, lon, lat, …], …], lakes: […] }.
/// </summary>
public static class Basemap
{
  public const string SourceName = "Natural Earth (public domain)";

  /// <summary>The basemap document, or null when the geodata folder holds no land or country outlines.</summary>
  public static byte[]? Build(string root)
  {
    if (!Directory.Exists(root))
    {
      return null;
    }

    var landFile = Find(root, "land") ?? CountryList.FindSource(root);
    if (landFile is null)
    {
      return null;
    }

    var land = ReadRings(landFile);
    var lakes = Find(root, "lakes") is { } lakesFile ? ReadRings(lakesFile) : [];
    using var buffer = new MemoryStream();
    using (var json = new Utf8JsonWriter(buffer))
    {
      json.WriteStartObject();
      json.WriteString("source", SourceName);
      WriteRings(json, "land", land);
      WriteRings(json, "lakes", lakes);
      json.WriteEndObject();
    }

    return buffer.ToArray();
  }

  /// <summary>The rings of a polygon file, rounded to 0.01° without repeated points; rings under 4 points are dropped.</summary>
  public static List<double[]> ReadRings(string path)
  {
    var rings = new List<double[]>();
    IEnumerable<double[]> source = path.EndsWith(".shp", StringComparison.OrdinalIgnoreCase)
            ? ShapefileRings(File.ReadAllBytes(path))
            : GeoJsonRings(path);
    foreach (var raw in source)
    {
      var ring = new List<double>(raw.Length);
      double minX = 180, minY = 90, maxX = -180, maxY = -90;
      double? lastX = null, lastY = null;
      for (var i = 0; i + 1 < raw.Length; i += 2)
      {
        var x = Math.Floor((raw[i] * 100) + 0.5) / 100;
        var y = Math.Floor((raw[i + 1] * 100) + 0.5) / 100;
        if (x == lastX && y == lastY)
        {
          continue;
        }

        ring.Add(x);
        ring.Add(y);
        (lastX, lastY) = (x, y);
        minX = Math.Min(minX, x);
        maxX = Math.Max(maxX, x);
        minY = Math.Min(minY, y);
        maxY = Math.Max(maxY, y);
      }

      if (ring.Count >= 8)
      {
        rings.Add([minX, minY, maxX, maxY, .. ring]);
      }
    }

    return rings;
  }

  private static string? Find(string root, string kind) => Directory
          .EnumerateFiles(root, $"ne_*_{kind}.*")
          .Where(file => file.EndsWith(".shp", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase))
          .Order(StringComparer.Ordinal)
          .FirstOrDefault();

  private static IEnumerable<double[]> GeoJsonRings(string path)
  {
    var rings = new List<double[]>();
    GeoJson.ForEachFeature(File.ReadAllBytes(path), feature =>
    {
      if (feature.TryGetProperty("geometry", out var geometry) && geometry.ValueKind == JsonValueKind.Object)
      {
        foreach (var polygon in GeoJson.Polygons(geometry))
        {
          rings.AddRange(polygon);
        }
      }
    });

    return rings;
  }

  // The parts of the polygon records (types 5, 15, 25) of an ESRI shapefile, as [x, y, …] arrays.
  private static IEnumerable<double[]> ShapefileRings(byte[] shp)
  {
    var offset = 100;
    while (offset + 8 <= shp.Length)
    {
      var contentLength = BinaryPrimitives.ReadInt32BigEndian(shp.AsSpan(offset + 4)) * 2;
      var record = offset + 8;
      if (record + 4 > shp.Length)
      {
        yield break;
      }

      var type = BinaryPrimitives.ReadInt32LittleEndian(shp.AsSpan(record));
      if (type is 5 or 15 or 25)
      {
        var parts = BinaryPrimitives.ReadInt32LittleEndian(shp.AsSpan(record + 36));
        var points = BinaryPrimitives.ReadInt32LittleEndian(shp.AsSpan(record + 40));
        var partsAt = record + 44;
        var pointsAt = partsAt + (parts * 4);
        for (var p = 0; p < parts; p++)
        {
          var start = BinaryPrimitives.ReadInt32LittleEndian(shp.AsSpan(partsAt + (p * 4)));
          var end = p + 1 < parts ? BinaryPrimitives.ReadInt32LittleEndian(shp.AsSpan(partsAt + ((p + 1) * 4))) : points;
          var ring = new double[(end - start) * 2];
          for (var i = start; i < end; i++)
          {
            ring[(i - start) * 2] = BinaryPrimitives.ReadDoubleLittleEndian(shp.AsSpan(pointsAt + (i * 16)));
            ring[((i - start) * 2) + 1] = BinaryPrimitives.ReadDoubleLittleEndian(shp.AsSpan(pointsAt + (i * 16) + 8));
          }

          yield return ring;
        }
      }

      offset = record + contentLength;
    }
  }

  private static void WriteRings(Utf8JsonWriter json, string name, List<double[]> rings)
  {
    json.WriteStartArray(name);
    foreach (var ring in rings)
    {
      json.WriteStartArray();
      foreach (var value in ring)
      {
        json.WriteNumberValue(value);
      }

      json.WriteEndArray();
    }

    json.WriteEndArray();
  }
}
