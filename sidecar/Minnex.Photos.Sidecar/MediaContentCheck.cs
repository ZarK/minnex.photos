using System.Text;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>Reads what the first bytes of a found file say about the type its name gives.</summary>
public interface IMediaContentCheck
{
  MediaContentVerdict Check(string absolutePath, string fileFormat);
}

/// <summary>The content checks of the scan.</summary>
public static class MediaContentCheck
{
  public const string DefaultNonMediaReason = "File header is not a recognized photo or video";

  /// <summary>Reads nothing: every file is taken in by its extension.</summary>
  public static IMediaContentCheck ByExtensionOnly { get; } = new ExtensionOnly();

  /// <summary>Reads the first bytes of the file and identifies them with the catalog's signatures.</summary>
  public static IMediaContentCheck Of(MediaFormatCatalog catalog)
  {
    ArgumentNullException.ThrowIfNull(catalog);
    return new FirstBytes(catalog);
  }

  /// <summary>
  /// Reads the first bytes of a file already found to hold no photo or video and returns a short plain-language reason.
  /// </summary>
  public static string DescribeNonMediaFile(string absolutePath, long fileSize)
  {
    if (fileSize == 0)
    {
      return "Empty file";
    }

    var head = new byte[512];
    int read;
    try
    {
      using var stream = new FileStream(absolutePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096);
      read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return DefaultNonMediaReason;
    }

    return DescribeNonMedia(head.AsSpan(0, read), fileSize);
  }

  /// <summary>Classifies the first bytes of a non-media file into a short plain-language reason.</summary>
  public static string DescribeNonMedia(ReadOnlySpan<byte> head, long fileSize)
  {
    if (fileSize == 0 || head.IsEmpty)
    {
      return "Empty file";
    }

    // AppleDouble resource-fork stub (00 05 16 07).
    if (head.Length >= 4 && head[0] == 0x00 && head[1] == 0x05 && head[2] == 0x16 && head[3] == 0x07)
    {
      return "AppleDouble metadata stub";
    }

    // Binary property list ("bplist00").
    if (head.Length >= 8 && head[..8].SequenceEqual("bplist00"u8))
    {
      return "Binary plist data";
    }

    var textSpan = head;
    if (textSpan.Length >= 3 && textSpan[0] == 0xEF && textSpan[1] == 0xBB && textSpan[2] == 0xBF)
    {
      textSpan = textSpan[3..];
    }

    if (IsPrintableUtf8Text(textSpan, out var decoded))
    {
      var trimmed = decoded.AsSpan().TrimStart();
      if (trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
          || trimmed.StartsWith("<!DOCTYPE plist", StringComparison.OrdinalIgnoreCase)
          || trimmed.StartsWith("<plist", StringComparison.OrdinalIgnoreCase))
      {
        return "XML / plist text";
      }

      if (trimmed.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase)
          || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
      {
        return "HTML document";
      }

      if (trimmed.Length > 0 && (trimmed[0] == '{' || trimmed[0] == '['))
      {
        return "JSON text";
      }

      return "Plain text";
    }

    return DefaultNonMediaReason;
  }

  private static bool IsPrintableUtf8Text(ReadOnlySpan<byte> bytes, out string text)
  {
    text = string.Empty;
    if (bytes.IsEmpty)
    {
      return false;
    }

    // Trim any incomplete trailing UTF-8 codepoint from a fixed-size head slice.
    var length = bytes.Length;
    while (length > 0 && (bytes[length - 1] & 0b1100_0000) == 0b1000_0000)
    {
      length--;
    }

    if (length > 0 && (bytes[length - 1] & 0b1000_0000) != 0)
    {
      var lead = bytes[length - 1];
      var expected = (lead & 0b1110_0000) == 0b1100_0000 ? 2
          : (lead & 0b1111_0000) == 0b1110_0000 ? 3
          : (lead & 0b1111_1000) == 0b1111_0000 ? 4
          : 1;
      if (bytes.Length - (length - 1) < expected)
      {
        length--;
      }
    }

    if (length == 0)
    {
      return false;
    }

    var slice = bytes[..length];
    foreach (var value in slice)
    {
      if (value == 0 || (value < 0x20 && value is not (byte)'\t' and not (byte)'\r' and not (byte)'\n'))
      {
        return false;
      }
    }

    try
    {
      var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
      text = strict.GetString(slice);
      return true;
    }
    catch (DecoderFallbackException)
    {
      return false;
    }
  }

  private sealed class ExtensionOnly : IMediaContentCheck
  {
    public MediaContentVerdict Check(string absolutePath, string fileFormat) => new(MediaContentMatch.NoSignature, null);
  }

  /// <summary>
  /// One open and one read of at most <see cref="MediaContentSignatures.HeadLength"/> bytes, while other programs may read
  /// but not write the file. A file that cannot be read now, or gives no bytes, is taken in by its extension; the later
  /// steps report it with its path.
  /// </summary>
  private sealed class FirstBytes(MediaFormatCatalog catalog) : IMediaContentCheck
  {
    public MediaContentVerdict Check(string absolutePath, string fileFormat)
    {
      var head = new byte[MediaContentSignatures.HeadLength];
      int read;
      try
      {
        using var stream = new FileStream(absolutePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096);
        read = stream.ReadAtLeast(head, MediaContentSignatures.HeadLength, throwOnEndOfStream: false);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        return new MediaContentVerdict(MediaContentMatch.NoSignature, null);
      }

      return read == 0
          ? new MediaContentVerdict(MediaContentMatch.NoSignature, null)
          : catalog.Identify(fileFormat, head.AsSpan(0, read));
    }
  }
}
