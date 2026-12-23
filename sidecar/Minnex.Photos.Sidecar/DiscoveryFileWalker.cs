using Minnex.Photos.Pipeline;
using Tjalve.Minnex.Storage.Folders;

namespace Minnex.Photos.Sidecar;

/// <param name="SkippedFolders">The folders the walk leaves out; Minnex's own folders (<see cref="MinnexFolders"/>) when null.</param>
/// <param name="RetryUnfinished">Whether unchanged files whose last import left a step blocked or failed are emitted again; false for incremental watched-folder scans.</param>
public sealed record DiscoveryWalkOptions(
    bool FollowSymlinks = true,
    bool IncludeHidden = false,
    IReadOnlyList<string>? SkippedFolders = null,
    bool RetryUnfinished = true);

public sealed record DiscoveryMediaFile(
    string FilePath,
    string RelativePath,
    long FileSize,
    DateTimeOffset FileModifiedDate,
    string FileFormat);

public sealed record DiscoveryWalkWarning(
    string WarningType,
    string Path,
    string Message);

public sealed record DiscoveryWalkEvent(
    DiscoveryMediaFile? File = null,
    DiscoveryWalkWarning? Warning = null);

public sealed class DiscoveryFileWalker
{
  private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
      ? StringComparer.OrdinalIgnoreCase
      : StringComparer.Ordinal;

  private readonly MediaFormatCatalog catalog;
  private readonly MetadataSidecarDetector sidecarDetector = new();

  public DiscoveryFileWalker(MediaFormatCatalog? catalog = null)
  {
    this.catalog = catalog ?? MediaFormatCatalog.CreateDefault();
  }

  /// <summary>How many folders hand out their files at once.</summary>
  public const int OpenFolders = 8;

  /// <summary>
  /// The files under <paramref name="sourceRoot"/> in a mixed order, the same on every walk of the same folders: the
  /// next folder is a random one of the shallowest found and not read yet (every year before any of its months), and the next file comes from a random place in one
  /// of <see cref="OpenFolders"/> open folders. The pipeline takes files in this order, so photos arrive from all over
  /// the years and places from the start, while each folder is still finished before many more are begun. Every folder
  /// is listed once, as a plain walk lists it.
  /// </summary>
  public IEnumerable<DiscoveryWalkEvent> Walk(
      string sourceRoot,
      DiscoveryWalkOptions? options = null,
      Func<bool>? cancellationRequested = null)
  {
    if (string.IsNullOrWhiteSpace(sourceRoot))
    {
      throw new ArgumentException("Source root must be non-empty.", nameof(sourceRoot));
    }

    var normalizedRoot = NormalizeRoot(sourceRoot);
    if (!Directory.Exists(normalizedRoot))
    {
      yield return WarningEvent("missing_source_folder", normalizedRoot, $"Source folder '{normalizedRoot}' was not found.");
      yield break;
    }

    var walkOptions = options ?? new DiscoveryWalkOptions();
    var skipped = walkOptions.SkippedFolders ?? MinnexFolders.Skipped;
    if (MinnexFolders.Holding(normalizedRoot, skipped) is { } minnexFolder)
    {
      yield return WarningEvent("minnex_folder", normalizedRoot, $"'{normalizedRoot}' is in Minnex's own folder '{minnexFolder}', which holds no photos to add. Choose the folders where your photos are.");
      yield break;
    }

    var cancelled = cancellationRequested ?? (() => false);
    var visitedDirectories = new HashSet<string>(PathComparer);
    var random = new Random(StableSeed(normalizedRoot));
    // Folders found and not read yet, by depth below the root.
    var unread = new SortedDictionary<int, List<string>> { [0] = new List<string> { normalizedRoot } };
    var open = new List<List<FileSystemInfo>>();
    var warnings = new List<DiscoveryWalkEvent>();
    while (unread.Count > 0 || open.Count > 0)
    {
      ThrowIfCancellationRequested(cancelled);
      while (open.Count < OpenFolders && unread.Count > 0)
      {
        var (depth, level) = unread.First();
        var at = random.Next(level.Count);
        var directory = level[at];
        level[at] = level[^1];
        level.RemoveAt(level.Count - 1);
        if (level.Count == 0)
        {
          unread.Remove(depth);
        }

        ThrowIfCancellationRequested(cancelled);
        var found = new List<string>();
        var files = ReadDirectory(directory, walkOptions, skipped, visitedDirectories, found, warnings);
        if (found.Count > 0)
        {
          if (!unread.TryGetValue(depth + 1, out var deeper))
          {
            unread[depth + 1] = deeper = new List<string>();
          }

          deeper.AddRange(found);
        }
        foreach (var warning in warnings)
        {
          yield return warning;
        }

        warnings.Clear();
        if (files.Count > 0)
        {
          open.Add(files);
        }
      }

      if (open.Count == 0)
      {
        continue;
      }

      var folderAt = random.Next(open.Count);
      var folder = open[folderAt];
      var fileAt = random.Next(folder.Count);
      var entry = folder[fileAt];
      folder[fileAt] = folder[^1];
      folder.RemoveAt(folder.Count - 1);
      if (folder.Count == 0)
      {
        open[folderAt] = open[^1];
        open.RemoveAt(open.Count - 1);
      }

      foreach (var fileEvent in ReadFile(normalizedRoot, entry))
      {
        yield return fileEvent;
      }
    }
  }

