using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Dependency-free ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level L, Versions 1..10)
/// producing deterministic inline SVG for web pairing cards and UTF-8 half-block ASCII for terminal output.
/// </summary>
public static class QrCodeEncoder
{
  private sealed record VersionSpec(
      int Version,
      int Size,
      int TotalData,
      int EcPerBlock,
      (int Count, int DataCodewords)[] Blocks,
      int[] Align,
      int VersionBits);

  private static readonly VersionSpec[] Versions =
  {
    new(1, 21, 19, 7, new[] { (1, 19) }, Array.Empty<int>(), 0),
    new(2, 25, 34, 10, new[] { (1, 34) }, new[] { 6, 18 }, 0),
    new(3, 29, 55, 15, new[] { (1, 55) }, new[] { 6, 22 }, 0),
    new(4, 33, 80, 20, new[] { (1, 80) }, new[] { 6, 26 }, 0),
    new(5, 37, 108, 26, new[] { (1, 108) }, new[] { 6, 30 }, 0),
    new(6, 41, 136, 18, new[] { (2, 68) }, new[] { 6, 34 }, 0),
    new(7, 45, 156, 20, new[] { (2, 78) }, new[] { 6, 22, 38 }, 0x07c94),
    new(8, 49, 194, 24, new[] { (2, 97) }, new[] { 6, 24, 42 }, 0x085bc),
    new(9, 53, 232, 30, new[] { (2, 116) }, new[] { 6, 26, 46 }, 0x09a99),
    new(10, 57, 274, 18, new[] { (2, 68), (2, 69) }, new[] { 6, 28, 50 }, 0x0a4d3),
  };

  private static readonly byte[] GfExp = new byte[512];
  private static readonly byte[] GfLog = new byte[256];

  static QrCodeEncoder()
  {
    var x = 1;
    for (var i = 0; i < 255; i++)
    {
      GfExp[i] = (byte)x;
      GfLog[x] = (byte)i;
      x <<= 1;
      if ((x & 0x100) != 0)
      {
        x ^= 0x11d;
      }
    }

    for (var i = 255; i < 512; i++)
    {
      GfExp[i] = GfExp[i - 255];
    }
  }

