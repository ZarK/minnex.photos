using System.IO.Compression;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>How a position of a location history was found, as far as its source says.</summary>
public enum LocationPointKind : byte
{
  /// <summary>The source does not say.</summary>
  Unknown = 0,
  Gps = 1,
  Wifi = 2,
  Cell = 3,

  /// <summary>A platform's combined fix (Core Location, Android's fused location, a logger's best fix).</summary>
  Fused = 4,

  /// <summary>A point of an app's path between places, with a time of its own (Google's simplified raw path, timeline path).</summary>
  Path = 5,

  /// <summary>A point of a workout route.</summary>
  Route = 6,

  /// <summary>A position the user set in the app (a Google timeline edit).</summary>
  Edit = 7,
}

/// <summary>
/// One position of a location history: the UTC time in whole seconds since 1970, latitude and longitude in
/// 1e-7 degrees, the accuracy in whole metres (0 when the source gives none), the height above the ellipsoid in
/// decimetres when known, and how the position was found.
/// </summary>
public readonly record struct LocationPoint(long Utc, int LatitudeE7, int LongitudeE7, int AccuracyMetres, int? AltitudeDecimetres, LocationPointKind Kind)
{
  public double Latitude => LatitudeE7 / 1e7;

  public double Longitude => LongitudeE7 / 1e7;

  public GeoPoint Position => new(Latitude, Longitude);

  /// <summary>A position from values in degrees and metres; null for a value outside the earth or a time before 1900 or after 2200.</summary>
  public static LocationPoint? From(long utc, double latitude, double longitude, double? accuracyMetres, double? altitudeMetres, LocationPointKind kind)
  {
    if (!double.IsFinite(latitude) || !double.IsFinite(longitude) || Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180
        || utc < MinimumUtc || utc > MaximumUtc)
    {
      return null;
    }

    var accuracy = accuracyMetres is { } metres && double.IsFinite(metres) && metres > 0 ? (int)Math.Min(int.MaxValue / 2, Math.Round(metres)) : 0;
    int? altitude = altitudeMetres is { } height && double.IsFinite(height) && Math.Abs(height) < 100_000 ? (int)Math.Round(height * 10) : null;
    return new LocationPoint(utc, (int)Math.Round(latitude * 1e7), (int)Math.Round(longitude * 1e7), accuracy, altitude, kind);
  }

  /// <summary>1900-01-01 in Unix seconds.</summary>
  public const long MinimumUtc = -2_208_988_800;

  /// <summary>2200-01-01 in Unix seconds.</summary>
  public const long MaximumUtc = 7_258_118_400;

  public DateTime UtcTime => DateTime.UnixEpoch.AddSeconds(Utc);
}

/// <summary>From <see cref="Utc"/> (Unix seconds) on, the source's clock was <see cref="Minutes"/> from UTC.</summary>
public readonly record struct UtcOffsetChange(long Utc, int Minutes);

/// <summary>The positions of one chunk and the offsets from UTC its source stated for them.</summary>
public sealed record LocationChunk(IReadOnlyList<LocationPoint> Points, IReadOnlyList<UtcOffsetChange> Offsets);

/// <summary>
/// Codec v1 of a chunk of positions, about 7 to 10 bytes a position before compression:
/// a version byte (1), the point count, the base time (Unix seconds), base latitude and longitude (1e-7 degrees),
/// the offsets from UTC the source stated (a count, then seconds from the base time and minutes, each change once),
/// then per position in time order: seconds since the one before, the latitude and longitude change in
/// 1e-7 degrees, the accuracy in metres (0: none), a byte of the kind (low four bits) and whether a height
/// follows (bit 4), and the height change in decimetres from the last position with a height. Signed values
/// are zigzag varints, others unsigned varints (LEB128). Codec 2 is the same bytes compressed with Deflate.
/// </summary>
public static class LocationChunkCodec
{
  public const byte Version = 1;

  /// <summary>The stored codec of plain v1 bytes.</summary>
  public const int Plain = 1;

  /// <summary>The stored codec of v1 bytes compressed with Deflate.</summary>
  public const int Deflated = 2;

