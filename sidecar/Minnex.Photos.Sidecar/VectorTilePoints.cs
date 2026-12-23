using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>One point feature of a vector tile layer, with its position in degrees.</summary>
public sealed record VectorTilePoint(
        string Layer,
        ulong? Id,
        IReadOnlyDictionary<string, object?> Properties,
        double Lat,
        double Lon)
{
  public string? Text(string key) => Properties.TryGetValue(key, out var value) ? value as string : null;
}

/// <summary>
/// Reads the point features of chosen layers from a Mapbox Vector Tile (protocol buffers, version 2):
/// the named labels the offline maps carry for places, points of interest and islands. Lines and
/// polygons are skipped. A multi-point feature gives its first point.
/// </summary>
public static class VectorTilePoints
{
  private const int GeometryPoint = 1;
  private const int CommandMoveTo = 1;

  /// <param name="keys">The properties to read; null reads every property. Values of other properties are never decoded.</param>
  public static List<VectorTilePoint> Read(ReadOnlySpan<byte> tile, int z, int x, int y, IReadOnlySet<string> layers, IReadOnlySet<string>? keys = null)
  {
    var points = new List<VectorTilePoint>();
    var position = 0;
    while (position < tile.Length)
    {
      var (field, wire) = Tag(tile, ref position);
      if (field == 3 && wire == 2)
      {
        ReadLayer(Bytes(tile, ref position), z, x, y, layers, keys, points);
      }
      else
      {
        Skip(tile, ref position, wire);
      }
    }

    return points;
  }

  private static void ReadLayer(ReadOnlySpan<byte> layer, int z, int x, int y, IReadOnlySet<string> layers, IReadOnlySet<string>? wanted, List<VectorTilePoint> points)
  {
    // The name comes first in every encoder in use, but the format does not require it: collect
    // the features' ranges and decode them once the whole layer has been read.
    string? name = null;
    var extent = 4096u;
    var keys = new List<string?>();
    var values = new List<(int Start, int Length)>();
    var features = new List<(int Start, int Length)>();
    var position = 0;
    while (position < layer.Length)
    {
      var (field, wire) = Tag(layer, ref position);
      switch (field)
      {
        case 1 when wire == 2:
          name = Encoding.UTF8.GetString(Bytes(layer, ref position));
          if (!layers.Contains(name))
          {
            return;
          }

          break;
        case 2 when wire == 2:
          {
            var length = (int)PmTilesArchive.ReadVarint(layer, ref position);
            features.Add((position, length));
            position += length;
            break;
          }

        case 3 when wire == 2:
          {
            var key = Encoding.UTF8.GetString(Bytes(layer, ref position));
            keys.Add(wanted is null || wanted.Contains(key) ? key : null);
            break;
          }

        case 4 when wire == 2:
          {
            var length = (int)PmTilesArchive.ReadVarint(layer, ref position);
            values.Add((position, length));
            position += length;
            break;
          }

        case 5 when wire == 0:
          extent = (uint)PmTilesArchive.ReadVarint(layer, ref position);
          break;
        default:
          Skip(layer, ref position, wire);
          break;
      }
    }

    if (name is null || features.Count == 0)
    {
      return;
    }

    var worldSize = (double)(1L << z);
    var decoded = new object?[values.Count];
    var isDecoded = new bool[values.Count];
    foreach (var (start, length) in features)
    {
      var feature = layer.Slice(start, length);
      ulong? id = null;
      var type = 0;
      ReadOnlySpan<byte> tags = default;
      ReadOnlySpan<byte> geometry = default;
      var p = 0;
      while (p < feature.Length)
      {
        var (field, wire) = Tag(feature, ref p);
        switch (field)
        {
          case 1 when wire == 0:
            id = PmTilesArchive.ReadVarint(feature, ref p);
            break;
          case 2 when wire == 2:
            tags = Bytes(feature, ref p);
            break;
          case 3 when wire == 0:
            type = (int)PmTilesArchive.ReadVarint(feature, ref p);
            break;
          case 4 when wire == 2:
            geometry = Bytes(feature, ref p);
            break;
          default:
            Skip(feature, ref p, wire);
            break;
        }
      }

      if (type != GeometryPoint || geometry.IsEmpty)
      {
        continue;
      }

      var g = 0;
      var command = PmTilesArchive.ReadVarint(geometry, ref g);
      if ((command & 7) != CommandMoveTo || command >> 3 == 0 || g >= geometry.Length)
      {
        continue;
      }

      var px = ZigZag(PmTilesArchive.ReadVarint(geometry, ref g)) / (double)extent;
      var py = ZigZag(PmTilesArchive.ReadVarint(geometry, ref g)) / (double)extent;
      var lon = ((x + px) / worldSize * 360) - 180;
      var lat = Math.Atan(Math.Sinh(Math.PI * (1 - (2 * (y + py) / worldSize)))) * 180 / Math.PI;

      var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
      var t = 0;
      while (t < tags.Length)
      {
        var key = (int)PmTilesArchive.ReadVarint(tags, ref t);
        if (t >= tags.Length)
        {
          break;
        }

        var value = (int)PmTilesArchive.ReadVarint(tags, ref t);
        if (key < keys.Count && keys[key] is { } propertyName && value < values.Count)
        {
          if (!isDecoded[value])
          {
            decoded[value] = ReadValue(layer.Slice(values[value].Start, values[value].Length));
            isDecoded[value] = true;
          }

          properties[propertyName] = decoded[value];
        }
      }

      points.Add(new VectorTilePoint(name, id, properties, lat, lon));
    }
  }

