using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Minnex.Photos.Pipeline;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>Bayer color filter array phase for SMPTE RDD 30 ARRIRAW sensor data.</summary>
public enum AriBayerPattern
{
  Bggr,
  Rggb,
  Grbg,
  Gbrg,
}

/// <summary>Validated header and embedded metadata extracted from an ARRI ALEXA (<c>.ari</c>) v3 file.</summary>
public sealed record AriRawHeader(
    int Version,
    int HeaderSize,
    int Width,
    int Height,
    long ImageDataOffset,
    long ImageDataSize,
    AriBayerPattern BayerPattern,
    int BlackLevel,
    float RedGain,
    float GreenGain,
    float BlueGain,
    string Make,
    string? Model,
    string? Firmware,
    int? Iso,
    int? WhiteBalanceKelvin,
    string? CaptureDateTimeIso,
    bool IsLittleEndian = true);

/// <summary>
/// Self-contained, fuzz-safe C# reader and preview decoder for SMPTE RDD 30 ARRIRAW v3 (<c>.ari</c>)
/// uncompressed 12-bit packed Bayer cinema RAW files. Streams row pairs with bounded memory, validates
/// every offset and dimension strictly against file length, applies camera white balance, ARRI Wide Gamut
/// to Rec.709/sRGB color conversion, and writes a standard sRGB PNG preview for libvips.
/// </summary>
public static class AriRawDecoder
{
  public const int MinHeaderSize = 256;
  public const int MaxHeaderSize = 1_048_576;
  public const int MinDimension = 16;
  public const int MaxDimension = 16_384;
  public const long MaxPixelCount = 100_000_000L;

  private const uint LittleEndianMarker = 0x78563412u;
  private const uint BigEndianMarker = 0x12345678u;

  public static bool IsAriExtension(string? extensionOrPath) =>
      !string.IsNullOrWhiteSpace(extensionOrPath)
      && string.Equals(MediaFormatCatalog.NormalizeExtension(extensionOrPath), "ari", StringComparison.Ordinal);

  /// <summary>Parses and strictly validates an ARRIRAW v3 header from <paramref name="ariPath"/>.</summary>
  public static bool TryReadHeader(string ariPath, out AriRawHeader? header, out string? error)
  {
    header = null;
    error = null;
    if (string.IsNullOrWhiteSpace(ariPath) || !File.Exists(ariPath))
    {
      error = "The .ari file does not exist.";
      return false;
    }

    try
    {
      using var stream = new FileStream(ariPath, FileMode.Open, FileAccess.Read, FileShare.Read);
      var fileLength = stream.Length;
      if (fileLength < MinHeaderSize)
      {
        error = "The .ari file is smaller than the minimum ARRIRAW v3 header size.";
        return false;
      }

      var initialBytes = (int)Math.Min(fileLength, 4096L);
      var buffer = new byte[initialBytes];
      stream.ReadExactly(buffer);
      return TryParseHeader(buffer, fileLength, out header, out error);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      error = $"Could not read .ari header: {ex.Message}";
      return false;
    }
  }

  /// <summary>Parses and strictly validates an ARRIRAW v3 header span against <paramref name="fileLength"/>.</summary>
  public static bool TryParseHeader(ReadOnlySpan<byte> headerBytes, long fileLength, out AriRawHeader? header, out string? error)
  {
    header = null;
    error = null;

    if (headerBytes.Length < MinHeaderSize || fileLength < MinHeaderSize)
    {
      error = "Truncated ARRIRAW v3 header.";
      return false;
    }

    if (!headerBytes[..4].SequenceEqual("ARRI"u8))
    {
      error = "Missing 'ARRI' magic signature.";
      return false;
    }

    var markerLe = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(4, 4));
    bool littleEndian;
    if (markerLe == LittleEndianMarker)
    {
      littleEndian = true;
    }
    else if (markerLe == BigEndianMarker)
    {
      littleEndian = false;
    }
    else
    {
      error = $"Unrecognized ARRIRAW byte-order marker 0x{markerLe:X8}.";
      return false;
    }

