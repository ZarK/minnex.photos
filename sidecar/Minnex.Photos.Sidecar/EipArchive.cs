using System.IO.Compression;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Summary of entries discovered inside a validated Capture One Enhanced Image Package (<c>.eip</c>) ZIP archive.
/// </summary>
public sealed record EipArchiveInspection(
    string PrimaryRawEntryName,
    string PrimaryRawFormat,
    IReadOnlyList<string> SettingsEntryNames,
    int EntryCount,
    long TotalUncompressedBytes);

/// <summary>
/// Read-only reader and security validator for Capture One Enhanced Image Package (<c>.eip</c>) ZIP archives.
/// Safely extracts the inner camera RAW entry (e.g. <c>.iiq</c>, <c>.dng</c>, <c>.cr2</c>) using strict ZIP magic,
/// zip-slip path, entry count, compression-ratio, and uncompressed byte guards so malformed or adversarial
/// archives fail cleanly without OOM or disk exhaustion.
/// </summary>
public static class EipArchive
{
  public const int MaxEntryCount = 64;
  public const long MaxEntryUncompressedBytes = 256L * 1024 * 1024;
  public const long MaxTotalUncompressedBytes = 384L * 1024 * 1024;
  public const double MaxCompressionRatio = 100.0;
  private const long CompressionRatioCheckThresholdBytes = 1L * 1024 * 1024;

  /// <summary>Allowlisted inner RAW extensions that a valid Capture One <c>.eip</c> package may carry.</summary>
  internal static readonly HashSet<string> SupportedInnerRawExtensions = new(StringComparer.Ordinal)
  {
    "3fr", "ari", "arw", "cr2", "cr3", "craw", "crm", "crw", "cs1", "dcr", "dng", "erf", "fff",
    "iiq", "kdc", "mdc", "mef", "mos", "mrw", "nef", "nrw", "orf", "ori", "pef", "raf", "raw",
    "rw2", "rwl", "sr2", "sraw", "srf", "srw", "sti", "x3f",
  };

  private static readonly HashSet<string> SettingsExtensions = new(StringComparer.Ordinal)
  {
    "cos", "lcc", "icc", "icm", "xmp", "mask",
  };

  public static bool IsEipExtension(string? extensionOrPath) =>
      !string.IsNullOrWhiteSpace(extensionOrPath)
      && string.Equals(MediaFormatCatalog.NormalizeExtension(extensionOrPath), "eip", StringComparison.Ordinal);

  /// <summary>Returns whether the first bytes match the local file header signature (<c>PK\x03\x04</c>) of a non-empty ZIP archive.</summary>
  public static bool HasZipMagic(ReadOnlySpan<byte> head) =>
      head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04;

  /// <summary>Validates and inspects a <c>.eip</c> archive read-only.</summary>
  public static bool TryInspect(string eipPath, out EipArchiveInspection? inspection, out string? error)
  {
    inspection = null;
    if (!TryOpenValidated(eipPath, out var stream, out var archive, out error))
    {
      return false;
    }

    using (archive)
    using (stream)
    {
      return TrySelectEntries(archive!, out inspection, out _, out error);
    }
  }

  /// <summary>
  /// Streams the primary inner RAW file out of <paramref name="eipPath"/> into <paramref name="destinationDirectory"/>
  /// using a safe allowlisted filename (<c>inner.&lt;ext&gt;</c>) without ever using archive paths on disk.
  /// </summary>
  public static bool TryExtractPrimaryRawToDirectory(
      string eipPath,
      string destinationDirectory,
      out string? extractedPath,
      out string? innerFormat,
      out string? error)
  {
    extractedPath = null;
    innerFormat = null;
    if (!TryOpenValidated(eipPath, out var stream, out var archive, out error))
    {
      return false;
    }

    using (archive)
    using (stream)
    {
      if (!TrySelectEntries(archive!, out var inspection, out var primaryEntry, out error)
          || inspection is null
          || primaryEntry is null)
      {
        return false;
      }

      var targetPath = Path.Combine(destinationDirectory, $"inner.{inspection.PrimaryRawFormat}");
      try
      {
        Directory.CreateDirectory(destinationDirectory);
        using (var target = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
          if (!TryCopyBounded(primaryEntry, target, MaxEntryUncompressedBytes, out error))
          {
            target.Dispose();
            TryDeleteFile(targetPath);
            return false;
          }
        }

        if (new FileInfo(targetPath).Length == 0)
        {
          TryDeleteFile(targetPath);
          error = $"Primary RAW entry '{primaryEntry.FullName}' in '{eipPath}' is empty.";
          return false;
        }

        extractedPath = targetPath;
        innerFormat = inspection.PrimaryRawFormat;
        return true;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        TryDeleteFile(targetPath);
        error = $"Could not write extracted .eip RAW payload to '{targetPath}': {ex.Message}";
        return false;
      }
    }
  }