  private const byte KindMask = 0x0F;
  private const byte HasAltitude = 0x10;

  /// <summary>
  /// Encodes positions in time order (a position earlier than the one before is refused) with the offsets their
  /// source stated. With <paramref name="compress"/> the bytes are compressed when that makes them smaller.
  /// </summary>
  public static (int Codec, byte[] Data) Encode(IReadOnlyList<LocationPoint> points, IReadOnlyList<UtcOffsetChange>? offsets = null, bool compress = true)
  {
    ArgumentNullException.ThrowIfNull(points);
    offsets ??= [];
    var writer = new VarintWriter((points.Count * 12) + (offsets.Count * 6) + 32);
    writer.Byte(Version);
    writer.Unsigned((ulong)points.Count);
    var baseUtc = points.Count > 0 ? points[0].Utc : offsets.Count > 0 ? offsets[0].Utc : 0;
    var baseLatitude = points.Count > 0 ? points[0].LatitudeE7 : 0;
    var baseLongitude = points.Count > 0 ? points[0].LongitudeE7 : 0;
    writer.Signed(baseUtc);
    writer.Signed(baseLatitude);
    writer.Signed(baseLongitude);
    writer.Unsigned((ulong)offsets.Count);
    var previousOffsetUtc = baseUtc;
    foreach (var offset in offsets)
    {
      writer.Signed(offset.Utc - previousOffsetUtc);
      writer.Signed(offset.Minutes);
      previousOffsetUtc = offset.Utc;
    }

    var time = baseUtc;
    long latitude = baseLatitude;
    long longitude = baseLongitude;
    long altitude = 0;
    foreach (var point in points)
    {
      if (point.Utc < time)
      {
        throw new ArgumentException("Positions must be in time order.", nameof(points));
      }

      writer.Unsigned((ulong)(point.Utc - time));
      writer.Signed(point.LatitudeE7 - latitude);
      writer.Signed(point.LongitudeE7 - longitude);
      writer.Unsigned((ulong)Math.Max(0, point.AccuracyMetres));
      var flags = (byte)((byte)point.Kind & KindMask);
      if (point.AltitudeDecimetres is { } height)
      {
        writer.Byte((byte)(flags | HasAltitude));
        writer.Signed(height - altitude);
        altitude = height;
      }
      else
      {
        writer.Byte(flags);
      }

      time = point.Utc;
      latitude = point.LatitudeE7;
      longitude = point.LongitudeE7;
    }

    var plain = writer.ToArray();
    if (!compress || plain.Length < 64)
    {
      return (Plain, plain);
    }

    using var packed = new MemoryStream(plain.Length / 2);
    using (var deflate = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true))
    {
      deflate.Write(plain);
    }