    var headerSize = ReadUInt32(headerBytes, 0x08, littleEndian);
    var version = ReadUInt32(headerBytes, 0x0C, littleEndian);
    if (version != 3)
    {
      error = $"Unsupported ARRIRAW header version {version}; only version 3 is supported.";
      return false;
    }

    if (headerSize < MinHeaderSize || headerSize > MaxHeaderSize || headerSize > fileLength)
    {
      error = $"ARRIRAW header size {headerSize} is out of valid bounds.";
      return false;
    }

    var width = ReadUInt32(headerBytes, 0x14, littleEndian);
    var height = ReadUInt32(headerBytes, 0x18, littleEndian);
    if (width < MinDimension || width > MaxDimension || height < MinDimension || height > MaxDimension)
    {
      error = $"ARRIRAW dimensions {width}x{height} are outside allowed bounds ({MinDimension}..{MaxDimension}).";
      return false;
    }

    if ((width & 1) != 0 || (height & 1) != 0)
    {
      error = $"ARRIRAW Bayer dimensions {width}x{height} must be even.";
      return false;
    }

    var pixelCount = (long)width * height;
    if (pixelCount > MaxPixelCount)
    {
      error = $"ARRIRAW pixel count {pixelCount} exceeds maximum supported pixel limit ({MaxPixelCount}).";
      return false;
    }

    var expectedPackedBytes = (pixelCount * 3L) / 2L;
    var rawOffset = ReadUInt32(headerBytes, 0x44, littleEndian);
    var imageDataOffset = rawOffset == 0 ? (long)headerSize : rawOffset;
    var rawSize = ReadUInt32(headerBytes, 0x48, littleEndian);
    var imageDataSize = rawSize == 0 ? expectedPackedBytes : rawSize;

    if (imageDataOffset < headerSize || imageDataSize < expectedPackedBytes)
    {
      error = $"ARRIRAW image payload offset/size ({imageDataOffset}, {imageDataSize}) is invalid for {width}x{height} 12-bit Bayer data.";
      return false;
    }

    if (imageDataOffset > fileLength || imageDataSize > fileLength - imageDataOffset)
    {
      error = $"ARRIRAW image payload ({imageDataOffset} + {imageDataSize}) exceeds file size ({fileLength}).";
      return false;
    }

    var redGain = ClampGain(ReadSingle(headerBytes, 0x64, littleEndian));
    var greenGain = ClampGain(ReadSingle(headerBytes, 0x68, littleEndian));
    var blueGain = ClampGain(ReadSingle(headerBytes, 0x6C, littleEndian));

    var rawBlack = ReadUInt32(headerBytes, 0x78, littleEndian);
    var blackLevel = rawBlack <= 1024 ? (int)rawBlack : 256;

    var rawKelvin = ReadUInt32(headerBytes, 0x5C, littleEndian);
    int? kelvin = rawKelvin is >= 1000 and <= 25000 ? (int)rawKelvin : null;

    var bayerPattern = headerBytes.Length >= 0x140
        ? ParseBayerPattern(headerBytes.Slice(0x13C, 4), littleEndian)
        : AriBayerPattern.Bggr;

    var model = ReadAsciiString(headerBytes, 0x2F8, 64);
    var firmware = ReadAsciiString(headerBytes, 0x2E0, 24);
    var rawIso = headerBytes.Length >= 0x7FC ? ReadUInt32(headerBytes, 0x7F8, littleEndian) : 0u;
    int? iso = rawIso is >= 50 and <= 204_800 ? (int)rawIso : null;
    var captureDateTime = headerBytes.Length >= 0x184 ? TryParseBcdDateTime(headerBytes.Slice(0x17C, 8), littleEndian) : null;

