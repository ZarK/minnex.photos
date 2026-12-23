using System.Buffers.Binary;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>One point of a workout route: seconds count from the workout's start; a missing value is null.</summary>
public readonly record struct RoutePoint(
    double Latitude,
    double Longitude,
    int Seconds,
    int? Elevation,
    int? HeartRate,
    int? MetresAlong);

/// <summary>Where a route was at a time: the position, the height, how far along, and whether the time lies inside the recording.</summary>
public readonly record struct RoutePosition(GeoPoint Position, int? Elevation, double KmAlong, bool Inside);

/// <summary>
/// A workout route, in either tier: the full tier holds every recorded point with a position and places photos;
/// the simplified tier draws maps and charts. Points are in time order.
/// </summary>
public sealed class WorkoutRoute
{
  /// <summary>Photos up to a minute outside the recording still take their route position.</summary>
  public const int GraceSeconds = 60;

  private readonly RoutePoint[] points;
  private readonly double[] along;

  public WorkoutRoute(IReadOnlyList<RoutePoint> points)
  {
    ArgumentNullException.ThrowIfNull(points);
    this.points = [.. points];
    along = new double[this.points.Length];
    for (var index = 1; index < this.points.Length; index++)
    {
      // Older routes lack metres along; their distance is summed point to point.
      along[index] = this.points[index].MetresAlong
          ?? along[index - 1] + GeoMath.Metres(this.points[index - 1].Latitude, this.points[index - 1].Longitude, this.points[index].Latitude, this.points[index].Longitude);
    }

    if (this.points.Length > 0 && this.points[0].MetresAlong is { } first)
    {
      along[0] = first;
    }
  }

  public IReadOnlyList<RoutePoint> Points => points;

  /// <summary>A workout has a route when it has at least two route points.</summary>
  public bool HasRoute => points.Length >= 2;

  public int Count => points.Length;

  /// <summary>
  /// The route at <paramref name="seconds"/> from the workout's start: the first point at or after the time by
  /// binary search, interpolated linearly from the point before it (a step shorter than 1 s counts as 1 s).
  /// Before the first point the result is the first point, after the last point the last point.
  /// </summary>
  public RoutePosition At(double seconds)
  {
    if (points.Length == 0)
    {
      throw new InvalidOperationException("A route without points has no position.");
    }

    var low = 0;
    var high = points.Length - 1;
    while (low < high)
    {
      var middle = (low + high) >> 1;
      if (points[middle].Seconds < seconds)
      {
        low = middle + 1;
      }
      else
      {
        high = middle;
      }
    }

    var b = points[low];
    var previous = Math.Max(0, low - 1);
    var a = points[previous];
    var fraction = previous == low ? 0 : Math.Clamp((seconds - a.Seconds) / Math.Max(1, b.Seconds - a.Seconds), 0, 1);
    var position = new GeoPoint(
        a.Latitude + ((b.Latitude - a.Latitude) * fraction),
        a.Longitude + ((b.Longitude - a.Longitude) * fraction));
    int? elevation = a.Elevation is { } elevationA && b.Elevation is { } elevationB
        ? (int)GeoMath.RoundHalfUp(elevationA + ((elevationB - elevationA) * fraction))
        : null;
    var kmAlong = (along[previous] + ((along[low] - along[previous]) * fraction)) / 1000;
    var inside = seconds >= points[0].Seconds - GraceSeconds && seconds <= points[^1].Seconds + GraceSeconds;
    return new RoutePosition(position, elevation, kmAlong, inside);
  }
}

/// <summary>
/// The route BLOB layout: a format byte, the point count, then per point latitude and longitude in
/// 1e-7 degrees (int32), seconds from the start (int32), elevation in whole metres (int32, int.MinValue for
/// none), heart rate in bpm (byte, 0 for none) and metres along (int32, int.MinValue for none), little-endian.
/// </summary>
public static class WorkoutRouteBlob
{
  public const byte FormatVersion = 1;
  private const int HeaderBytes = 5;
  private const int PointBytes = 21;
  private const double CoordinateScale = 1e7;