  private static bool TryOpenValidated(string eipPath, out FileStream? stream, out ZipArchive? archive, out string? error)
  {
    stream = null;
    archive = null;
    error = null;

    if (string.IsNullOrWhiteSpace(eipPath) || !File.Exists(eipPath))
    {
      error = "The .eip archive file does not exist.";
      return false;
    }

    try
    {
      stream = new FileStream(eipPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 8192);
      if (stream.Length == 0)
      {
        error = "The .eip archive is empty.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      Span<byte> magic = stackalloc byte[4];
      var read = stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false);
      if (read < 4)
      {
        error = "The .eip archive is truncated and lacks a ZIP signature.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      if (magic[0] == 0x50 && magic[1] == 0x4B && magic[2] == 0x05 && magic[3] == 0x06)
      {
        error = "The .eip archive contains no entries.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      if (!HasZipMagic(magic))
      {
        error = "The .eip file does not start with a valid ZIP magic signature.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      stream.Position = 0;
      archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
      return true;
    }
    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
    {
      error = $"Could not open .eip archive: {ex.Message}";
      DisposePair(ref archive, ref stream);
      return false;
    }
  }

  private static bool TrySelectEntries(
      ZipArchive archive,
      out EipArchiveInspection? inspection,
      out ZipArchiveEntry? primaryEntry,
      out string? error)
  {
    inspection = null;
    primaryEntry = null;
    error = null;

    if (archive.Entries.Count == 0)
    {
      error = "The .eip archive contains no entries.";
      return false;
    }

    if (archive.Entries.Count > MaxEntryCount)
    {
      error = $"The .eip archive exceeds the maximum entry limit ({archive.Entries.Count} > {MaxEntryCount}).";
      return false;
    }

    long totalBytes = 0;
    var raws = new List<(ZipArchiveEntry Entry, string Format)>();
    var settings = new List<string>();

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
        error = $"The .eip archive exceeds the maximum total uncompressed size ({MaxTotalUncompressedBytes} bytes).";
        return false;
      }

      if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
      {
        continue;
      }

      var fileName = Path.GetFileName(entry.FullName.Replace('\\', '/'));
      var ext = MediaFormatCatalog.NormalizeExtension(fileName);
      if (SupportedInnerRawExtensions.Contains(ext))
      {
        raws.Add((entry, ext));
      }
      else if (SettingsExtensions.Contains(ext))
      {
        settings.Add(entry.FullName);
      }
    }

    if (raws.Count == 0)
    {
      error = "The .eip archive contains no supported camera RAW entry.";
      return false;
    }

    var selected = raws
        .OrderByDescending(item => item.Entry.Length)
        .ThenBy(item => item.Entry.FullName, StringComparer.OrdinalIgnoreCase)
        .First();

    primaryEntry = selected.Entry;
    inspection = new EipArchiveInspection(
        selected.Entry.FullName,
        selected.Format,
        settings,
        archive.Entries.Count,
        totalBytes);
    return true;
  }

  internal static bool TryValidateEntryPath(string entryName, out string? error)
  {
    error = null;
    if (string.IsNullOrWhiteSpace(entryName))
    {
      error = "The .eip archive contains an entry with an empty path.";
      return false;
    }

    if (entryName.Contains('\0', StringComparison.Ordinal))
    {
      error = "The .eip archive contains an entry with an invalid null byte in its path.";
      return false;
    }

    var normalized = entryName.Replace('\\', '/');
    if (normalized.StartsWith('/') || normalized.Contains(':', StringComparison.Ordinal))
    {
      error = $"Rejected unsafe rooted entry path '{entryName}' in .eip archive.";
      return false;
    }

    foreach (var segment in normalized.Split('/'))
    {
      if (string.Equals(segment, "..", StringComparison.Ordinal))
      {
        error = $"Rejected unsafe zip-slip entry path '{entryName}' in .eip archive.";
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