  public static (int Size, byte[] Modules) EncodeMatrix(string text)
  {
    ArgumentNullException.ThrowIfNull(text);
    var bytes = Encoding.UTF8.GetBytes(text);
    var spec = Versions.FirstOrDefault(v => bytes.Length <= v.TotalData - (v.Version <= 9 ? 2 : 3))
        ?? throw new ArgumentOutOfRangeException(nameof(text), "Pairing link is too long to encode as a QR code.");

    var size = spec.Size;
    var baseModules = new byte[size * size];
    var reserved = new byte[size * size];

    void SetFixed(int r, int c, bool dark)
    {
      if (r < 0 || c < 0 || r >= size || c >= size)
      {
        return;
      }

      baseModules[r * size + c] = dark ? (byte)1 : (byte)0;
      reserved[r * size + c] = 1;
    }

    void PlaceFinder(int top, int left)
    {
      for (var dr = -1; dr <= 7; dr++)
      {
        for (var dc = -1; dc <= 7; dc++)
        {
          var inBox = dr is >= 0 and <= 6 && dc is >= 0 and <= 6;
          var dark = inBox && (dr == 0 || dr == 6 || dc == 0 || dc == 6 || (dr is >= 2 and <= 4 && dc is >= 2 and <= 4));
          SetFixed(top + dr, left + dc, dark);
        }
      }
    }

    PlaceFinder(0, 0);
    PlaceFinder(0, size - 7);
    PlaceFinder(size - 7, 0);

    for (var i = 8; i < size - 8; i++)
    {
      SetFixed(6, i, i % 2 == 0);
      SetFixed(i, 6, i % 2 == 0);
    }

    foreach (var r in spec.Align)
    {
      foreach (var c in spec.Align)
      {
        if (reserved[r * size + c] != 0)
        {
          continue;
        }

        for (var dr = -2; dr <= 2; dr++)
        {
          for (var dc = -2; dc <= 2; dc++)
          {
            var dark = Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1;
            SetFixed(r + dr, c + dc, dark);
          }
        }
      }
    }

    for (var i = 0; i <= 8; i++)
    {
      if (i != 6)
      {
        reserved[8 * size + i] = 1;
        reserved[i * size + 8] = 1;
      }
    }

    for (var i = 0; i < 8; i++)
    {
      reserved[8 * size + (size - 1 - i)] = 1;
    }

    for (var i = 0; i < 7; i++)
    {
      reserved[(size - 7 + i) * size + 8] = 1;
    }

    SetFixed(size - 8, 8, true);

    if (spec.VersionBits != 0)
    {
      for (var i = 0; i < 18; i++)
      {
        var bit = ((spec.VersionBits >> i) & 1) == 1;
        var a = i / 3;
        var b = size - 11 + (i % 3);
        SetFixed(a, b, bit);
        SetFixed(b, a, bit);
      }
    }

    var codewords = Interleave(EncodeDataCodewords(bytes, spec), spec);
    var bitIndex = 0;
    var totalBits = codewords.Length * 8;
    var upward = true;
    for (var right = size - 1; right >= 1; right -= 2)
    {
      if (right == 6)
      {
        right = 5;
      }

      for (var step = 0; step < size; step++)
      {
        var r = upward ? size - 1 - step : step;
        for (var colOffset = 0; colOffset < 2; colOffset++)
        {
          var c = right - colOffset;
          if (reserved[r * size + c] != 0)
          {
            continue;
          }

          var dark = bitIndex < totalBits && (((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) == 1);
          bitIndex++;
          baseModules[r * size + c] = dark ? (byte)1 : (byte)0;
        }
      }

      upward = !upward;
    }

    var bestScore = int.MaxValue;
    var bestModules = baseModules;
    for (var mask = 0; mask < 8; mask++)
    {
      var candidate = (byte[])baseModules.Clone();
      for (var r = 0; r < size; r++)
      {
        for (var c = 0; c < size; c++)
        {
          if (reserved[r * size + c] == 0 && MaskBit(mask, r, c))
          {
            candidate[r * size + c] ^= 1;
          }
        }
      }

      PlaceFormat(candidate, size, mask);
      var score = Penalty(candidate, size);
      if (score < bestScore)
      {
        bestScore = score;
        bestModules = candidate;
      }
    }

    return (size, bestModules);
  }

  /// <summary>Renders a deterministic inline SVG QR code with a 4-module quiet zone.</summary>
  public static string RenderSvg(string payload, string label = "Pairing QR code")
  {
    var (size, modules) = EncodeMatrix(payload);
    const int quiet = 4;
    var viewBox = size + quiet * 2;
    var path = new StringBuilder(size * size * 8);
    for (var r = 0; r < size; r++)
    {
      for (var c = 0; c < size; c++)
      {
        if (modules[r * size + c] != 0)
        {
          path.Append('M').Append(c + quiet).Append(',').Append(r + quiet).Append("h1v1h-1z");
        }
      }
    }

    var escapedLabel = System.Net.WebUtility.HtmlEncode(label);
    return $"<svg class=\"net-qr-svg\" xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {viewBox} {viewBox}\" role=\"img\" aria-label=\"{escapedLabel}\" shape-rendering=\"crispEdges\"><rect width=\"{viewBox}\" height=\"{viewBox}\" fill=\"#ffffff\"/><path fill=\"#111111\" d=\"{path}\"/></svg>";
  }

  /// <summary>
  /// Renders a compact UTF-8 half-block QR code suitable for terminals and SSH sessions.
  /// Dark modules map to dark cells and the 2-module quiet zone surrounds the symbol.
  /// </summary>
  public static string RenderAscii(string payload)
  {
    var (size, modules) = EncodeMatrix(payload);
    const int quiet = 2;
    var total = size + quiet * 2;

    bool IsDark(int r, int c)
    {
      var mr = r - quiet;
      var mc = c - quiet;
      return mr >= 0 && mc >= 0 && mr < size && mc < size && modules[mr * size + mc] != 0;
    }

    var sb = new StringBuilder((total + 2) * (total / 2 + 2));
    for (var r = 0; r < total; r += 2)
    {
      for (var c = 0; c < total; c++)
      {
        var top = IsDark(r, c);
        var bottom = r + 1 < total && IsDark(r + 1, c);
        // Light background on dark terminals: invert using white blocks for light modules so cameras scan reliably.
        sb.Append((top, bottom) switch
        {
          (false, false) => '\u2588', // full light block
          (false, true) => '\u2580',  // top light, bottom dark
          (true, false) => '\u2584',  // top dark, bottom light
          (true, true) => ' ',        // both dark
        });
      }

      if (r + 2 < total)
      {
        sb.Append('\n');
      }
    }

    return sb.ToString();
  }

  private static byte GfMul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

  private static byte[] RsGenerator(int degree)
  {
    var poly = new byte[] { 1 };
    for (var i = 0; i < degree; i++)
    {
      var next = new byte[poly.Length + 1];
      var root = GfExp[i];
      for (var j = 0; j < poly.Length; j++)
      {
        next[j] ^= poly[j];
        next[j + 1] ^= GfMul(poly[j], root);
      }

      poly = next;
    }

    return poly;
  }

  private static byte[] RsRemainder(ReadOnlySpan<byte> data, int ecCount)
  {
    var gen = RsGenerator(ecCount);
    var rem = new byte[ecCount];
    foreach (var b in data)
    {
      var factor = (byte)(b ^ rem[0]);
      Array.Copy(rem, 1, rem, 0, ecCount - 1);
      rem[ecCount - 1] = 0;
      if (factor != 0)
      {
        for (var i = 0; i < ecCount; i++)
        {
          rem[i] ^= GfMul(gen[i + 1], factor);
        }
      }
    }

    return rem;
  }

  private static int FormatBits(int mask)
  {
    var data = (0b01 << 3) | (mask & 0b111);
    var rem = data << 10;
    for (var bit = 14; bit >= 10; bit--)
    {
      if (((rem >> bit) & 1) != 0)
      {
        rem ^= 0x537 << (bit - 10);
      }
    }

    return ((data << 10) | rem) ^ 0x5412;
  }

  private static byte[] EncodeDataCodewords(byte[] bytes, VersionSpec spec)
  {
    var bits = new List<byte>(spec.TotalData * 8);
    void Push(int value, int count)
    {
      for (var i = count - 1; i >= 0; i--)
      {
        bits.Add((byte)((value >> i) & 1));
      }
    }

    var countBits = spec.Version <= 9 ? 8 : 16;
    Push(0b0100, 4);
    Push(bytes.Length, countBits);
    foreach (var b in bytes)
    {
      Push(b, 8);
    }

    var totalBits = spec.TotalData * 8;
    var terminator = Math.Min(4, totalBits - bits.Count);
    for (var i = 0; i < terminator; i++)
    {
      bits.Add(0);
    }

    while (bits.Count % 8 != 0)
    {
      bits.Add(0);
    }

    var output = new byte[spec.TotalData];
    var index = 0;
    for (var i = 0; i < bits.Count; i += 8)
    {
      byte value = 0;
      for (var b = 0; b < 8; b++)
      {
        value = (byte)((value << 1) | bits[i + b]);
      }

      output[index++] = value;
    }

    byte[] pad = { 0xec, 0x11 };
    var padIndex = 0;
    while (index < output.Length)
    {
      output[index++] = pad[padIndex++ % 2];
    }

    return output;
  }

  private static byte[] Interleave(byte[] data, VersionSpec spec)
  {
    var dataBlocks = new List<byte[]>();
    var ecBlocks = new List<byte[]>();
    var offset = 0;
    foreach (var (count, length) in spec.Blocks)
    {
      for (var i = 0; i < count; i++)
      {
        var slice = new byte[length];
        Array.Copy(data, offset, slice, 0, length);
        offset += length;
        dataBlocks.Add(slice);
        ecBlocks.Add(RsRemainder(slice, spec.EcPerBlock));
      }
    }

    var maxData = dataBlocks.Max(b => b.Length);
    var result = new List<byte>(data.Length + ecBlocks.Count * spec.EcPerBlock);
    for (var i = 0; i < maxData; i++)
    {
      foreach (var block in dataBlocks)
      {
        if (i < block.Length)
        {
          result.Add(block[i]);
        }
      }
    }

    for (var i = 0; i < spec.EcPerBlock; i++)
    {
      foreach (var block in ecBlocks)
      {
        result.Add(block[i]);
      }
    }

    return result.ToArray();
  }

  private static bool MaskBit(int mask, int r, int c) => mask switch
  {
    0 => (r + c) % 2 == 0,
    1 => r % 2 == 0,
    2 => c % 3 == 0,
    3 => (r + c) % 3 == 0,
    4 => ((r / 2) + (c / 3)) % 2 == 0,
    5 => ((r * c) % 2) + ((r * c) % 3) == 0,
    6 => (((r * c) % 2) + ((r * c) % 3)) % 2 == 0,
    _ => (((r + c) % 2) + ((r * c) % 3)) % 2 == 0,
  };

  private static void PlaceFormat(byte[] modules, int size, int mask)
  {
    var bits = FormatBits(mask);
    void Set(int r, int c, bool dark) => modules[r * size + c] = dark ? (byte)1 : (byte)0;

    for (var i = 0; i <= 5; i++)
    {
      Set(8, i, ((bits >> (14 - i)) & 1) == 1);
    }

    Set(8, 7, ((bits >> 8) & 1) == 1);
    Set(8, 8, ((bits >> 7) & 1) == 1);
    Set(7, 8, ((bits >> 6) & 1) == 1);
    for (var i = 9; i < 15; i++)
    {
      Set(14 - i, 8, ((bits >> (14 - i)) & 1) == 1);
    }

    for (var i = 0; i < 8; i++)
    {
      Set(8, size - 1 - i, ((bits >> i) & 1) == 1);
    }

    for (var i = 0; i < 7; i++)
    {
      Set(size - 7 + i, 8, ((bits >> (14 - i)) & 1) == 1);
    }

    Set(size - 8, 8, true);
  }

  private static int Penalty(byte[] modules, int size)
  {
    var score = 0;
    for (var r = 0; r < size; r++)
    {
      var run = 1;
      for (var c = 1; c < size; c++)
      {
        if (modules[r * size + c] == modules[r * size + c - 1])
        {
          run++;
        }
        else
        {
          if (run >= 5)
          {
            score += 3 + (run - 5);
          }

          run = 1;
        }
      }

      if (run >= 5)
      {
        score += 3 + (run - 5);
      }
    }

    for (var c = 0; c < size; c++)
    {
      var run = 1;
      for (var r = 1; r < size; r++)
      {
        if (modules[r * size + c] == modules[(r - 1) * size + c])
        {
          run++;
        }
        else
        {
          if (run >= 5)
          {
            score += 3 + (run - 5);
          }

          run = 1;
        }
      }

      if (run >= 5)
      {
        score += 3 + (run - 5);
      }
    }

    for (var r = 0; r < size - 1; r++)
    {
      for (var c = 0; c < size - 1; c++)
      {
        var v = modules[r * size + c];
        if (v == modules[r * size + c + 1] && v == modules[(r + 1) * size + c] && v == modules[(r + 1) * size + c + 1])
        {
          score += 3;
        }
      }
    }

    var dark = 0;
    foreach (var m in modules)
    {
      dark += m;
    }

    var diff = Math.Abs((dark * 100 / (size * size)) - 50);
    score += (diff / 5) * 10;
    return score;
  }
}