  public static byte[] Encode(IReadOnlyList<RoutePoint> points)
  {
    ArgumentNullException.ThrowIfNull(points);
    if (points is StoredRoute stored)
    {
      return stored.Bytes;
    }

    var bytes = new byte[HeaderBytes + (points.Count * PointBytes)];
    bytes[0] = FormatVersion;
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), points.Count);
    var offset = HeaderBytes;
    foreach (var point in points)
    {
      var span = bytes.AsSpan(offset, PointBytes);
      BinaryPrimitives.WriteInt32LittleEndian(span, checked((int)Math.Round(point.Latitude * CoordinateScale)));
      BinaryPrimitives.WriteInt32LittleEndian(span[4..], checked((int)Math.Round(point.Longitude * CoordinateScale)));
      BinaryPrimitives.WriteInt32LittleEndian(span[8..], point.Seconds);
      BinaryPrimitives.WriteInt32LittleEndian(span[12..], point.Elevation ?? int.MinValue);
      span[16] = point.HeartRate is { } beats ? (byte)Math.Clamp(beats, 1, 255) : (byte)0;
      BinaryPrimitives.WriteInt32LittleEndian(span[17..], point.MetresAlong ?? int.MinValue);
      offset += PointBytes;
    }

    return bytes;
  }

  /// <summary>
  /// A stored route that decodes its points on first use: its number of points comes from the header, so a route
  /// that is only counted, or stored again as it is, is never decoded.
  /// </summary>
  public static IReadOnlyList<RoutePoint> Stored(byte[] bytes)
  {
    ArgumentNullException.ThrowIfNull(bytes);
    if (bytes.Length < HeaderBytes || bytes[0] != FormatVersion)
    {
      throw new FormatException("The route BLOB has an unknown format.");
    }

    var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1));
    if (count < 0 || bytes.Length != HeaderBytes + ((long)count * PointBytes))
    {
      throw new FormatException("The route BLOB length does not match its point count.");
    }

    return new StoredRoute(bytes, count);
  }

  public static IReadOnlyList<RoutePoint> Decode(ReadOnlySpan<byte> bytes)
  {
    if (bytes.Length < HeaderBytes || bytes[0] != FormatVersion)
    {
      throw new FormatException("The route BLOB has an unknown format.");
    }

    var count = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
    if (count < 0 || bytes.Length != HeaderBytes + ((long)count * PointBytes))
    {
      throw new FormatException("The route BLOB length does not match its point count.");
    }

    var points = new RoutePoint[count];
    for (var index = 0; index < count; index++)
    {
      var span = bytes.Slice(HeaderBytes + (index * PointBytes), PointBytes);
      var elevation = BinaryPrimitives.ReadInt32LittleEndian(span[12..]);
      var along = BinaryPrimitives.ReadInt32LittleEndian(span[17..]);
      points[index] = new RoutePoint(
          BinaryPrimitives.ReadInt32LittleEndian(span) / CoordinateScale,
          BinaryPrimitives.ReadInt32LittleEndian(span[4..]) / CoordinateScale,
          BinaryPrimitives.ReadInt32LittleEndian(span[8..]),
          elevation == int.MinValue ? null : elevation,
          span[16] == 0 ? null : span[16],
          along == int.MinValue ? null : along);
    }

    return points;
  }
}

/// <summary>A route BLOB as a list of points, decoded on first use (<see cref="WorkoutRouteBlob.Stored"/>).</summary>
internal sealed class StoredRoute(byte[] bytes, int count) : IReadOnlyList<RoutePoint>
{
  private IReadOnlyList<RoutePoint>? points;

  public byte[] Bytes => bytes;

  public int Count => count;

  public RoutePoint this[int index] => Points[index];

  private IReadOnlyList<RoutePoint> Points => points ??= WorkoutRouteBlob.Decode(bytes);

  public IEnumerator<RoutePoint> GetEnumerator() => Points.GetEnumerator();

  System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
