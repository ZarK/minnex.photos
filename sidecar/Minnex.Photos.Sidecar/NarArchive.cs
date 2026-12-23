using System.IO.Compression;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Summary of entries discovered inside a validated Nokia Lumia Living Image / Rich Capture <c>.nar</c> ZIP archive.
/// </summary>
public sealed record NarArchiveInspection(
    string PrimaryStillEntryName,
    string? MotionClipEntryName,
    IReadOnlyList<string> BracketStillEntryNames,
    IReadOnlyList<string> XmlMetadataEntryNames,
    int EntryCount,
    long TotalUncompressedBytes);

/// <summary>
/// Read-only reader and security validator for Nokia Lumia Living Image / Rich Capture <c>.nar</c> ZIP archives.
/// Enforces ZIP magic byte validation, zip-slip path rejection, entry count limits, and bounded uncompressed
/// byte limits so malformed or adversarial archives fail safely without OOM or disk exhaustion.
/// </summary>
public static class NarArchive
{
  public const int MaxEntryCount = 64;
  public const long MaxEntryUncompressedBytes = 128L * 1024 * 1024;
  public const long MaxTotalUncompressedBytes = 256L * 1024 * 1024;

  private static readonly string[] PreferredPrimaryNames = { "EV0.jpg", "Reference.jpg", "Normal.jpg" };
  private static readonly string[] XmlMetadataNames = { "context.xml", "content.xml", "richsettings.xml" };

  public static bool IsNarExtension(string? extensionOrPath) =>
      !string.IsNullOrWhiteSpace(extensionOrPath)
      && string.Equals(MediaFormatCatalog.NormalizeExtension(extensionOrPath), "nar", StringComparison.Ordinal);

  /// <summary>Returns whether the first bytes match the local file header signature (<c>PK\x03\x04</c>) of a non-empty ZIP archive.</summary>
  public static bool HasZipMagic(ReadOnlySpan<byte> head) =>
      head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04;

  /// <summary>Returns whether the first bytes match the JPEG SOI signature (<c>FF D8 FF</c>).</summary>
  public static bool HasJpegMagic(ReadOnlySpan<byte> head) =>
      head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF;

  /// <summary>Returns whether the first bytes match an ISO BMFF container (<c>ftyp</c> at offset 4).</summary>
  public static bool HasMp4Magic(ReadOnlySpan<byte> head) =>
      head.Length >= 8 && head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p';

  /// <summary>Validates and inspects a <c>.nar</c> archive read-only.</summary>
  public static bool TryInspect(string narPath, out NarArchiveInspection? inspection, out string? error)
  {
    inspection = null;
    if (!TryOpenValidated(narPath, out var stream, out var archive, out error))
    {
      return false;
    }

    using (archive)
    using (stream)
    {
      if (!TrySelectEntries(archive!, out inspection, out _, out _, out error))
      {
        return false;
      }

      return true;
    }
  }

  /// <summary>Extracts the primary still JPEG bytes from a <c>.nar</c> archive with bounded memory guards.</summary>
  public static bool TryExtractPrimaryStillBytes(string narPath, out byte[] jpegBytes, out string? error)
  {
    jpegBytes = Array.Empty<byte>();
    if (!TryOpenValidated(narPath, out var stream, out var archive, out error))
    {
      return false;
    }

    using (archive)
    using (stream)
    {
      if (!TrySelectEntries(archive!, out _, out var primaryEntry, out _, out error) || primaryEntry is null)
      {
        return false;
      }

      using var buffer = new MemoryStream();
      if (!TryCopyBounded(primaryEntry, buffer, MaxEntryUncompressedBytes, out error))
      {
        return false;
      }

      var bytes = buffer.ToArray();
      if (!HasJpegMagic(bytes))
      {
        error = $"Primary still entry '{primaryEntry.FullName}' in '{narPath}' does not contain a valid JPEG header.";
        return false;
      }

      jpegBytes = bytes;
      return true;
    }
  }

