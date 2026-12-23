using System.Buffers.Binary;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What a HEIF-family file (HEIC, HEIF or AVIF) says about itself before any pixel is decoded: the
/// brands of its file type box, which name the image codec, the ICC profile of its primary image,
/// whether that image is a grid of tiles, and its primary spatial extents and transform properties.
/// Only the file type box and the meta box are read.
/// </summary>
internal sealed record HeifContainer(
  IReadOnlySet<string> Brands,
  byte[]? PrimaryIccProfile,
  bool PrimaryIsGrid = false,
  int? PrimaryWidth = null,
  int? PrimaryHeight = null,
  int? PrimaryRotationAngle = null,
  int? PrimaryMirrorAxis = null)
{
  /// <summary>The meta box of a still is a few kilobytes; a larger one is not read.</summary>
  private const long MaximumMetaBytes = 16 * 1024 * 1024;

  private const int MaximumTopLevelBoxes = 64;

  private static readonly HashSet<string> Av1Brands = new(StringComparer.Ordinal) { "avif", "avis" };

  private static readonly HashSet<string> HevcBrands = new(StringComparer.Ordinal) { "heic", "heix", "heim", "heis", "hevc", "hevx" };

  /// <summary>
  /// The image codec that the brands name. A low-overhead (mif3) file keeps its items in a compact
  /// box that ffmpeg does not read, so it counts as another codec even when its brand is HEVC.
  /// </summary>
  public HeifCodec Codec =>
          Brands.Overlaps(Av1Brands) ? HeifCodec.Av1
          : Brands.Overlaps(HevcBrands) && !Brands.Contains("mif3") ? HeifCodec.Hevc
          : HeifCodec.Other;

  /// <summary>The container of <paramref name="path"/>, or null when it has no file type box.</summary>
  public static HeifContainer? Read(string path)
  {
    try
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
      HashSet<string>? brands = null;
      byte[]? icc = null;
      var grid = false;
      int? primaryWidth = null;
      int? primaryHeight = null;
      int? primaryRotation = null;
      int? primaryMirror = null;
      Span<byte> header = stackalloc byte[16];
      for (var box = 0; box < MaximumTopLevelBoxes && stream.Position < stream.Length; box++)
      {
        var start = stream.Position;
        if (stream.Read(header[..8]) < 8)
        {
          break;
        }

        long size = BinaryPrimitives.ReadUInt32BigEndian(header);
        var type = Encoding.ASCII.GetString(header[4..8]);
        var headerLength = 8;
        if (size == 1)
        {
          stream.ReadExactly(header[8..16]);
          size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
          headerLength = 16;
        }
        else if (size == 0)
        {
          size = stream.Length - start;
        }

        if (size < headerLength || start + size > stream.Length)
        {
          break;
        }

        var payloadLength = size - headerLength;
        if (type == "ftyp" && payloadLength is >= 8 and <= 4096)
        {
          brands = ReadBrands(Read(stream, (int)payloadLength));
        }
        else if (type == "meta" && brands is not null && payloadLength <= MaximumMetaBytes)
        {
          var meta = Read(stream, (int)payloadLength);
          var primaryProperties = PrimaryProperties(meta);
          icc = primaryProperties.IccProfile;
          primaryWidth = primaryProperties.Width;
          primaryHeight = primaryProperties.Height;
          primaryRotation = primaryProperties.RotationAngle;
          primaryMirror = primaryProperties.MirrorAxis;
          grid = PrimaryItemType(meta) == "grid";
          break;
        }

        if (brands is null && box == 0)
        {
          return null;
        }

        stream.Position = start + size;
      }

      return brands is null ? null : new HeifContainer(brands, icc, grid, primaryWidth, primaryHeight, primaryRotation, primaryMirror);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or IndexOutOfRangeException)
    {
      return null;
    }
  }

  private static byte[] Read(Stream stream, int length)
  {
    var buffer = new byte[length];
    stream.ReadExactly(buffer);
    return buffer;
  }

  private static HashSet<string> ReadBrands(byte[] payload)
  {
    var major = Encoding.ASCII.GetString(payload, 0, 4);
    var brands = new HashSet<string>(StringComparer.Ordinal) { major };

    // A low-overhead (mif3) file names its codec brand in the minor version field.
    if (major == "mif3")
    {
      brands.Add(Encoding.ASCII.GetString(payload, 4, 4));
    }

    for (var offset = 8; offset + 4 <= payload.Length; offset += 4)
    {
      brands.Add(Encoding.ASCII.GetString(payload, offset, 4));
    }

    return brands;
  }

  /// <summary>
  /// The colour profile ('prof' or 'rICC'), spatial extents ('ispe'), rotation ('irot'), and mirror
  /// ('imir') properties associated with the primary item, from the meta box payload.
  /// </summary>
  private static (byte[]? IccProfile, int? Width, int? Height, int? RotationAngle, int? MirrorAxis) PrimaryProperties(byte[] meta)
  {
    // The meta box is a full box: version and flags come before its children.
    var children = Children(meta, 4, meta.Length);
    if (!children.TryGetValue("pitm", out var pitm) || !children.TryGetValue("iprp", out var iprp))
    {
      return (null, null, null, null, null);
    }

    var primary = meta[pitm.Start] == 0
            ? BinaryPrimitives.ReadUInt16BigEndian(meta.AsSpan(pitm.Start + 4))
            : BinaryPrimitives.ReadUInt32BigEndian(meta.AsSpan(pitm.Start + 4));
    var properties = new List<(string Type, int Start, int End)>();
    var associations = new List<int>();
    foreach (var (type, start, end) in Boxes(meta, iprp.Start, iprp.End))
    {
      if (type == "ipco")
      {
        properties.AddRange(Boxes(meta, start, end));
      }
      else if (type == "ipma")
      {
        associations.AddRange(Associations(meta, start, end, primary));
      }
    }

    byte[]? icc = null;
    int? width = null;
    int? height = null;
    int? rotation = null;
    int? mirror = null;

    foreach (var index in associations)
    {
      if (index < 1 || index > properties.Count)
      {
        continue;
      }

      var (type, start, end) = properties[index - 1];
      if (type == "colr" && icc is null && end - start > 4)
      {
        var colourType = Encoding.ASCII.GetString(meta, start, 4);
        if (colourType is "prof" or "rICC")
        {
          icc = meta[(start + 4)..end];
        }
      }
      else if (type == "ispe" && width is null && end - start >= 12 && meta[start] == 0)
      {
        var w = BinaryPrimitives.ReadUInt32BigEndian(meta.AsSpan(start + 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(meta.AsSpan(start + 8));
        if (w is > 0 and <= int.MaxValue && h is > 0 and <= int.MaxValue)
        {
          width = (int)w;
          height = (int)h;
        }
      }
      else if (type == "irot" && rotation is null && end - start >= 1)
      {
        rotation = meta[start] & 0x03;
      }
      else if (type == "imir" && mirror is null && end - start >= 1)
      {
        mirror = meta[start] & 0x01;
      }
    }

    return (icc, width, height, rotation, mirror);
  }

  /// <summary>
  /// The item type of the primary item ('hvc1', 'av01', 'grid' and so on), from the item
  /// information entries (infe version 2 or 3) of the meta box payload. Null when it is not listed.
  /// </summary>
  private static string? PrimaryItemType(byte[] meta)
  {
    var children = Children(meta, 4, meta.Length);
    if (!children.TryGetValue("pitm", out var pitm) || !children.TryGetValue("iinf", out var iinf))
    {
      return null;
    }

    var primary = meta[pitm.Start] == 0
            ? BinaryPrimitives.ReadUInt16BigEndian(meta.AsSpan(pitm.Start + 4))
            : BinaryPrimitives.ReadUInt32BigEndian(meta.AsSpan(pitm.Start + 4));

    // The iinf box is a full box with a 16-bit (version 0) or 32-bit entry count.
    var entries = iinf.Start + 4 + (meta[iinf.Start] == 0 ? 2 : 4);
    foreach (var (type, start, end) in Boxes(meta, entries, iinf.End))
    {
      if (type != "infe" || end - start < 4 || meta[start] < 2)
      {
        continue;
      }

      var version = meta[start];

      // Version 2 has a 16-bit item ID, version 3 a 32-bit one; the protection index follows.
      var idLength = version == 2 ? 2 : 4;
      if (start + 4 + idLength + 2 + 4 > end)
      {
        continue;
      }

      var item = version == 2
              ? BinaryPrimitives.ReadUInt16BigEndian(meta.AsSpan(start + 4))
              : BinaryPrimitives.ReadUInt32BigEndian(meta.AsSpan(start + 4));
      if (item == primary)
      {
        return Encoding.ASCII.GetString(meta, start + 4 + idLength + 2, 4);
      }
    }

    return null;
  }

  /// <summary>The 1-based property indexes that an ipma box associates with <paramref name="itemId"/>.</summary>
  private static IEnumerable<int> Associations(byte[] meta, int start, int end, uint itemId)
  {
    var version = meta[start];
    var wideIndexes = (meta[start + 3] & 1) != 0;
    var offset = start + 4;
    var entries = BinaryPrimitives.ReadUInt32BigEndian(meta.AsSpan(offset));
    offset += 4;
    for (var entry = 0u; entry < entries && offset < end; entry++)
    {
      uint item;
      if (version < 1)
      {
        item = BinaryPrimitives.ReadUInt16BigEndian(meta.AsSpan(offset));
        offset += 2;
      }
      else
      {
        item = BinaryPrimitives.ReadUInt32BigEndian(meta.AsSpan(offset));
        offset += 4;
      }

      var count = meta[offset++];
      for (var association = 0; association < count; association++)
      {
        int index;
        if (wideIndexes)
        {
          index = BinaryPrimitives.ReadUInt16BigEndian(meta.AsSpan(offset)) & 0x7FFF;
          offset += 2;
        }
        else
        {
          index = meta[offset] & 0x7F;
          offset += 1;
        }

        if (item == itemId)
        {
          yield return index;
        }
      }
    }
  }

  private static Dictionary<string, (int Start, int End)> Children(byte[] data, int start, int end)
  {
    var children = new Dictionary<string, (int Start, int End)>(StringComparer.Ordinal);
    foreach (var (type, childStart, childEnd) in Boxes(data, start, end))
    {
      children.TryAdd(type, (childStart, childEnd));
    }

    return children;
  }

  /// <summary>The boxes between <paramref name="start"/> and <paramref name="end"/>, as payload ranges.</summary>
  private static IEnumerable<(string Type, int Start, int End)> Boxes(byte[] data, int start, int end)
  {
    var offset = start;
    while (offset + 8 <= end)
    {
      var size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
      var type = Encoding.ASCII.GetString(data, offset + 4, 4);
      var boxEnd = size == 0 ? end : offset + (long)size;
      if (size is > 0 and < 8 || boxEnd > end)
      {
        yield break;
      }

      yield return (type, offset + 8, (int)boxEnd);
      offset = (int)boxEnd;
    }
  }
}

internal enum HeifCodec
{
  /// <summary>HEVC images (HEIC).</summary>
  Hevc,

  /// <summary>AV1 images (AVIF).</summary>
  Av1,

  /// <summary>Uncompressed, JPEG or other coded images, or a layout that ffmpeg does not read.</summary>
  Other,
}
