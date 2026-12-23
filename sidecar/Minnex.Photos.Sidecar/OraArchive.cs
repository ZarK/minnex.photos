using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Summary of entries discovered inside a validated OpenRaster (<c>.ora</c>) ZIP archive.
/// </summary>
public sealed record OraArchiveInspection(
    string PrimaryStillEntryName,
    int? CanvasWidth,
    int? CanvasHeight,
    int EntryCount,
    long TotalUncompressedBytes);

/// <summary>
/// Read-only reader and security validator for OpenRaster (<c>.ora</c>) ZIP archives.
/// Enforces ZIP magic byte validation, OpenRaster mimetype verification, zip-slip path rejection,
/// entry count limits, compression-ratio guards, and bounded uncompressed byte limits so malformed
/// or adversarial archives fail safely without OOM or disk exhaustion.
/// </summary>
public static class OraArchive
{
  public const int MaxEntryCount = 512;
  public const long MaxEntryUncompressedBytes = 128L * 1024 * 1024;
  public const long MaxTotalUncompressedBytes = 512L * 1024 * 1024;
  public const long MaxStackXmlBytes = 4L * 1024 * 1024;
  public const long MaxMimetypeBytes = 128;
  public const double MaxCompressionRatio = 100.0;
  private const long CompressionRatioCheckThresholdBytes = 1L * 1024 * 1024;

  private const string ExpectedMimeType = "image/openraster";

  public static bool IsOraExtension(string? extensionOrPath) =>
      !string.IsNullOrWhiteSpace(extensionOrPath)
      && string.Equals(MediaFormatCatalog.NormalizeExtension(extensionOrPath), "ora", StringComparison.Ordinal);

  /// <summary>Returns whether the first bytes match the local file header signature (<c>PK\x03\x04</c>) of a non-empty ZIP archive.</summary>
  public static bool HasZipMagic(ReadOnlySpan<byte> head) =>
      head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04;

  /// <summary>Returns whether the first bytes match the PNG signature.</summary>
  public static bool HasPngMagic(ReadOnlySpan<byte> head) =>
      head.Length >= 8
      && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47
      && head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A;

  /// <summary>Validates and inspects an <c>.ora</c> archive read-only.</summary>
  public static bool TryInspect(string oraPath, out OraArchiveInspection? inspection, out string? error)
  {
    inspection = null;
    if (!TryOpenValidated(oraPath, out var stream, out var archive, out error))
    {
      return false;
    }

    using (archive)
    using (stream)
    {
      return TrySelectEntries(archive!, out inspection, out _, out error);
    }
  }

  /// <summary>Extracts the primary rendered PNG (<c>mergedimage.png</c> or fallback <c>Thumbnails/thumbnail.png</c>) to <paramref name="outputPath"/>.</summary>
  public static bool TryExtractMergedPngToFile(string oraPath, string outputPath, out OraArchiveInspection? inspection, out string? error)
  {
    inspection = null;
    if (!TryOpenValidated(oraPath, out var stream, out var archive, out error))
    {
      return false;
    }

    using (archive)
    using (stream)
    {
      if (!TrySelectEntries(archive!, out inspection, out var primaryEntry, out error) || primaryEntry is null)
      {
        return false;
      }

      try
      {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
          Directory.CreateDirectory(directory);
        }

        using (var target = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
          if (!TryCopyBounded(primaryEntry, target, MaxEntryUncompressedBytes, out error))
          {
            target.Dispose();
            TryDeleteFile(outputPath);
            return false;
          }
        }

        var head = new byte[24];
        int read;
        using (var check = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
          read = check.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }

        if (!HasPngMagic(head.AsSpan(0, read)))
        {
          TryDeleteFile(outputPath);
          error = $"OpenRaster still entry '{primaryEntry.FullName}' in '{oraPath}' does not contain a valid PNG header.";
          return false;
        }

        if ((inspection!.CanvasWidth is null || inspection.CanvasHeight is null)
            && read >= 24
            && head[12] == (byte)'I' && head[13] == (byte)'H' && head[14] == (byte)'D' && head[15] == (byte)'R')
        {
          var pngWidth = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(16, 4));
          var pngHeight = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(20, 4));
          if (pngWidth is > 0 and <= 262_144 && pngHeight is > 0 and <= 262_144)
          {
            inspection = inspection with { CanvasWidth = pngWidth, CanvasHeight = pngHeight };
          }
        }

