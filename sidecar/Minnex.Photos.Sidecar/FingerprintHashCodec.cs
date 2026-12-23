using System.Globalization;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Fixed serialization conventions for fingerprint and perceptual hash storage.
/// <list type="bullet">
/// <item>Content hashes are exact SHA-256 as a 32-byte big-endian BLOB (hex is display-only).</item>
/// <item>64-bit hashes (xxHash64, dHash, pHash) use SQLite INTEGER as signed Int64 via two's-complement
/// bit reinterpret of the full unsigned 64-bit pattern (unchecked cast of <see cref="ulong"/> bits).</item>
/// </list>
/// </summary>
public static class FingerprintHashCodec
{
  public const int ContentHashByteLength = 32;
  public const int ContentHashHexLength = 64;
  public const int UInt64HexLength = 16;

  public static byte[] ContentHashFromHex(string contentHashHex)
  {
    ValidateContentHashHex(contentHashHex);
    return Convert.FromHexString(contentHashHex);
  }

  public static string ContentHashToHex(ReadOnlySpan<byte> contentHash)
  {
    if (contentHash.Length != ContentHashByteLength)
    {
      throw new ArgumentException($"Content hash BLOB must be exactly {ContentHashByteLength} bytes.", nameof(contentHash));
    }

    return Convert.ToHexString(contentHash).ToLowerInvariant();
  }

  public static void ValidateContentHashHex(string contentHashHex)
  {
    if (string.IsNullOrWhiteSpace(contentHashHex) || contentHashHex.Length != ContentHashHexLength)
    {
      throw new ArgumentException($"Content hash hex must be exactly {ContentHashHexLength} lowercase hex characters.", nameof(contentHashHex));
    }

    for (var index = 0; index < contentHashHex.Length; index++)
    {
      var character = contentHashHex[index];
      var isHex = (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f');
      if (!isHex)
      {
        throw new ArgumentException("Content hash hex must use lowercase [0-9a-f] characters only.", nameof(contentHashHex));
      }
    }
  }

  public static void ValidateContentHashBlob(byte[] contentHash)
  {
    ArgumentNullException.ThrowIfNull(contentHash);
    if (contentHash.Length != ContentHashByteLength)
    {
      throw new ArgumentException($"Content hash BLOB must be exactly {ContentHashByteLength} bytes.", nameof(contentHash));
    }
  }

  /// <summary>
  /// Interprets a 16-character lowercase hex string as an unsigned 64-bit value and stores it
  /// as a signed SQLite INTEGER via two's-complement bit reinterpret.
  /// </summary>
  public static long UInt64HexToSignedInteger(string hex)
  {
    if (string.IsNullOrWhiteSpace(hex) || hex.Length != UInt64HexLength)
    {
      throw new ArgumentException($"64-bit hash hex must be exactly {UInt64HexLength} lowercase hex characters.", nameof(hex));
    }

    if (!ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var bits))
    {
      throw new ArgumentException("64-bit hash hex must use [0-9a-fA-F] characters only.", nameof(hex));
    }

    return unchecked((long)bits);
  }

  public static string SignedIntegerToUInt64Hex(long signedValue) =>
          unchecked((ulong)signedValue).ToString("x16", CultureInfo.InvariantCulture);

  public static string FormatContentHashMismatch(byte[] contentHash, string contentHashHex)
  {
    var blobHex = ContentHashToHex(contentHash);
    return new StringBuilder()
            .Append("content_hash BLOB hex '")
            .Append(blobHex)
            .Append("' does not match content_hash_hex '")
            .Append(contentHashHex)
            .Append("'.")
            .ToString();
  }
}
