namespace Minnex.Photos.Sidecar;

/// <summary>
/// The previews of a library: the "thumbnails" folder in its files folder (<see cref="LibraryFiles"/>), which is the
/// library's part of the OS cache folder, or the library folder when the user keeps the previews there.
/// </summary>
public static class ThumbnailCacheRoot
{
  /// <summary>The name of the previews folder in a files folder.</summary>
  public const string FolderName = "thumbnails";

  public static string Resolve(string databasePath) => Path.Combine(LibraryFiles.Folder(databasePath), FolderName);

  /// <summary>True when <paramref name="path"/> (and any final symlink target) names a file inside <paramref name="cacheRoot"/>.</summary>
  public static bool Contains(string cacheRoot, string path)
  {
    try
    {
      var root = Path.TrimEndingDirectorySeparator(HostPaths.CanonicalFullPath(cacheRoot));
      var prefix = root + Path.DirectorySeparatorChar;
      var canonical = HostPaths.CanonicalFullPath(path);
      if (!canonical.StartsWith(prefix, HostPaths.Comparison))
      {
        return false;
      }

      // Guard against symlinks or directory junctions inside the cache root escaping outside cacheRoot.
      if (TryResolveFinalTarget(canonical) is { } resolvedTarget)
      {
        var resolvedRoot = TryResolveFinalTarget(root) ?? root;
        var resolvedPrefix = Path.TrimEndingDirectorySeparator(HostPaths.CanonicalFullPath(resolvedRoot)) + Path.DirectorySeparatorChar;
        return HostPaths.CanonicalFullPath(resolvedTarget).StartsWith(resolvedPrefix, HostPaths.Comparison);
      }

      return true;
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }

  private static string? TryResolveFinalTarget(string fullPath)
  {
    if (File.Exists(fullPath))
    {
      return File.ResolveLinkTarget(fullPath, returnFinalTarget: true)?.FullName;
    }

    if (Directory.Exists(fullPath))
    {
      return Directory.ResolveLinkTarget(fullPath, returnFinalTarget: true)?.FullName;
    }

    var parent = Path.GetDirectoryName(fullPath);
    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
    {
      if (Directory.ResolveLinkTarget(parent, returnFinalTarget: true) is { } resolvedParent)
      {
        return Path.Combine(resolvedParent.FullName, Path.GetFileName(fullPath));
      }
    }

    return null;
  }
}

public sealed class ThumbnailCacheSummary
{
  public ThumbnailCacheSummary(
          IReadOnlyList<ThumbnailCacheTierSummary> tiers,
          IReadOnlyList<ThumbnailCacheJobSummary> jobs,
          long totalBytes,
          int totalFiles)
  {
    Tiers = tiers;
    Jobs = jobs;
    TotalBytes = totalBytes;
    TotalFiles = totalFiles;
  }

  public IReadOnlyList<ThumbnailCacheTierSummary> Tiers { get; }
  public IReadOnlyList<ThumbnailCacheJobSummary> Jobs { get; }
  public long TotalBytes { get; }
  public int TotalFiles { get; }
}

public sealed record ThumbnailCacheTierSummary(string SizeTier, long ByteSize, int FileCount);

public sealed record ThumbnailCacheJobSummary(string JobId, long ByteSize, int FileCount);
