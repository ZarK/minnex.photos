using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>The chunk codec of the location history: exact round trips, the size per position, and refusal of damaged chunks.</summary>
internal static class LocationCodecTests
{
  public static void Run()
  {
    RoundTripsEveryField();
    StaysSmallForAGpsTrack();
    RefusesDamagedChunks();
    PacksAMovesPath();
  }

  private static void RoundTripsEveryField()
  {
    var random = new Random(7);
    var points = new List<LocationPoint>();
    var time = 1_600_000_000L;
    var latitude = -335_000_000;
    var longitude = 1_799_000_000;
    for (var index = 0; index < 5_000; index++)
    {
      time += random.Next(0, 3) == 0 ? 0 : random.Next(1, 4_000);
      latitude = Math.Clamp(latitude + random.Next(-50_000, 50_000), -900_000_000, 900_000_000);
      longitude = Math.Clamp(longitude + random.Next(-50_000, 50_000), -1_800_000_000, 1_800_000_000);
      int? altitude = random.Next(0, 4) == 0 ? null : random.Next(-4_000, 90_000);
      points.Add(new LocationPoint(time, latitude, longitude, random.Next(0, 3) == 0 ? 0 : random.Next(1, 30_000), altitude, (LocationPointKind)random.Next(0, 8)));
    }

    // A jump across the date line and to the other pole, as a far flight gives.
    points.Add(new LocationPoint(time + 36_000, 899_999_999, -1_799_999_999, 5, -12_000, LocationPointKind.Gps));
    UtcOffsetChange[] offsets = [new(1_600_000_000, 120), new(1_600_050_000, -330), new(1_600_050_000 + 3_600, 345)];
    foreach (var compress in new[] { false, true })
    {
      var (codec, data) = LocationChunkCodec.Encode(points, offsets, compress);
      Equal(codec, compress ? LocationChunkCodec.Deflated : LocationChunkCodec.Plain, "A chunk that compresses smaller is stored compressed, and plain when asked.");
      var decoded = LocationChunkCodec.Decode(codec, data);
      Check(decoded.Points.SequenceEqual(points), $"Every field of every position comes back exactly (compressed: {compress}).");
      Check(decoded.Offsets.SequenceEqual(offsets), "The offsets the source stated come back, negative and half-hour ones too.");
    }

    var empty = LocationChunkCodec.Encode([], [new UtcOffsetChange(1_700_000_000, 60)]);
    Check(LocationChunkCodec.Decode(empty.Codec, empty.Data) is { Points.Count: 0, Offsets: [{ Minutes: 60 }] }, "A chunk of offsets alone round-trips.");
    Throws<ArgumentException>(() => LocationChunkCodec.Encode([points[1], points[0]]), "Positions out of time order are refused.");
  }

  /// <summary>A GPS logger's day: a fix every 5 seconds while walking, accuracy and height changing a little.</summary>
  private static void StaysSmallForAGpsTrack()
  {
    var points = new List<LocationPoint>();
    var random = new Random(3);
    for (var index = 0; index < 17_280; index++)
    {
      var metres = index * 1.4 * 5;
      points.Add(LocationPoint.From(1_700_000_000 + (index * 5L), 59.9 + (metres / MetresPerDegree), 10.7 + (Math.Sin(index / 50.0) * 0.001), 3 + random.Next(0, 12), 40 + (index % 30) * 0.3, LocationPointKind.Gps)!.Value);
    }

    var plain = LocationChunkCodec.Encode(points, compress: false).Data.Length / (double)points.Count;
    var packed = LocationChunkCodec.Encode(points).Data.Length / (double)points.Count;
    Console.WriteLine($"location chunk codec: {plain:0.00} bytes per position plain, {packed:0.00} compressed (17,280 GPS fixes of a day)");
    Check(plain is >= 5 and <= 10, $"A GPS track takes about 7 to 10 bytes a position before compression; got {plain:0.00}.");
    Check(packed < plain, "Deflate makes it smaller still.");
  }

  private static void RefusesDamagedChunks()
  {
    var points = new[] { new LocationPoint(1_700_000_000, 1, 2, 3, 4, LocationPointKind.Wifi), new LocationPoint(1_700_000_060, 5, 6, 7, null, LocationPointKind.Cell) };
    var (_, data) = LocationChunkCodec.Encode(points, compress: false);
    Throws<FormatException>(() => LocationChunkCodec.Decode(LocationChunkCodec.Plain, data.AsSpan(0, data.Length - 1)), "A chunk cut short is refused.");
    Throws<FormatException>(() => LocationChunkCodec.Decode(LocationChunkCodec.Plain, [.. data, 0]), "Bytes after the last position are refused.");
    var wrongVersion = data.ToArray();
    wrongVersion[0] = 9;
    Throws<FormatException>(() => LocationChunkCodec.Decode(LocationChunkCodec.Plain, wrongVersion), "An unknown version is refused.");
    Throws<FormatException>(() => LocationChunkCodec.Decode(7, data), "An unknown codec is refused.");
    Throws<FormatException>(() => LocationChunkCodec.Decode(LocationChunkCodec.Deflated, [1, 2, 3, 4, 5]), "Damaged compressed bytes are refused.");
    byte[] latitudeTooLarge = [LocationChunkCodec.Version, 1, 0, 0x80, 0x80, 0x80, 0x80, 0x80, 0x40, 0, 0, 0, 0, 0, 0, 0];
    Throws<FormatException>(() => LocationChunkCodec.Decode(LocationChunkCodec.Plain, latitudeTooLarge), "A latitude past the range of 1e-7 degrees is refused as damage.");
  }

  private static void PacksAMovesPath()
  {
    var points = SyntheticLocationExports.Track(Utc(2024, 1, 1), 60, 10, 50, 30, 20).Select(fix => LocationPoint.From(SyntheticLocationExports.Unix(fix.Utc), fix.Latitude, fix.Longitude, fix.Accuracy, fix.Altitude, LocationPointKind.Path)!.Value).ToArray();
    var packed = LocationChunkCodec.Pack(points);
    Check(LocationChunkCodec.Unpack(packed).Points.SequenceEqual(points), "A move's path is stored with its codec in the first byte and comes back whole.");
  }
}