  private const int GeometryPolygon = 3;
  private const int CommandLineTo = 2;
  private const int CommandClosePath = 7;

  /// <summary>
  /// The kinds of the areas of one layer (the <c>kind</c> of its polygons) that hold a position, such as the
  /// "aerodrome" of the land use layer at an airport. A polygon's rings are tested together, so a hole leaves out
  /// what it holds.
  /// </summary>
  public static HashSet<string> AreaKindsAt(ReadOnlySpan<byte> tile, int z, int x, int y, string layerName, double lat, double lon)
  {
    var kinds = new HashSet<string>(StringComparer.Ordinal);
    var position = 0;
    while (position < tile.Length)
    {
      var (field, wire) = Tag(tile, ref position);
      if (field == 3 && wire == 2)
      {
        AreaKinds(Bytes(tile, ref position), z, x, y, layerName, lat, lon, kinds);
      }
      else
      {
        Skip(tile, ref position, wire);
      }
    }

    return kinds;
  }

  private static void AreaKinds(ReadOnlySpan<byte> layer, int z, int x, int y, string layerName, double lat, double lon, HashSet<string> kinds)
  {
    string? name = null;
    var extent = 4096u;
    var keys = new List<string>();
    var values = new List<(int Start, int Length)>();
    var features = new List<(int Start, int Length)>();
    var position = 0;
    while (position < layer.Length)
    {
      var (field, wire) = Tag(layer, ref position);
      switch (field)
      {
        case 1 when wire == 2:
          name = Encoding.UTF8.GetString(Bytes(layer, ref position));
          if (name != layerName)
          {
            return;
          }

          break;
        case 2 when wire == 2:
          {
            var length = (int)PmTilesArchive.ReadVarint(layer, ref position);
            features.Add((position, length));
            position += length;
            break;
          }

        case 3 when wire == 2:
          keys.Add(Encoding.UTF8.GetString(Bytes(layer, ref position)));
          break;
        case 4 when wire == 2:
          {
            var length = (int)PmTilesArchive.ReadVarint(layer, ref position);
            values.Add((position, length));
            position += length;
            break;
          }

        case 5 when wire == 0:
          extent = (uint)PmTilesArchive.ReadVarint(layer, ref position);
          break;
        default:
          Skip(layer, ref position, wire);
          break;
      }
    }

    if (name != layerName)
    {
      return;
    }

    // The position in the tile's own coordinates.
    var worldSize = (double)(1L << z);
    var latRad = lat * Math.PI / 180;
    var qx = (((lon + 180) / 360 * worldSize) - x) * extent;
    var qy = (((1 - (Math.Log(Math.Tan(latRad) + (1 / Math.Cos(latRad))) / Math.PI)) / 2 * worldSize) - y) * extent;
    var kindKey = keys.IndexOf("kind");
    foreach (var (start, length) in features)
    {
      var feature = layer.Slice(start, length);
      var type = 0;
      ReadOnlySpan<byte> tags = default;
      ReadOnlySpan<byte> geometry = default;
      var p = 0;
      while (p < feature.Length)
      {
        var (field, wire) = Tag(feature, ref p);
        switch (field)
        {
          case 2 when wire == 2:
            tags = Bytes(feature, ref p);
            break;
          case 3 when wire == 0:
            type = (int)PmTilesArchive.ReadVarint(feature, ref p);
            break;
          case 4 when wire == 2:
            geometry = Bytes(feature, ref p);
            break;
          default:
            Skip(feature, ref p, wire);
            break;
        }
      }

      if (type != GeometryPolygon || geometry.IsEmpty || kindKey < 0)
      {
        continue;
      }

      string? kind = null;
      var t = 0;
      while (t < tags.Length)
      {
        var key = (int)PmTilesArchive.ReadVarint(tags, ref t);
        if (t >= tags.Length)
        {
          break;
        }

        var value = (int)PmTilesArchive.ReadVarint(tags, ref t);
        if (key == kindKey && value < values.Count)
        {
          kind = ReadValue(layer.Slice(values[value].Start, values[value].Length)) as string;
        }
      }

      if (kind is null || kinds.Contains(kind) || !Holds(geometry, qx, qy))
      {
        continue;
      }

      kinds.Add(kind);
    }
  }

