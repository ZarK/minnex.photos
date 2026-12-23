using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Writes a copy of a PNG with an ICC profile chunk (iCCP) after its header, so that a decoder that
/// drops the source's colour profile still hands readers the right colours.
/// </summary>
internal static class PngIccChunk
{
  private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

  private static readonly uint[] CrcTable = BuildCrcTable();

  /// <summary>
  /// Copies <paramref name="sourcePng"/> to <paramref name="outputPng"/> with <paramref name="profile"/>
  /// embedded. Returns false, and writes nothing, when the source is not a PNG or already names its
  /// colour space (iCCP, sRGB or cICP before the image data).
  /// </summary>
  public static bool TryEmbed(string sourcePng, string outputPng, byte[] profile)
  {
    using var input = new FileStream(sourcePng, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1 << 20);
    Span<byte> header = stackalloc byte[33];
    if (input.Read(header) != header.Length
            || !header[..8].SequenceEqual(Signature)
            || BinaryPrimitives.ReadUInt32BigEndian(header[8..]) != 13
            || !header[12..16].SequenceEqual("IHDR"u8)
            || NamesColourSpace(input))
    {
      return false;
    }

    input.Position = header.Length;
    using var output = new FileStream(outputPng, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1 << 20);
    output.Write(header);
    WriteChunk(output, "iCCP", IccpData(profile));
    input.CopyTo(output, 1 << 20);
    return true;
  }

  /// <summary>True when a chunk before the first IDAT already describes the colour space.</summary>
  private static bool NamesColourSpace(FileStream input)
  {
    Span<byte> chunk = stackalloc byte[8];
    while (input.Read(chunk) == chunk.Length)
    {
      var type = Encoding.ASCII.GetString(chunk[4..]);
      if (type is "IDAT" or "IEND")
      {
        return false;
      }

      if (type is "iCCP" or "sRGB" or "cICP")
      {
        return true;
      }

      input.Position += BinaryPrimitives.ReadUInt32BigEndian(chunk) + 4L;
    }

    return true;
  }

  private static byte[] IccpData(byte[] profile)
  {
    using var data = new MemoryStream();
    data.Write("ICC Profile"u8);
    data.WriteByte(0);
    data.WriteByte(0); // zlib deflate, the only PNG compression method
    using (var zlib = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
    {
      zlib.Write(profile);
    }

    return data.ToArray();
  }

  private static void WriteChunk(Stream output, string type, byte[] data)
  {
    Span<byte> field = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(field, (uint)data.Length);
    output.Write(field);
    var typeBytes = Encoding.ASCII.GetBytes(type);
    output.Write(typeBytes);
    output.Write(data);
    var crc = Crc(Crc(0xFFFFFFFFu, typeBytes), data) ^ 0xFFFFFFFFu;
    BinaryPrimitives.WriteUInt32BigEndian(field, crc);
    output.Write(field);
  }

  private static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
  {
    foreach (var value in bytes)
    {
      crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
    }

    return crc;
  }

  private static uint[] BuildCrcTable()
  {
    var table = new uint[256];
    for (var n = 0u; n < 256; n++)
    {
      var c = n;
      for (var k = 0; k < 8; k++)
      {
        c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
      }

      table[n] = c;
    }

    return table;
  }
}