  /// <summary>
  /// Lists one folder: its files in name order (the walk picks among them at random), its folders added to
  /// <paramref name="unread"/>, and what could not be read added to <paramref name="warnings"/>.
  /// </summary>
  private List<FileSystemInfo> ReadDirectory(string directoryPath, DiscoveryWalkOptions options, IReadOnlyList<string> skipped, HashSet<string> visitedDirectories, List<string> unread, List<DiscoveryWalkEvent> warnings)
  {
    var files = new List<FileSystemInfo>();
    if (!visitedDirectories.Add(DirectoryIdentity(directoryPath)))
    {
      warnings.Add(WarningEvent("symlink_loop", directoryPath, $"Directory loop detected at '{directoryPath}'."));
      return files;
    }

    FileSystemInfo[] entries;
    try
    {
      entries = new DirectoryInfo(directoryPath)
          .EnumerateFileSystemInfos()
          .OrderBy(entry => entry.FullName, PathComparer)
          .ToArray();
    }
    catch (Exception ex) when (IsRecoverableFileSystemException(ex))
    {
      warnings.Add(WarningEvent("filesystem_access_failed", directoryPath, $"Could not read directory '{directoryPath}': {ex.Message}"));
      return files;
    }

    foreach (var entry in entries)
    {
      // Picasa's originals are read although the folder is hidden; companion-backed dot-prefixed media files
      // (such as macOS Photos / osxphotos exports) are also read unless marked OS-hidden or AppleDouble ._*.
      if (IsHidden(entry)
          && !options.IncludeHidden
          && !(IsDirectory(entry) && DiscoveryFolderRules.ReadAlthoughHidden(entry.Name))
          && !IsCompanionBackedDotMedia(entry))
      {
        continue;
      }

      if (IsSymlink(entry) && TryGetBrokenSymlinkWarning(entry, out var symlinkWarning))
      {
        warnings.Add(new DiscoveryWalkEvent(Warning: symlinkWarning));
        continue;
      }

      if (!IsDirectory(entry))
      {
        files.Add(entry);
        continue;
      }

      if (FileAttributeRules.IsSystemFolderName(entry.Name))
      {
        continue;
      }

      // A folder of previews holds no photo of its own, with hidden files shown or not.
      var parentFolderName = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
      if (DiscoveryFolderRules.IsPreviewStore(entry.Name)
          || DiscoveryFolderRules.IsPreviewStoreIn(parentFolderName, entry.Name))
      {
        continue;
      }

      // Minnex's own folders (other apps' data, previews, models) are never scanned for photos.
      if (skipped.Count > 0 && MinnexFolders.Holding(entry.FullName, skipped) is not null)
      {
        continue;
      }

      if (IsSymlink(entry))
      {
        if (!options.FollowSymlinks)
        {
          continue;
        }

        var targetKey = ResolveSymlinkIdentity(entry, out var warning);
        if (warning is not null)
        {
          warnings.Add(new DiscoveryWalkEvent(Warning: warning));
          continue;
        }

        if (!string.IsNullOrWhiteSpace(targetKey) && !visitedDirectories.Add(targetKey))
        {
          warnings.Add(WarningEvent("symlink_loop", entry.FullName, $"Directory symlink loop detected at '{entry.FullName}'."));
          continue;
        }
      }

      unread.Add(entry.FullName);
    }

    return files;
  }

