using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Minnex.Photos.Sidecar;

/// <summary>What a PMTiles archive holds, from its fixed 127-byte header.</summary>
public sealed record PmTilesHeader(
        int Version,
        ulong RootDirectoryOffset,
        ulong RootDirectoryLength,
        ulong MetadataOffset,
        ulong MetadataLength,
        ulong LeafDirectoriesOffset,
        ulong LeafDirectoriesLength,
        ulong TileDataOffset,
        ulong TileDataLength,
        ulong AddressedTiles,
        byte InternalCompression,
        byte TileCompression,
        byte TileType,
        int MinZoom,
        int MaxZoom,
        double MinLon,
        double MinLat,
        double MaxLon,
        double MaxLat)
{
  public const int Size = 127;
  public const byte CompressionNone = 1;
  public const byte CompressionGzip = 2;
  public const byte CompressionBrotli = 3;
  public const byte TileTypeVector = 1;

  public bool Contains(double lat, double lon) => lon >= MinLon && lon <= MaxLon && lat >= MinLat && lat <= MaxLat;

  /// <summary>The header in the first <see cref="Size"/> bytes, or null when they are not the header of a PMTiles version 3 archive.</summary>
  public static PmTilesHeader? Parse(ReadOnlySpan<byte> bytes)
  {
    if (bytes.Length < Size || !bytes[..7].SequenceEqual(PmTilesArchive.Magic) || bytes[7] != 3)
    {
      return null;
    }

    var data = bytes[..Size];
    ulong U64(ReadOnlySpan<byte> all, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(all[offset..]);
    double E7(ReadOnlySpan<byte> all, int offset) => BinaryPrimitives.ReadInt32LittleEndian(all[offset..]) / 1e7;
    return new PmTilesHeader(
            data[7],
            U64(data, 8), U64(data, 16), U64(data, 24), U64(data, 32), U64(data, 40), U64(data, 48), U64(data, 56), U64(data, 64), U64(data, 72),
            data[97], data[98], data[99], data[100], data[101],
            E7(data, 102), E7(data, 106), E7(data, 110), E7(data, 114));
  }
}

/// <summary>One entry of a PMTiles directory: a run of tiles that share one stored tile, or a leaf directory (run length 0).</summary>
internal struct PmTilesEntry
{
  public ulong TileId;
  public ulong Offset;
  public uint Length;
  public uint RunLength;
}

/// <summary>The directories of a PMTiles archive: how they are read, searched and written.</summary>
internal static class PmTilesDirectory
{
  /// <summary>The deepest a tile is looked for: the root and up to three levels of leaf directories.</summary>
  public const int MaxDepth = 4;

  public static PmTilesEntry[] Parse(byte[] data)
  {
    var position = 0;
    var count = checked((int)PmTilesArchive.ReadVarint(data, ref position));
    var entries = new PmTilesEntry[count];
    ulong lastId = 0;
    for (var i = 0; i < count; i++)
    {
      lastId += PmTilesArchive.ReadVarint(data, ref position);
      entries[i].TileId = lastId;
    }

    for (var i = 0; i < count; i++)
    {
      entries[i].RunLength = (uint)PmTilesArchive.ReadVarint(data, ref position);
    }

    for (var i = 0; i < count; i++)
    {
      entries[i].Length = (uint)PmTilesArchive.ReadVarint(data, ref position);
    }

    for (var i = 0; i < count; i++)
    {
      var value = PmTilesArchive.ReadVarint(data, ref position);
      entries[i].Offset = value == 0 && i > 0 ? entries[i - 1].Offset + entries[i - 1].Length : value - 1;
    }

    return entries;
  }

  /// <summary>The entries encoded as the format writes them, not yet compressed.</summary>
  public static byte[] Encode(IReadOnlyList<PmTilesEntry> entries)
  {
    using var stream = new MemoryStream();
    WriteVarint(stream, (ulong)entries.Count);
    ulong lastId = 0;
    foreach (var entry in entries)
    {
      WriteVarint(stream, entry.TileId - lastId);
      lastId = entry.TileId;
    }

    foreach (var entry in entries)
    {
      WriteVarint(stream, entry.RunLength);
    }

    foreach (var entry in entries)
    {
      WriteVarint(stream, entry.Length);
    }

    for (var i = 0; i < entries.Count; i++)
    {
      WriteVarint(stream, i > 0 && entries[i].Offset == entries[i - 1].Offset + entries[i - 1].Length ? 0 : entries[i].Offset + 1);
    }

    return stream.ToArray();
  }

  /// <summary>The last entry whose tile id is at most <paramref name="tileId"/>; -1 when there is none.</summary>
  public static int Find(PmTilesEntry[] directory, ulong tileId)
  {
    var low = 0;
    var high = directory.Length - 1;
    var found = -1;
    while (low <= high)
    {
      var middle = (low + high) >>> 1;
      if (directory[middle].TileId <= tileId)
      {
        found = middle;
        low = middle + 1;
      }
      else
      {
        high = middle - 1;
      }
    }

    return found;
  }

  /// <summary>
  /// What one directory says of a tile: its stored range in the tile data (<c>Tile</c>), the leaf directory to look in
  /// (<c>Leaf</c>), or neither when the archive has no such tile.
  /// </summary>
  public static (PmTilesEntry? Tile, PmTilesEntry? Leaf) Look(PmTilesEntry[] directory, ulong tileId)
  {
    var index = Find(directory, tileId);
    if (index < 0)
    {
      return (null, null);
    }

    var entry = directory[index];
    if (entry.RunLength == 0)
    {
      return (null, entry);
    }

    return tileId < entry.TileId + entry.RunLength ? (entry, null) : (null, null);
  }

  private static void WriteVarint(Stream stream, ulong value)
  {
    while (value >= 0x80)
    {
      stream.WriteByte((byte)(value | 0x80));
      value >>= 7;
    }

    stream.WriteByte((byte)value);
  }
}

/// <summary>
/// Reads single tiles from a PMTiles (version 3) archive by byte range, straight from disk: an archive
/// is gigabytes and is never loaded whole. Positional reads make one archive safe to share between
/// threads. Leaf directories are decoded on first use and kept, up to <see cref="LeafDirectoryLimit"/>.
/// </summary>
public sealed class PmTilesArchive : IDisposable
{
  public static ReadOnlySpan<byte> Magic => "PMTiles"u8;

  /// <summary>The most decoded leaf directories kept; the cache is cleared when it is full.</summary>
  private const int LeafDirectoryLimit = 512;

  private readonly SafeFileHandle handle;
  private readonly PmTilesEntry[] root;
  private readonly ConcurrentDictionary<ulong, PmTilesEntry[]> leaves = new();
  private int leafCount;

  private PmTilesArchive(string path, SafeFileHandle handle, PmTilesHeader header, PmTilesEntry[] root)
  {
    Path = path;
    this.handle = handle;
    Header = header;
    this.root = root;
  }

  public string Path { get; }
  public PmTilesHeader Header { get; }

  public static PmTilesArchive Open(string path)
  {
    // An overlapped handle lets reads from many threads run at once; a synchronous handle serializes them.
    var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess | FileOptions.Asynchronous);
    try
    {
      var header = ReadHeader(handle) ?? throw new InvalidDataException($"'{path}' is not a PMTiles version 3 archive.");
      var root = PmTilesDirectory.Parse(Decompress(ReadBytes(handle, header.RootDirectoryOffset, header.RootDirectoryLength), header.InternalCompression));
      return new PmTilesArchive(path, handle, header, root);
    }
    catch
    {
      handle.Dispose();
      throw;
    }
  }

  /// <summary>The header of <paramref name="path"/>, or null when the file is not a PMTiles version 3 archive.</summary>
  public static PmTilesHeader? TryReadHeader(string path)
  {
    try
    {
      using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      return ReadHeader(handle);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  /// <summary>The archive's metadata document (JSON), decompressed.</summary>
  public string ReadMetadata() => Header.MetadataLength == 0
          ? "{}"
          : Encoding.UTF8.GetString(Decompress(ReadBytes(handle, Header.MetadataOffset, Header.MetadataLength), Header.InternalCompression));

  /// <summary>The tile's bytes as stored (still compressed by the archive's tile compression), or null when the archive has no such tile.</summary>
  public byte[]? ReadTile(int z, int x, int y) => Locate(z, x, y) is { } stored
          ? ReadTileData(stored.Offset, stored.Length)
          : null;

  /// <summary>Whether the archive has the tile.</summary>
  public bool HasTile(int z, int x, int y) => Locate(z, x, y) is not null;

  /// <summary>Where the tile's bytes are in the tile data, or null when the archive has no such tile.</summary>
  public (ulong Offset, uint Length)? Locate(int z, int x, int y)
  {
    if (z < Header.MinZoom || z > Header.MaxZoom || x < 0 || y < 0 || x >= 1 << z || y >= 1 << z)
    {
      return null;
    }

    return Locate(TileId(z, x, y));
  }

  /// <summary>Where the tile of this id is in the tile data, or null when the archive has no such tile.</summary>
  public (ulong Offset, uint Length)? Locate(ulong tileId)
  {
    var directory = root;
    for (var depth = 0; depth < PmTilesDirectory.MaxDepth; depth++)
    {
      var (tile, leaf) = PmTilesDirectory.Look(directory, tileId);
      if (tile is { } found)
      {
        return (found.Offset, found.Length);
      }

      if (leaf is not { } next)
      {
        return null;
      }

      directory = LeafDirectory(next);
    }

    return null;
  }

  /// <summary>Bytes of the tile data, from <paramref name="offset"/> into it.</summary>
  public byte[] ReadTileData(ulong offset, uint length) => ReadBytes(handle, Header.TileDataOffset + offset, length);

  /// <summary>The tile decompressed, or null when the archive has no such tile.</summary>
  public byte[]? ReadTileDecompressed(int z, int x, int y) => ReadTile(z, x, y) is { } stored
          ? Decompress(stored, Header.TileCompression)
          : null;

  public void Dispose() => handle.Dispose();

  /// <summary>The PMTiles tile id: the tiles of all lower zooms, then the Hilbert curve position of (x, y).</summary>
  public static ulong TileId(int z, int x, int y)
  {
    ulong baseId = 0;
    for (var zoom = 0; zoom < z; zoom++)
    {
      baseId += 1UL << (2 * zoom);
    }

    long tx = x;
    long ty = y;
    ulong d = 0;
    for (var s = z > 0 ? 1L << (z - 1) : 0; s > 0; s >>= 1)
    {
      var rx = (tx & s) > 0 ? 1L : 0L;
      var ry = (ty & s) > 0 ? 1L : 0L;
      d += (ulong)(s * s * ((3 * rx) ^ ry));
      if (ry == 0)
      {
        if (rx == 1)
        {
          tx = s - 1 - tx;
          ty = s - 1 - ty;
        }

        (tx, ty) = (ty, tx);
      }
    }

    return baseId + d;
  }

  /// <summary>The tile at zoom <paramref name="z"/> that holds the position (Web Mercator, clamped to the grid).</summary>
  public static (int X, int Y) TileOf(double lat, double lon, int z)
  {
    var n = 1 << z;
    var x = (int)Math.Floor((lon + 180) / 360 * n);
    var r = lat * Math.PI / 180;
    var y = (int)Math.Floor((1 - Math.Log(Math.Tan(r) + (1 / Math.Cos(r))) / Math.PI) / 2 * n);
    return (Math.Clamp(x, 0, n - 1), Math.Clamp(y, 0, n - 1));
  }

  /// <summary>
  /// <paramref name="data"/> decompressed by the archive's compression code. Data marked as not
  /// compressed or of unknown compression that starts with the gzip signature is gunzipped.
  /// </summary>
  public static byte[] Decompress(byte[] data, byte compression) => Decompress(data, compression, int.MaxValue);

  /// <summary>As <see cref="Decompress(byte[], byte)"/>, refusing data that decompresses to more than <paramref name="most"/> bytes.</summary>
  public static byte[] Decompress(byte[] data, byte compression, int most)
  {
    var gzip = compression == PmTilesHeader.CompressionGzip
            || (compression is 0 or PmTilesHeader.CompressionNone && data.Length >= 2 && data[0] == 0x1f && data[1] == 0x8b);
    if (!gzip && compression is 0 or PmTilesHeader.CompressionNone)
    {
      return data;
    }

    using Stream input = gzip
            ? new GZipStream(new MemoryStream(data), CompressionMode.Decompress)
            : compression == PmTilesHeader.CompressionBrotli
                    ? new BrotliStream(new MemoryStream(data), CompressionMode.Decompress)
                    : throw new NotSupportedException($"PMTiles compression {compression} is not supported.");
    using var output = new MemoryStream((int)Math.Min(most, (long)data.Length * 4));
    var buffer = new byte[1 << 16];
    int read;
    while ((read = input.Read(buffer)) > 0)
    {
      if (output.Length + read > most)
      {
        throw new InvalidDataException($"A part of the map archive decompresses to more than {most} bytes.");
      }

      output.Write(buffer, 0, read);
    }

    return output.ToArray();
  }

  private PmTilesEntry[] LeafDirectory(PmTilesEntry entry)
  {
    if (leaves.TryGetValue(entry.Offset, out var cached))
    {
      return cached;
    }

    var directory = PmTilesDirectory.Parse(Decompress(ReadBytes(handle, Header.LeafDirectoriesOffset + entry.Offset, entry.Length), Header.InternalCompression));
    if (Interlocked.Increment(ref leafCount) > LeafDirectoryLimit)
    {
      leaves.Clear();
      Interlocked.Exchange(ref leafCount, 0);
    }

    leaves[entry.Offset] = directory;
    return directory;
  }

  private static PmTilesHeader? ReadHeader(SafeFileHandle handle)
  {
    var bytes = new byte[PmTilesHeader.Size];
    return RandomAccess.Read(handle, bytes, 0) < PmTilesHeader.Size ? null : PmTilesHeader.Parse(bytes);
  }

  private static byte[] ReadBytes(SafeFileHandle handle, ulong offset, ulong length)
  {
    if (length > int.MaxValue)
    {
      throw new InvalidDataException("A PMTiles section is too large to read at once.");
    }

    var buffer = new byte[length];
    var read = 0;
    while (read < buffer.Length)
    {
      var n = RandomAccess.Read(handle, buffer.AsSpan(read), (long)offset + read);
      if (n == 0)
      {
        throw new EndOfStreamException("The PMTiles archive ends inside a section.");
      }

      read += n;
    }

    return buffer;
  }

  internal static ulong ReadVarint(ReadOnlySpan<byte> data, ref int position)
  {
    ulong value = 0;
    var shift = 0;
    while (true)
    {
      var b = data[position++];
      value |= (ulong)(b & 0x7f) << shift;
      if ((b & 0x80) == 0)
      {
        return value;
      }

      shift += 7;
      if (shift > 63)
      {
        throw new InvalidDataException("A varint is longer than 64 bits.");
      }
    }
  }
}