    return packed.Length < plain.Length ? (Deflated, packed.ToArray()) : (Plain, plain);
  }

  /// <summary>Positions as one stored value: the codec in the first byte, then the chunk (a move's path).</summary>
  public static byte[] Pack(IReadOnlyList<LocationPoint> points)
  {
    var (codec, data) = Encode(points);
    var stored = new byte[data.Length + 1];
    stored[0] = (byte)codec;
    data.CopyTo(stored, 1);
    return stored;
  }

  /// <summary>Reads a value of <see cref="Pack"/>.</summary>
  public static LocationChunk Unpack(ReadOnlySpan<byte> stored) =>
      stored.Length > 0 ? Decode(stored[0], stored[1..]) : throw new FormatException("The stored positions are empty.");

  /// <summary>Decodes a chunk; a damaged or unknown chunk throws <see cref="FormatException"/>.</summary>
  public static LocationChunk Decode(int codec, ReadOnlySpan<byte> data)
  {
    if (codec == Deflated)
    {
      using var input = new MemoryStream(data.ToArray());
      using var deflate = new DeflateStream(input, CompressionMode.Decompress);
      using var plain = new MemoryStream();
      try
      {
        deflate.CopyTo(plain);
      }
      catch (InvalidDataException ex)
      {
        throw new FormatException("The chunk's compressed bytes are damaged.", ex);
      }

      return DecodePlain(plain.GetBuffer().AsSpan(0, (int)plain.Length));
    }

    if (codec != Plain)
    {
      throw new FormatException("The chunk has an unknown codec.");
    }

    return DecodePlain(data);
  }

  private static LocationChunk DecodePlain(ReadOnlySpan<byte> data)
  {
    try
    {
      return DecodeChecked(data);
    }
    catch (OverflowException ex)
    {
      throw new FormatException("A value in the chunk is out of range.", ex);
    }
  }

  private static LocationChunk DecodeChecked(ReadOnlySpan<byte> data)
  {
    var reader = new VarintReader(data);
    if (reader.Byte() != Version)
    {
      throw new FormatException("The chunk has an unknown version.");
    }

    var count = reader.Unsigned();
    if (count > (ulong)data.Length)
    {
      throw new FormatException("The chunk's point count does not fit its length.");
    }

    var time = reader.Signed();
    var latitude = reader.Signed();
    var longitude = reader.Signed();
    var offsetCount = reader.Unsigned();
    if (offsetCount > (ulong)data.Length)
    {
      throw new FormatException("The chunk's offset count does not fit its length.");
    }

    var offsets = new UtcOffsetChange[(int)offsetCount];
    var offsetTime = time;
    for (var index = 0; index < offsets.Length; index++)
    {
      offsetTime += reader.Signed();
      offsets[index] = new UtcOffsetChange(offsetTime, checked((int)reader.Signed()));
    }

    var points = new LocationPoint[(int)count];
    long altitude = 0;
    for (var index = 0; index < points.Length; index++)
    {
      time += checked((long)reader.Unsigned());
      latitude += reader.Signed();
      longitude += reader.Signed();
      var accuracy = reader.Unsigned();
      var flags = reader.Byte();
      int? height = null;
      if ((flags & HasAltitude) != 0)
      {
        altitude += reader.Signed();
        height = checked((int)altitude);
      }

      points[index] = new LocationPoint(time, checked((int)latitude), checked((int)longitude), (int)Math.Min(accuracy, int.MaxValue), height, (LocationPointKind)(flags & KindMask));
    }

    if (!reader.AtEnd)
    {
      throw new FormatException("The chunk has bytes after its last point.");
    }

    return new LocationChunk(points, offsets);
  }

  private sealed class VarintWriter(int capacity)
  {
    private byte[] buffer = new byte[Math.Max(16, capacity)];
    private int length;

    public void Byte(byte value)
    {
      Ensure(1);
      buffer[length++] = value;
    }

    public void Signed(long value) => Unsigned((ulong)((value << 1) ^ (value >> 63)));

    public void Unsigned(ulong value)
    {
      Ensure(10);
      while (value >= 0x80)
      {
        buffer[length++] = (byte)(value | 0x80);
        value >>= 7;
      }

      buffer[length++] = (byte)value;
    }

    public byte[] ToArray() => buffer.AsSpan(0, length).ToArray();

    private void Ensure(int more)
    {
      if (length + more > buffer.Length)
      {
        Array.Resize(ref buffer, Math.Max(buffer.Length * 2, length + more));
      }
    }
  }

  private ref struct VarintReader(ReadOnlySpan<byte> data)
  {
    private readonly ReadOnlySpan<byte> data = data;
    private int position;

    public readonly bool AtEnd => position == data.Length;

    public byte Byte()
    {
      if (position >= data.Length)
      {
        throw new FormatException("The chunk ends too early.");
      }

      return data[position++];
    }

    public long Signed()
    {
      var raw = Unsigned();
      return (long)(raw >> 1) ^ -(long)(raw & 1);
    }

    public ulong Unsigned()
    {
      ulong value = 0;
      for (var shift = 0; shift < 64; shift += 7)
      {
        var next = Byte();
        value |= (ulong)(next & 0x7F) << shift;
        if (next < 0x80)
        {
          return value;
        }
      }

      throw new FormatException("A number in the chunk is too long.");
    }
  }
}