  private bool IsCompanionBackedDotMedia(FileSystemInfo entry)
  {
    if (IsDirectory(entry)
        || !entry.Name.StartsWith('.')
        || entry.Name.StartsWith("._", StringComparison.Ordinal))
    {
      return false;
    }

    try
    {
      if (entry.Attributes.HasFlag(FileAttributes.Hidden))
      {
        return false;
      }
    }
    catch (Exception ex) when (IsRecoverableFileSystemException(ex))
    {
      return false;
    }

    MediaFormatClassification? classification;
    try
    {
      classification = catalog.Classify(entry.FullName);
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
    {
      return false;
    }

    return classification?.IsDiscoverableMedia == true && sidecarDetector.Detect(entry.FullName).Count > 0;
  }

  /// <summary>A seed from the folder's path, the same in every process (string hash codes are not).</summary>
  private static int StableSeed(string root)
  {
    var hash = 2166136261u;
    foreach (var character in OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root)
    {
      hash = (hash ^ character) * 16777619u;
    }

    return (int)(hash & 0x7fffffff);
  }

  private static bool TryGetBrokenSymlinkWarning(FileSystemInfo entry, out DiscoveryWalkWarning? warning)
  {
    try
    {
      var target = entry.ResolveLinkTarget(returnFinalTarget: true);
      if (target is null || !target.Exists)
      {
        warning = WarningRecord("broken_symlink", entry.FullName, $"Symlink '{entry.FullName}' points to a missing target.");
        return true;
      }

      warning = null;
      return false;
    }
    catch (Exception ex) when (IsRecoverableFileSystemException(ex))
    {
      warning = WarningRecord("broken_symlink", entry.FullName, $"Could not resolve symlink '{entry.FullName}': {ex.Message}");
      return true;
    }
  }

  private IEnumerable<DiscoveryWalkEvent> ReadFile(string sourceRoot, FileSystemInfo entry)
  {
    MediaFormatClassification? classification = null;
    DiscoveryWalkEvent? classificationWarning = null;
    try
    {
      classification = catalog.Classify(entry.FullName);
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
    {
      classificationWarning = WarningEvent("filesystem_entry_failed", entry.FullName, $"Could not classify file '{entry.FullName}': {ex.Message}");
    }

    if (classificationWarning is not null)
    {
      yield return classificationWarning;
      yield break;
    }

    if (classification?.IsDiscoverableMedia != true)
    {
      yield break;
    }

    DiscoveryWalkEvent? fileEvent = null;
    DiscoveryWalkEvent? metadataWarning = null;
    try
    {
      // The enumerated entry already carries the size and time the directory read returned.
      var fileInfo = entry as FileInfo ?? new FileInfo(entry.FullName);
      fileEvent = new DiscoveryWalkEvent(File: new DiscoveryMediaFile(
          fileInfo.FullName,
          Path.GetRelativePath(sourceRoot, fileInfo.FullName),
          fileInfo.Length,
          fileInfo.LastWriteTimeUtc,
          classification.FileFormat));
    }
    catch (Exception ex) when (IsRecoverableFileSystemException(ex))
    {
      metadataWarning = WarningEvent("file_metadata_failed", entry.FullName, $"Could not read metadata for file '{entry.FullName}': {ex.Message}");
    }

    if (metadataWarning is not null)
    {
      yield return metadataWarning;
    }
    else if (fileEvent is not null)
    {
      yield return fileEvent;
    }
  }

  private static string NormalizeRoot(string sourceRoot) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot));

  private static string DirectoryIdentity(string path) => NormalizeRoot(path);

  private static bool IsDirectory(FileSystemInfo entry)
  {
    try
    {
      return entry.Attributes.HasFlag(FileAttributes.Directory);
    }
    catch (Exception ex) when (IsRecoverableFileSystemException(ex))
    {
      return false;
    }
  }

  private static bool IsHidden(FileSystemInfo entry)
  {
    if (entry.Name.StartsWith(".", StringComparison.Ordinal))
    {
      return true;
    }

    try
    {
      return entry.Attributes.HasFlag(FileAttributes.Hidden);
    }
    catch (Exception ex) when (IsRecoverableFileSystemException(ex))
    {
      return false;
    }
  }

  private static bool IsSymlink(FileSystemInfo entry)
  {
    try
    {
      // Only symbolic links and junctions are links; cloud files and other reparse points are not.
      return entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null;
    }
    catch (Exception ex) when (IsRecoverableFileSystemException(ex))
    {
      return false;
    }
  }

  private static string? ResolveSymlinkIdentity(FileSystemInfo entry, out DiscoveryWalkWarning? warning)
  {
    try
    {
      var target = entry.ResolveLinkTarget(returnFinalTarget: true);
      if (target is null || !target.Exists)
      {
        warning = WarningRecord("broken_symlink", entry.FullName, $"Directory symlink '{entry.FullName}' points to a missing target.");
        return null;
      }

      warning = null;
      return DirectoryIdentity(target.FullName);
    }
    catch (Exception ex) when (IsRecoverableFileSystemException(ex))
    {
      warning = WarningRecord("broken_symlink", entry.FullName, $"Could not resolve directory symlink '{entry.FullName}': {ex.Message}");
      return null;
    }
  }

  private static void ThrowIfCancellationRequested(Func<bool> cancellationRequested)
  {
    if (cancellationRequested())
    {
      throw new OperationCanceledException("Discovery walk was cancelled.");
    }
  }

  private static bool IsRecoverableFileSystemException(Exception ex) =>
      ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException or NotSupportedException;

  private static DiscoveryWalkEvent WarningEvent(string warningType, string path, string message) =>
      new(Warning: WarningRecord(warningType, path, message));

  private static DiscoveryWalkWarning WarningRecord(string warningType, string path, string message) =>
      new(warningType, path, message);
}