        return true;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        TryDeleteFile(outputPath);
        error = $"Could not write extracted .ora still to '{outputPath}': {ex.Message}";
        return false;
      }
    }
  }

  private static bool TryOpenValidated(string oraPath, out FileStream? stream, out ZipArchive? archive, out string? error)
  {
    stream = null;
    archive = null;
    error = null;

    if (string.IsNullOrWhiteSpace(oraPath) || !File.Exists(oraPath))
    {
      error = "The .ora archive file does not exist.";
      return false;
    }

    try
    {
      stream = new FileStream(oraPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 8192);
      if (stream.Length == 0)
      {
        error = "The .ora archive is empty.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      Span<byte> magic = stackalloc byte[4];
      var read = stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false);
      if (read < 4)
      {
        error = "The .ora archive is truncated and lacks a ZIP signature.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      if (magic[0] == 0x50 && magic[1] == 0x4B && magic[2] == 0x05 && magic[3] == 0x06)
      {
        error = "The .ora archive contains no entries.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      if (!HasZipMagic(magic))
      {
        error = "The .ora file does not start with a valid ZIP magic signature.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      stream.Position = 0;
      archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
      return true;
    }
    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
    {
      error = $"Could not open .ora archive: {ex.Message}";
      DisposePair(ref archive, ref stream);
      return false;
    }
  }

  private static bool TrySelectEntries(
      ZipArchive archive,
      out OraArchiveInspection? inspection,
      out ZipArchiveEntry? primaryEntry,
      out string? error)
  {
    inspection = null;
    primaryEntry = null;
    error = null;

    if (archive.Entries.Count == 0)
    {
      error = "The .ora archive contains no entries.";
      return false;
    }

    if (archive.Entries.Count > MaxEntryCount)
    {
      error = $"The .ora archive exceeds the maximum entry limit ({archive.Entries.Count} > {MaxEntryCount}).";
      return false;
    }

    long totalBytes = 0;
    ZipArchiveEntry? mimetypeEntry = null;
    ZipArchiveEntry? mergedEntry = null;
    ZipArchiveEntry? thumbnailEntry = null;
    ZipArchiveEntry? stackXmlEntry = null;

    foreach (var entry in archive.Entries)
    {
      if (!TryValidateEntryPath(entry.FullName, out error))
      {
        return false;
      }

      if (entry.Length < 0 || entry.Length > MaxEntryUncompressedBytes)
      {
        error = $"Entry '{entry.FullName}' exceeds the maximum allowed uncompressed size ({MaxEntryUncompressedBytes} bytes).";
        return false;
      }

      if (!PassesCompressionRatioGuard(entry, out error))
      {
        return false;
      }

      totalBytes += entry.Length;
      if (totalBytes > MaxTotalUncompressedBytes)
      {
        error = $"The .ora archive exceeds the maximum total uncompressed size ({MaxTotalUncompressedBytes} bytes).";
        return false;
      }

      if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
      {
        continue;
      }

      var normalized = entry.FullName.Replace('\\', '/');
      if (mimetypeEntry is null && string.Equals(normalized, "mimetype", StringComparison.OrdinalIgnoreCase))
      {
        mimetypeEntry = entry;
      }
      else if (mergedEntry is null && string.Equals(normalized, "mergedimage.png", StringComparison.OrdinalIgnoreCase))
      {
        mergedEntry = entry;
      }
      else if (thumbnailEntry is null && string.Equals(normalized, "Thumbnails/thumbnail.png", StringComparison.OrdinalIgnoreCase))
      {
        thumbnailEntry = entry;
      }
      else if (stackXmlEntry is null && string.Equals(normalized, "stack.xml", StringComparison.OrdinalIgnoreCase))
      {
        stackXmlEntry = entry;
      }
    }

    if (mimetypeEntry is null)
    {
      error = "The .ora archive is missing the required OpenRaster 'mimetype' entry.";
      return false;
    }

    using (var mimeBuffer = new MemoryStream())
    {
      if (!TryCopyBounded(mimetypeEntry, mimeBuffer, MaxMimetypeBytes, out error))
      {
        return false;
      }

      var mimeText = Encoding.ASCII.GetString(mimeBuffer.ToArray()).Trim();
      if (!string.Equals(mimeText, ExpectedMimeType, StringComparison.Ordinal))
      {
        error = $"Unexpected OpenRaster mimetype '{mimeText}'; expected '{ExpectedMimeType}'.";
        return false;
      }
    }

    primaryEntry = mergedEntry ?? thumbnailEntry;
    if (primaryEntry is null)
    {
      error = "The .ora archive contains neither 'mergedimage.png' nor 'Thumbnails/thumbnail.png'.";
      return false;
    }

    var (canvasWidth, canvasHeight) = TryReadCanvasDimensions(stackXmlEntry);
    inspection = new OraArchiveInspection(
        primaryEntry.FullName,
        canvasWidth,
        canvasHeight,
        archive.Entries.Count,
        totalBytes);
    return true;
  }

  private static (int? Width, int? Height) TryReadCanvasDimensions(ZipArchiveEntry? stackXmlEntry)
  {
    if (stackXmlEntry is null || stackXmlEntry.Length > MaxStackXmlBytes)
    {
      return (null, null);
    }

    using var buffer = new MemoryStream();
    if (!TryCopyBounded(stackXmlEntry, buffer, MaxStackXmlBytes, out _))
    {
      return (null, null);
    }

    try
    {
      buffer.Position = 0;
      var settings = new System.Xml.XmlReaderSettings
      {
        DtdProcessing = System.Xml.DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxStackXmlBytes,
      };
      using var reader = System.Xml.XmlReader.Create(buffer, settings);
      var document = XDocument.Load(reader, LoadOptions.None);
      var imageElement = document.Root;
      if (imageElement is null || !string.Equals(imageElement.Name.LocalName, "image", StringComparison.OrdinalIgnoreCase))
      {
        return (null, null);
      }

      var wAttr = imageElement.Attribute("w")?.Value;
      var hAttr = imageElement.Attribute("h")?.Value;
      if (int.TryParse(wAttr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var width)
          && int.TryParse(hAttr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var height)
          && width is > 0 and <= 262_144
          && height is > 0 and <= 262_144)
      {
        return (width, height);
      }
    }
    catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException or IOException)
    {
    }

    return (null, null);
  }

  internal static bool TryValidateEntryPath(string entryName, out string? error)
  {
    error = null;
    if (string.IsNullOrWhiteSpace(entryName))
    {
      error = "The .ora archive contains an entry with an empty path.";
      return false;
    }

    if (entryName.Contains('\0', StringComparison.Ordinal))
    {
      error = "The .ora archive contains an entry with an invalid null byte in its path.";
      return false;
    }

    var normalized = entryName.Replace('\\', '/');
    if (normalized.StartsWith('/') || normalized.Contains(':', StringComparison.Ordinal))
    {
      error = $"Rejected unsafe rooted entry path '{entryName}' in .ora archive.";
      return false;
    }

    foreach (var segment in normalized.Split('/'))
    {
      if (string.Equals(segment, "..", StringComparison.Ordinal))
      {
        error = $"Rejected unsafe zip-slip entry path '{entryName}' in .ora archive.";
        return false;
      }
    }

    return true;
  }

  private static bool PassesCompressionRatioGuard(ZipArchiveEntry entry, out string? error)
  {
    error = null;
    if (entry.Length < CompressionRatioCheckThresholdBytes)
    {
      return true;
    }

    if (entry.CompressedLength <= 0 || (double)entry.Length / entry.CompressedLength > MaxCompressionRatio)
    {
      error = $"Entry '{entry.FullName}' exceeds the maximum allowed ZIP compression ratio ({MaxCompressionRatio:0}:1).";
      return false;
    }

    return true;
  }

  private static bool TryCopyBounded(ZipArchiveEntry entry, Stream destination, long maxBytes, out string? error)
  {
    error = null;
    try
    {
      using var source = entry.Open();
      var buffer = new byte[81920];
      long total = 0;
      int read;
      while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
      {
        total += read;
        if (total > maxBytes)
        {
          error = $"Entry '{entry.FullName}' exceeded the uncompressed size guard ({maxBytes} bytes) while reading.";
          return false;
        }

        if (total >= CompressionRatioCheckThresholdBytes
            && entry.CompressedLength > 0
            && (double)total / entry.CompressedLength > MaxCompressionRatio)
        {
          error = $"Entry '{entry.FullName}' exceeded the compression ratio guard ({MaxCompressionRatio:0}:1) while reading.";
          return false;
        }

        destination.Write(buffer, 0, read);
      }

      return true;
    }
    catch (Exception ex) when (ex is InvalidDataException or IOException)
    {
      error = $"Could not extract entry '{entry.FullName}': {ex.Message}";
      return false;
    }
  }

  private static void DisposePair(ref ZipArchive? archive, ref FileStream? stream)
  {
    archive?.Dispose();
    archive = null;
    stream?.Dispose();
    stream = null;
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
