using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>What a PMTiles archive written here is: its tile type and compression, its zooms and its bounds.</summary>
internal sealed record PmTilesLayout(byte TileType, byte TileCompression, int MinZoom, int MaxZoom, double West, double South, double East, double North);

/// <summary>
/// Writes a PMTiles version 3 archive: the header, the root directory (with leaf directories when the entries do not fit
/// in the first 16 KiB), the metadata and the tile data, in that order. Directories and metadata are gzipped. Tiles that
/// share stored bytes point at one copy, and a run of tile ids with the same bytes is one entry.
/// </summary>
internal static class PmTilesWriter
{
  /// <summary>The header and the root directory are read in one request of this many bytes.</summary>
  private const int FirstRead = 16_384;

  private const int FirstLeafSize = 4_096;

  /// <param name="tiles">The tiles in tile id order, each with the index of its stored bytes in <paramref name="contentLengths"/>.</param>
  /// <param name="contentLengths">The length of each stored tile, in the order the bytes are written.</param>
  /// <param name="writeContent">Writes the bytes of one stored tile to the stream.</param>
  public static void Write(
      string path,
      PmTilesLayout layout,
      string metadata,
      IReadOnlyList<(ulong TileId, int Content)> tiles,
      IReadOnlyList<uint> contentLengths,
      Action<int, Stream> writeContent)
  {
    var offsets = new ulong[contentLengths.Count];
    ulong dataLength = 0;
    for (var i = 0; i < contentLengths.Count; i++)
    {
      offsets[i] = dataLength;
      dataLength += contentLengths[i];
    }

    var entries = new List<PmTilesEntry>(tiles.Count);
    // Clustered: each stored tile is first met in tile id order where it lies in the data.
    var clustered = true;
    var newest = -1;
    var lastContent = -1;
    ulong? lastId = null;
    foreach (var (tileId, content) in tiles)
    {
      if (lastId is { } previous && tileId <= previous)
      {
        throw new ArgumentException("The tiles must be in tile id order, each once.", nameof(tiles));
      }

      if (entries.Count > 0 && entries[^1] is var last && content == lastContent && tileId == last.TileId + last.RunLength)
      {
        entries[^1] = last with { RunLength = last.RunLength + 1 };
      }
      else
      {
        entries.Add(new PmTilesEntry { TileId = tileId, Offset = offsets[content], Length = contentLengths[content], RunLength = 1 });
      }

      if (content > newest)
      {
        clustered &= content == newest + 1;
        newest = content;
      }

      lastContent = content;
      lastId = tileId;
    }

    var (root, leaves) = Directories(entries);
    var metadataBytes = Gzip(Encoding.UTF8.GetBytes(metadata));
    var rootOffset = (ulong)PmTilesHeader.Size;
    var metadataOffset = rootOffset + (ulong)root.Length;
    var leavesOffset = metadataOffset + (ulong)metadataBytes.Length;
    var dataOffset = leavesOffset + (ulong)leaves.Length;

    var header = new byte[PmTilesHeader.Size];
    PmTilesArchive.Magic.CopyTo(header);
    header[7] = 3;
    void U64(int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(at), value);
    void E7(int at, double value) => BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(at), (int)Math.Round(value * 1e7));
    U64(8, rootOffset);
    U64(16, (ulong)root.Length);
    U64(24, metadataOffset);
    U64(32, (ulong)metadataBytes.Length);
    U64(40, leavesOffset);
    U64(48, (ulong)leaves.Length);
    U64(56, dataOffset);
    U64(64, dataLength);
    U64(72, (ulong)entries.Sum(entry => (long)entry.RunLength));
    U64(80, (ulong)entries.Count);
    U64(88, (ulong)contentLengths.Count);
    header[96] = clustered ? (byte)1 : (byte)0;
    header[97] = PmTilesHeader.CompressionGzip;
    header[98] = layout.TileCompression;
    header[99] = layout.TileType;
    header[100] = (byte)layout.MinZoom;
    header[101] = (byte)layout.MaxZoom;
    E7(102, layout.West);
    E7(106, layout.South);
    E7(110, layout.East);
    E7(114, layout.North);
    header[118] = (byte)layout.MinZoom;
    E7(119, (layout.West + layout.East) / 2);
    E7(123, (layout.South + layout.North) / 2);

    using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
    file.Write(header);
    file.Write(root);
    file.Write(metadataBytes);
    file.Write(leaves);
    for (var i = 0; i < contentLengths.Count; i++)
    {
      var before = file.Position;
      writeContent(i, file);
      if ((ulong)(file.Position - before) != contentLengths[i])
      {
        throw new InvalidDataException("A stored tile was not written whole.");
      }
    }
  }

  /// <summary>The root directory alone when it fits in the first read with the header, else a root of leaf directories.</summary>
  private static (byte[] Root, byte[] Leaves) Directories(List<PmTilesEntry> entries)
  {
    var single = Gzip(PmTilesDirectory.Encode(entries));
    if (single.Length + PmTilesHeader.Size <= FirstRead)
    {
      return (single, []);
    }

    for (var size = FirstLeafSize; ; size *= 2)
    {
      using var leaves = new MemoryStream();
      var rootEntries = new List<PmTilesEntry>();
      for (var start = 0; start < entries.Count; start += size)
      {
        var leaf = Gzip(PmTilesDirectory.Encode(entries.GetRange(start, Math.Min(size, entries.Count - start))));
        rootEntries.Add(new PmTilesEntry { TileId = entries[start].TileId, Offset = (ulong)leaves.Length, Length = (uint)leaf.Length, RunLength = 0 });
        leaves.Write(leaf);
      }

      var root = Gzip(PmTilesDirectory.Encode(rootEntries));
      if (root.Length + PmTilesHeader.Size <= FirstRead)
      {
        return (root, leaves.ToArray());
      }
    }
  }

  private static byte[] Gzip(byte[] data)
  {
    using var output = new MemoryStream();
    using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
    {
      gzip.Write(data);
    }

    return output.ToArray();
  }
}