  /// <summary>Whether a polygon's rings hold a point (even-odd over every ring, so holes count).</summary>
  private static bool Holds(ReadOnlySpan<byte> geometry, double qx, double qy)
  {
    var inside = false;
    long cx = 0;
    long cy = 0;
    long ringStartX = 0;
    long ringStartY = 0;
    long lastX = 0;
    long lastY = 0;
    var g = 0;
    while (g < geometry.Length)
    {
      var command = PmTilesArchive.ReadVarint(geometry, ref g);
      var id = (int)(command & 7);
      var count = (int)(command >> 3);
      if (id == CommandClosePath)
      {
        inside ^= Crosses(lastX, lastY, ringStartX, ringStartY, qx, qy);
        lastX = ringStartX;
        lastY = ringStartY;
        continue;
      }

      for (var i = 0; i < count && g < geometry.Length; i++)
      {
        cx += ZigZag(PmTilesArchive.ReadVarint(geometry, ref g));
        cy += ZigZag(PmTilesArchive.ReadVarint(geometry, ref g));
        if (id == CommandMoveTo)
        {
          ringStartX = cx;
          ringStartY = cy;
        }
        else if (id == CommandLineTo)
        {
          inside ^= Crosses(lastX, lastY, cx, cy, qx, qy);
        }

        lastX = cx;
        lastY = cy;
      }
    }

    return inside;
  }

  /// <summary>Whether the edge from (ax, ay) to (bx, by) crosses the ray from the point to the right.</summary>
  private static bool Crosses(long ax, long ay, long bx, long by, double qx, double qy) =>
      (ay > qy) != (by > qy) && qx < ax + ((double)(bx - ax) * (qy - ay) / (by - ay));

  private static object? ReadValue(ReadOnlySpan<byte> value)
  {
    object? result = null;
    var position = 0;
    while (position < value.Length)
    {
      var (field, wire) = Tag(value, ref position);
      switch (field)
      {
        case 1 when wire == 2:
          result = Encoding.UTF8.GetString(Bytes(value, ref position));
          break;
        case 2 when wire == 5:
          result = (double)BitConverter.ToSingle(value.Slice(position, 4));
          position += 4;
          break;
        case 3 when wire == 1:
          result = BitConverter.ToDouble(value.Slice(position, 8));
          position += 8;
          break;
        case 4 or 5 when wire == 0:
          result = (long)PmTilesArchive.ReadVarint(value, ref position);
          break;
        case 6 when wire == 0:
          result = ZigZag(PmTilesArchive.ReadVarint(value, ref position));
          break;
        case 7 when wire == 0:
          result = PmTilesArchive.ReadVarint(value, ref position) != 0;
          break;
        default:
          Skip(value, ref position, wire);
          break;
      }
    }

    return result;
  }

  private static long ZigZag(ulong n) => (long)(n >> 1) ^ -(long)(n & 1);

  private static (int Field, int Wire) Tag(ReadOnlySpan<byte> data, ref int position)
  {
    var tag = PmTilesArchive.ReadVarint(data, ref position);
    return ((int)(tag >> 3), (int)(tag & 7));
  }

  private static ReadOnlySpan<byte> Bytes(ReadOnlySpan<byte> data, scoped ref int position)
  {
    var length = (int)PmTilesArchive.ReadVarint(data, ref position);
    var slice = data.Slice(position, length);
    position += length;
    return slice;
  }

  private static void Skip(ReadOnlySpan<byte> data, ref int position, int wire)
  {
    switch (wire)
    {
      case 0:
        PmTilesArchive.ReadVarint(data, ref position);
        break;
      case 1:
        position += 8;
        break;
      case 2:
        position += (int)PmTilesArchive.ReadVarint(data, ref position);
        break;
      case 5:
        position += 4;
        break;
      default:
        throw new InvalidDataException($"Unsupported protocol buffer wire type {wire}.");
    }
  }
}