  /// <summary>Extracts the primary still JPEG from a <c>.nar</c> archive to <paramref name="outputPath"/> without modifying the archive.</summary>
  public static bool TryExtractPrimaryStillToFile(string narPath, string outputPath, out string? error)
  {
    if (!TryExtractPrimaryStillBytes(narPath, out var bytes, out error))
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

      File.WriteAllBytes(outputPath, bytes);
      return true;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      error = $"Could not write extracted .nar still to '{outputPath}': {ex.Message}";
      return false;
    }
  }

  /// <summary>Extracts the optional embedded Living Image <c>.mp4</c> clip to <paramref name="outputPath"/> when present.</summary>
  public static bool TryExtractMotionClipToFile(string narPath, string outputPath, out bool hasMotionClip, out string? error)
  {
    hasMotionClip = false;
    if (!TryOpenValidated(narPath, out var stream, out var archive, out error))
    {
      return false;
    }

    using (archive)
    using (stream)
    {
      if (!TrySelectEntries(archive!, out _, out _, out var motionEntry, out error))
      {
        return false;
      }

      if (motionEntry is null)
      {
        return true;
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
          if (!TryCopyBounded(motionEntry, target, MaxEntryUncompressedBytes, out error))
          {
            target.Dispose();
            TryDeleteFile(outputPath);
            return false;
          }
        }

        var head = new byte[12];
        int read;
        using (var check = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
          read = check.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }

        if (!HasMp4Magic(head.AsSpan(0, read)))
        {
          TryDeleteFile(outputPath);
          error = $"Motion clip entry '{motionEntry.FullName}' in '{narPath}' is not a valid MP4 container.";
          return false;
        }

        hasMotionClip = true;
        return true;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        TryDeleteFile(outputPath);
        error = $"Could not write extracted .nar motion clip to '{outputPath}': {ex.Message}";
        return false;
      }
    }
  }

  private static bool TryOpenValidated(string narPath, out FileStream? stream, out ZipArchive? archive, out string? error)
  {
    stream = null;
    archive = null;
    error = null;

    if (string.IsNullOrWhiteSpace(narPath) || !File.Exists(narPath))
    {
      error = "The .nar archive file does not exist.";
      return false;
    }

    try
    {
      stream = new FileStream(narPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 8192);
      if (stream.Length == 0)
      {
        error = "The .nar archive is empty.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      Span<byte> magic = stackalloc byte[4];
      var read = stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false);
      if (read < 4)
      {
        error = "The .nar archive is truncated and lacks a ZIP signature.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      if (magic[0] == 0x50 && magic[1] == 0x4B && magic[2] == 0x05 && magic[3] == 0x06)
      {
        error = "The .nar archive contains no entries.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      if (!HasZipMagic(magic))
      {
        error = "The .nar file does not start with a valid ZIP magic signature.";
        DisposePair(ref archive, ref stream);
        return false;
      }

      stream.Position = 0;
      archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
      return true;
    }
    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
    {
      error = $"Could not open .nar archive: {ex.Message}";
      DisposePair(ref archive, ref stream);
      return false;
    }
  }

  private static bool TrySelectEntries(
      ZipArchive archive,
      out NarArchiveInspection? inspection,
      out ZipArchiveEntry? primaryEntry,
      out ZipArchiveEntry? motionEntry,
      out string? error)
  {
    inspection = null;
    primaryEntry = null;
    motionEntry = null;
    error = null;

    if (archive.Entries.Count == 0)
    {
      error = "The .nar archive contains no entries.";
      return false;
    }

    if (archive.Entries.Count > MaxEntryCount)
    {
      error = $"The .nar archive exceeds the maximum entry limit ({archive.Entries.Count} > {MaxEntryCount}).";
      return false;
    }

    long totalBytes = 0;
    var jpegs = new List<ZipArchiveEntry>();
    var xmlNames = new List<string>();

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

      totalBytes += entry.Length;
      if (totalBytes > MaxTotalUncompressedBytes)
      {
        error = $"The .nar archive exceeds the maximum total uncompressed size ({MaxTotalUncompressedBytes} bytes).";
        return false;
      }

      // Skip directory entries.
      if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
      {
        continue;
      }

      var fileName = Path.GetFileName(entry.FullName.Replace('\\', '/'));
      var extension = Path.GetExtension(fileName);
      if (string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase)
          || string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase))
      {
        jpegs.Add(entry);
      }
      else if (motionEntry is null && string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase))
      {
        motionEntry = entry;
      }
      else if (XmlMetadataNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
      {
        xmlNames.Add(entry.FullName);
      }
    }

    if (jpegs.Count == 0)
    {
      error = "The .nar archive contains no still JPEG image.";
      return false;
    }

    ZipArchiveEntry? selectedPrimary = null;
    foreach (var preferred in PreferredPrimaryNames)
    {
      selectedPrimary = jpegs.FirstOrDefault(entry =>
          string.Equals(Path.GetFileName(entry.FullName.Replace('\\', '/')), preferred, StringComparison.OrdinalIgnoreCase));
      if (selectedPrimary is not null)
      {
        break;
      }
    }

    selectedPrimary ??= jpegs
        .OrderByDescending(entry => entry.Length)
        .ThenBy(entry => entry.FullName, StringComparer.OrdinalIgnoreCase)
        .First();

    primaryEntry = selectedPrimary;
    var brackets = jpegs
        .Where(entry => !ReferenceEquals(entry, selectedPrimary))
        .Select(entry => entry.FullName)
        .ToArray();

    inspection = new NarArchiveInspection(
        primaryEntry.FullName,
        motionEntry?.FullName,
        brackets,
        xmlNames,
        archive.Entries.Count,
        totalBytes);
    return true;
  }

  /// <summary>Rejects zip-slip traversal paths, rooted paths, drive prefixes, and null bytes.</summary>
  internal static bool TryValidateEntryPath(string entryName, out string? error)
  {
    error = null;
    if (string.IsNullOrWhiteSpace(entryName))
    {
      error = "The .nar archive contains an entry with an empty path.";
      return false;
    }

    if (entryName.Contains('\0', StringComparison.Ordinal))
    {
      error = "The .nar archive contains an entry with an invalid null byte in its path.";
      return false;
    }

    var normalized = entryName.Replace('\\', '/');
    if (normalized.StartsWith('/') || normalized.Contains(':', StringComparison.Ordinal))
    {
      error = $"Rejected unsafe rooted entry path '{entryName}' in .nar archive.";
      return false;
    }

    foreach (var segment in normalized.Split('/'))
    {
      if (string.Equals(segment, "..", StringComparison.Ordinal))
      {
        error = $"Rejected unsafe zip-slip entry path '{entryName}' in .nar archive.";
        return false;
      }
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