    header = new AriRawHeader(
        (int)version,
        (int)headerSize,
        (int)width,
        (int)height,
        imageDataOffset,
        imageDataSize,
        bayerPattern,
        blackLevel,
        redGain,
        greenGain,
        blueGain,
        "ARRI",
        model,
        firmware,
        iso,
        kelvin,
        captureDateTime,
        littleEndian);
    return true;
  }

  /// <summary>
  /// Decodes an ARRIRAW v3 (<c>.ari</c>) file into a bounded sRGB PNG preview at
  /// <paramref name="outputPath"/> without loading the full sensor frame into memory.
  /// </summary>
  public static bool TryDecodeToPngFile(
      string ariPath,
      string outputPath,
      int maxProxyDimension,
      out AriRawHeader? header,
      out string? error)
  {
    header = null;
    error = null;
    if (maxProxyDimension < 32)
    {
      error = "maxProxyDimension must be at least 32.";
      return false;
    }

    if (!TryReadHeader(ariPath, out header, out error) || header is null)
    {
      return false;
    }

    var width = header.Width;
    var height = header.Height;
    var rowBytes = (width * 3) / 2;
    var halfWidth = width / 2;
    var halfHeight = height / 2;

    // Integer stride >= 1 over 2x2 Bayer quads so the decoded preview stays strictly within maxProxyDimension.
    var longHalf = Math.Max(halfWidth, halfHeight);
    var quadStep = Math.Max(1, (longHalf + maxProxyDimension - 1) / maxProxyDimension);
    var outWidth = Math.Max(1, (halfWidth + quadStep - 1) / quadStep);
    var outHeight = Math.Max(1, (halfHeight + quadStep - 1) / quadStep);

    try
    {
      using var input = new FileStream(ariPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 65536);
      var rowBuf0 = new byte[rowBytes];
      var rowBuf1 = new byte[rowBytes];
      var pixels0 = new ushort[width];
      var pixels1 = new ushort[width];

      // Pass 1: sparse highlight sampling for gentle automatic exposure scaling.
      var samples = new List<int>(4096);
      var sampleRowStep = Math.Max(2, (height / 32) & ~1);
      var sampleColStep = Math.Max(2, (width / 64) & ~1);
      for (var y = 0; y < height; y += sampleRowStep)
      {
        input.Position = header.ImageDataOffset + (long)y * rowBytes;
        input.ReadExactly(rowBuf0);
        Unpack12BitRow(rowBuf0, pixels0, header.IsLittleEndian);
        for (var x = 0; x < width; x += sampleColStep)
        {
          samples.Add(pixels0[x]);
        }
      }

      samples.Sort();
      var p99Raw = samples.Count > 0 ? samples[Math.Min(samples.Count - 1, (int)(samples.Count * 0.99))] : 1024;
      var range = Math.Max(p99Raw - header.BlackLevel, 64);
      var exposureScale = 1.0f / range;

      var directory = Path.GetDirectoryName(outputPath);
      if (!string.IsNullOrEmpty(directory))
      {
        Directory.CreateDirectory(directory);
      }

      var rgbPixels = new byte[checked(outWidth * outHeight * 3)];
      var outOffset = 0;
      for (var oy = 0; oy < outHeight; oy++)
      {
        var sy = Math.Min(height - 2, oy * quadStep * 2);
        input.Position = header.ImageDataOffset + (long)sy * rowBytes;
        input.ReadExactly(rowBuf0);
        input.ReadExactly(rowBuf1);
        Unpack12BitRow(rowBuf0, pixels0, header.IsLittleEndian);
        Unpack12BitRow(rowBuf1, pixels1, header.IsLittleEndian);

        for (var ox = 0; ox < outWidth; ox++)
        {
          var sx = Math.Min(width - 2, ox * quadStep * 2);
          var p00 = pixels0[sx];
          var p01 = pixels0[sx + 1];
          var p10 = pixels1[sx];
          var p11 = pixels1[sx + 1];

          float rawR, rawG, rawB;
          switch (header.BayerPattern)
          {
            case AriBayerPattern.Rggb:
              rawR = p00;
              rawG = (p01 + p10) * 0.5f;
              rawB = p11;
              break;
            case AriBayerPattern.Grbg:
              rawG = (p00 + p11) * 0.5f;
              rawR = p01;
              rawB = p10;
              break;
            case AriBayerPattern.Gbrg:
              rawG = (p00 + p11) * 0.5f;
              rawB = p01;
              rawR = p10;
              break;
            default: // Bggr
              rawB = p00;
              rawG = (p01 + p10) * 0.5f;
              rawR = p11;
              break;
          }

          var r = Math.Max(0f, rawR - header.BlackLevel) * header.RedGain * exposureScale;
          var g = Math.Max(0f, rawG - header.BlackLevel) * header.GreenGain * exposureScale;
          var b = Math.Max(0f, rawB - header.BlackLevel) * header.BlueGain * exposureScale;

          // ARRI Wide Gamut -> Rec.709 / sRGB D65 3x3 matrix.
          var sr = (1.617523f * r) - (0.537287f * g) - (0.080237f * b);
          var sg = (-0.070573f * r) + (1.334613f * g) - (0.264040f * b);
          var sb = (-0.021102f * r) - (0.226954f * g) + (1.248056f * b);

          rgbPixels[outOffset++] = LinearToSrgbByte(sr);
          rgbPixels[outOffset++] = LinearToSrgbByte(sg);
          rgbPixels[outOffset++] = LinearToSrgbByte(sb);
        }
      }

      using var preview = Image.NewFromMemory(rgbPixels, outWidth, outHeight, bands: 3, format: Enums.BandFormat.Uchar);
      preview.Pngsave(outputPath, compression: 1);
      return true;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or VipsException)
    {
      TryDeleteFile(outputPath);
      error = $"Failed to decode .ari file '{ariPath}': {ex.Message}";
      return false;
    }
  }

  internal static void Unpack12BitRow(ReadOnlySpan<byte> packed, Span<ushort> destination, bool littleEndian)
  {
    if (littleEndian)
    {
      Unpack12BitLittleEndianRow(packed, destination);
    }
    else
    {
      Unpack12BitBigEndianRow(packed, destination);
    }
  }

  internal static void Unpack12BitLittleEndianRow(ReadOnlySpan<byte> packed, Span<ushort> destination)
  {
    var src = 0;
    for (var x = 0; x + 1 < destination.Length; x += 2)
    {
      var b0 = packed[src++];
      var b1 = packed[src++];
      var b2 = packed[src++];
      destination[x] = (ushort)(b0 | ((b1 & 0x0F) << 8));
      destination[x + 1] = (ushort)((b1 >> 4) | (b2 << 4));
    }
  }

  internal static void Unpack12BitBigEndianRow(ReadOnlySpan<byte> packed, Span<ushort> destination)
  {
    var src = 0;
    for (var x = 0; x + 1 < destination.Length; x += 2)
    {
      var b0 = packed[src++];
      var b1 = packed[src++];
      var b2 = packed[src++];
      destination[x] = (ushort)((b0 << 4) | (b1 >> 4));
      destination[x + 1] = (ushort)(((b1 & 0x0F) << 8) | b2);
    }
  }

  private static byte LinearToSrgbByte(float value)
  {
    var clamped = Math.Clamp(value, 0f, 1f);
    var srgb = clamped <= 0.0031308f
        ? 12.92f * clamped
        : (1.055f * MathF.Pow(clamped, 1f / 2.4f)) - 0.055f;
    return (byte)Math.Clamp((int)(srgb * 255f + 0.5f), 0, 255);
  }

  private static float ClampGain(float value) =>
      float.IsFinite(value) && value is >= 0.25f and <= 4.0f ? value : 1.0f;

  private static uint ReadUInt32(ReadOnlySpan<byte> span, int offset, bool littleEndian) =>
      littleEndian
          ? BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4))
          : BinaryPrimitives.ReadUInt32BigEndian(span.Slice(offset, 4));

  private static float ReadSingle(ReadOnlySpan<byte> span, int offset, bool littleEndian) =>
      littleEndian
          ? BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset, 4))
          : BinaryPrimitives.ReadSingleBigEndian(span.Slice(offset, 4));

  private static AriBayerPattern ParseBayerPattern(ReadOnlySpan<byte> fourcc, bool littleEndian)
  {
    // SMPTE RDD 30 stores the 4-character CFA FourCC as a 32-bit word in header endianness
    // (so little-endian bytes "RGGB" represent uint32 'B','G','G','R' = BGGR).
    Span<char> chars = stackalloc char[4];
    if (littleEndian)
    {
      chars[0] = (char)fourcc[3];
      chars[1] = (char)fourcc[2];
      chars[2] = (char)fourcc[1];
      chars[3] = (char)fourcc[0];
    }
    else
    {
      chars[0] = (char)fourcc[0];
      chars[1] = (char)fourcc[1];
      chars[2] = (char)fourcc[2];
      chars[3] = (char)fourcc[3];
    }

    var pattern = new string(chars);
    return pattern switch
    {
      "RGGB" => AriBayerPattern.Rggb,
      "GRBG" => AriBayerPattern.Grbg,
      "GBRG" => AriBayerPattern.Gbrg,
      _ => AriBayerPattern.Bggr,
    };
  }

  private static string? ReadAsciiString(ReadOnlySpan<byte> span, int offset, int maxLength)
  {
    if (offset >= span.Length)
    {
      return null;
    }

    var available = Math.Min(maxLength, span.Length - offset);
    var slice = span.Slice(offset, available);
    var end = 0;
    while (end < slice.Length && slice[end] != 0 && slice[end] != 0xFF)
    {
      if (slice[end] < 0x20 || slice[end] > 0x7E)
      {
        return null;
      }

      end++;
    }

    if (end == 0)
    {
      return null;
    }

    var text = Encoding.ASCII.GetString(slice[..end]).Trim();
    return text.Length > 0 ? text : null;
  }

  private static string? TryParseBcdDateTime(ReadOnlySpan<byte> bytes, bool littleEndian)
  {
    // ARRI stores BCD date in 4 bytes (LE: DD MM YY CC) and time in 4 bytes (LE: FF SS MM HH).
    if (bytes.Length < 8)
    {
      return null;
    }

    var day = DecodeBcd(littleEndian ? bytes[0] : bytes[3]);
    var month = DecodeBcd(littleEndian ? bytes[1] : bytes[2]);
    var yearLow = DecodeBcd(littleEndian ? bytes[2] : bytes[1]);
    var century = DecodeBcd(littleEndian ? bytes[3] : bytes[0]);
    var second = DecodeBcd(littleEndian ? bytes[5] : bytes[6]);
    var minute = DecodeBcd(littleEndian ? bytes[6] : bytes[5]);
    var hour = DecodeBcd(littleEndian ? bytes[7] : bytes[4]);
    if (day < 1 || month < 1 || yearLow < 0 || century < 19 || century > 21 || hour < 0 || minute < 0 || second < 0)
    {
      return null;
    }

    var year = century * 100 + yearLow;
    if (hour > 23 || minute > 59 || second > 59 || month > 12 || day > DateTime.DaysInMonth(year, month))
    {
      return null;
    }

    return string.Create(
        CultureInfo.InvariantCulture,
        $"{year:0000}-{month:00}-{day:00}T{hour:00}:{minute:00}:{second:00}");
  }

  private static int DecodeBcd(byte b)
  {
    var hi = b >> 4;
    var lo = b & 0x0F;
    return hi <= 9 && lo <= 9 ? (hi * 10) + lo : -1;
  }

  private static void TryDeleteFile(string path)
  {
    try
    {
      File.Delete(path);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
  }
}
