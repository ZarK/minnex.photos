using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What an export preview reads of its target folder, writing nothing there: source-folder overlap validation, the
/// files already in the target folder with the content the export writes, by the rule of the write stage, and the free
/// space of its drive.
/// </summary>
internal static class ExportTargetCheck
{
  /// <summary>The folder in the engine's temporary folder where a file is made to be compared, and deleted at once.</summary>
  public const string TemporaryFolderName = "minnex-export-preview";

  /// <summary>The photos planned again in one read while files are compared.</summary>
  private const int FilesPerRead = 500;

  /// <summary>Bound on chained symbolic links or junctions resolved along a path.</summary>
  private const int MaxLinkHops = 40;

  /// <summary>
  /// Refuses an export target folder that is any active library source folder on this host, lies inside one, or
  /// contains one (including through symbolic links or junctions). Checked before any planning or folder creation.
  /// </summary>
  public static void RequireOutsideSourceFolders(string databasePath, string targetFolder)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var active = SourceFolders.ListActive(connection);
    if (active.Count == 0)
    {
      return;
    }

    var locations = SourceFolders.ListLocations(connection, LibraryHost.Id);
    if (locations.Count == 0)
    {
      return;
    }

    var targets = PathCandidates(targetFolder);
    foreach (var folder in active)
    {
      if (!locations.TryGetValue(folder.Id, out var location) || string.IsNullOrWhiteSpace(location.RootPath))
      {
        continue;
      }

      var roots = PathCandidates(location.RootPath);
      foreach (var target in targets)
      {
        foreach (var root in roots)
        {
          if (IsAtOrBelow(target, root))
          {
            throw ExportRefusedException.Invalid("folder", "Export folder cannot be a library source folder or inside one. Choose a folder outside your library.");
          }

          if (IsAtOrBelow(root, target))
          {
            throw ExportRefusedException.Invalid("folder", "Export folder cannot contain a library source folder. Choose a folder outside your library.");
          }
        }
      }
    }
  }

  /// <summary>
  /// The files of the index whose name is taken in the target folder by a plain file that is byte for byte the file the
  /// export writes (the write stage keeps such a file). A file whose check cannot finish is not counted.
  /// </summary>
  public static List<int> SameFilesThere(
      ExportPreviewIndex index,
      string targetFolder,
      Func<IReadOnlyList<int>, CancellationToken, IReadOnlyDictionary<int, ExportFileRow>> plan,
      IExportFileWriter writer,
      LibraryIdentityQueries identity,
      ExportWriteOptions writeOptions,
      CancellationToken cancellationToken,
      DerivativeStore? derivatives = null)
  {
    var same = new List<int>();
    if (!Directory.Exists(targetFolder))
    {
      return same;
    }

    var taken = new List<int>();
    foreach (var folder in index.FoldersWithFiles())
    {
      HashSet<string> names;
      try
      {
        // Only a folder the write stage writes in: inside the target folder, with no link on the way.
        if (WriteExportStageExecutor.FolderOf(targetFolder, index.PathOf(folder), out var path) is not null || !Directory.Exists(path))
        {
          continue;
        }

        names = new HashSet<string>(Directory.EnumerateFiles(path).Select(file => Path.GetFileName(file)), StringComparer.FromComparison(HostPaths.Comparison));
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        continue;
      }

      taken.AddRange(index.FilesOf(folder).Where(file => names.Contains(index.NameOfFile(file))));
    }

    if (taken.Count == 0)
    {
      return same;
    }

    using var staging = StagingFolder.Start(Path.Combine(Path.GetTempPath(), TemporaryFolderName));
    foreach (var chunk in taken.Chunk(FilesPerRead))
    {
      var rows = plan(chunk, cancellationToken);
      foreach (var file in chunk)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (rows.TryGetValue(file, out var row)
            && (index.IsSidecar(file)
                ? IsSameSidecar(row, targetFolder, staging.Path, writer, writeOptions, cancellationToken)
                : IsSame(row, targetFolder, staging.Path, writer, identity, derivatives, writeOptions, cancellationToken)))
        {
          same.Add(file);
        }
      }
    }

    return same;
  }

  /// <summary>
  /// The drive of the nearest folder at or above the target folder that exists, as its name without the closing
  /// separator, and its free bytes; both null when no drive is found or it cannot be read.
  /// </summary>
  public static (string? Drive, long? Free) Space(string targetFolder)
  {
    try
    {
      string? existing = Path.GetFullPath(targetFolder);
      while (existing is not null && !Directory.Exists(existing))
      {
        existing = Path.GetDirectoryName(existing);
      }

      if (existing is null)
      {
        return (null, null);
      }

      DriveInfo? best = null;
      var bestLength = -1;
      foreach (var drive in DriveInfo.GetDrives())
      {
        var root = drive.Name;
        if (root.Length > bestLength && IsAtOrBelow(existing, root))
        {
          best = drive;
          bestLength = root.Length;
        }
      }

      if (best is null)
      {
        return (null, null);
      }

      var name = best.Name.Length > 1 ? best.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : best.Name;
      return (name, best.AvailableFreeSpace);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
    {
      return (null, null);
    }
  }

  internal static bool IsAtOrBelow(string folder, string root)
  {
    var trimmedRoot = TrimPath(root);
    var trimmedFolder = TrimPath(folder);
    if (string.Equals(trimmedFolder, trimmedRoot, HostPaths.Comparison))
    {
      return true;
    }

    var withSeparator = Path.EndsInDirectorySeparator(trimmedRoot) ? trimmedRoot : trimmedRoot + Path.DirectorySeparatorChar;
    return trimmedFolder.StartsWith(withSeparator, HostPaths.Comparison);
  }

  private static IReadOnlyList<string> PathCandidates(string path)
  {
    var normalized = NormalizePath(path);
    var resolved = ResolveLinks(normalized);
    return string.Equals(normalized, resolved, HostPaths.Comparison)
        ? new[] { normalized }
        : new[] { normalized, resolved };
  }

  private static string NormalizePath(string path)
  {
    var cleaned = StripDevicePrefix(path);
    return TrimPath(Path.GetFullPath(cleaned));
  }

  private static string StripDevicePrefix(string path)
  {
    if (OperatingSystem.IsWindows())
    {
      if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
      {
        return @"\\" + path[8..];
      }

      if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\??\", StringComparison.Ordinal))
      {
        return path[4..];
      }
    }

    return path;
  }

  private static string TrimPath(string path) =>
      path.Length > 1 ? Path.TrimEndingDirectorySeparator(path) : path;

  /// <summary>
  /// Resolves symbolic links and junctions along existing path segments (bounded by <see cref="MaxLinkHops"/>) while
  /// preserving trailing segments that do not yet exist on disk.
  /// </summary>
  private static string ResolveLinks(string normalized)
  {
    var current = normalized;
    for (var hop = 0; hop < MaxLinkHops; hop++)
    {
      var root = Path.GetPathRoot(current);
      if (string.IsNullOrEmpty(root))
      {
        return current;
      }

      var remainder = current[root.Length..];
      var segments = remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
      var built = root;
      var changed = false;

      for (var i = 0; i < segments.Length; i++)
      {
        built = Path.Combine(built, segments[i]);
        try
        {
          FileSystemInfo? linkInfo = null;
          var directory = new DirectoryInfo(built);
          if (directory.LinkTarget is not null)
          {
            linkInfo = directory;
          }
          else
          {
            var file = new FileInfo(built);
            if (file.LinkTarget is not null)
            {
              linkInfo = file;
            }
            else if (!directory.Exists && !file.Exists)
            {
              return current;
            }
          }

          if (linkInfo is null)
          {
            continue;
          }

          string targetPath;
          try
          {
            var resolved = linkInfo.ResolveLinkTarget(returnFinalTarget: true);
            targetPath = resolved is not null
                ? resolved.FullName
                : Path.GetFullPath(StripDevicePrefix(linkInfo.LinkTarget!), Path.GetDirectoryName(built) ?? root);
          }
          catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
          {
            targetPath = Path.GetFullPath(StripDevicePrefix(linkInfo.LinkTarget!), Path.GetDirectoryName(built) ?? root);
          }

          targetPath = NormalizePath(targetPath);
          var tail = i + 1 < segments.Length ? Path.Combine(segments[(i + 1)..]) : string.Empty;
          current = NormalizePath(tail.Length > 0 ? Path.Combine(targetPath, tail) : targetPath);
          changed = true;
          break;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
          return current;
        }
      }

      if (!changed)
      {
        return current;
      }
    }

    return current;
  }

  /// <summary>
  /// Makes the file the export writes in the folder of this check (the copy of the source and what the writer does to
  /// it), compares it with the file in the target folder, and deletes it, also on an error or a cancel. A copy or a
  /// comparison that fails on the disk gives false: the file is not counted. A staged file that cannot be deleted now
  /// is deleted with the folder of the check (<see cref="StagingFolder"/>).
  /// </summary>
  private static bool IsSame(ExportFileRow row, string targetFolder, string temporary, IExportFileWriter writer, LibraryIdentityQueries identity, DerivativeStore? derivatives, ExportWriteOptions writeOptions, CancellationToken cancellationToken)
  {
    if (WriteExportStageExecutor.PlaceOf(targetFolder, row.RelativeFolder, row.FileName, out _, out var target) is not null)
    {
      return false;
    }

    var there = new FileInfo(target);
    if (!there.Exists || there.LinkTarget is not null)
    {
      return false;
    }

    string sourcePath;
    if (row.DerivativeId is not null)
    {
      if (derivatives is null)
      {
        return false;
      }

      var (found, filePath, exists) = derivatives.FindExportFile(row.DerivativeId);
      if (!found || !exists || filePath is null)
      {
        return false;
      }

      sourcePath = filePath;
    }
    else
    {
      var source = identity.FindFileCopyFile(row.FileCopyId!);
      if (source.Error is not null || source.FilePath is null || !File.Exists(source.FilePath))
      {
        return false;
      }

      sourcePath = source.FilePath;
    }

    var made = Path.Combine(temporary, $"{Guid.NewGuid():N}.staged");
    try
    {
      File.Copy(sourcePath, made);
      return writer.AfterCopy(made, row, writeOptions, cancellationToken) is null && WriteExportStageExecutor.SameBytes(made, target, cancellationToken);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return false;
    }
    finally
    {
      try
      {
        File.Delete(made);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        // Held open by another program: deleted with the folder of this check, or by the next check.
      }
    }
  }

  /// <summary>
  /// Makes the sidecar the export writes beside the file of this row in the folder of this check, compares it with the
  /// sidecar in the target folder, and deletes it, as <see cref="IsSame"/> does for a file. A writer that makes no
  /// sidecar gives false.
  /// </summary>
  private static bool IsSameSidecar(ExportFileRow row, string targetFolder, string temporary, IExportFileWriter writer, ExportWriteOptions writeOptions, CancellationToken cancellationToken)
  {
    if (WriteExportStageExecutor.PlaceOf(targetFolder, row.RelativeFolder, row.SidecarName, out _, out var target) is not null)
    {
      return false;
    }

    var there = new FileInfo(target);
    if (!there.Exists || there.LinkTarget is not null)
    {
      return false;
    }

    var made = Path.Combine(temporary, $"{Guid.NewGuid():N}{ExportFileRow.SidecarExtension}.staged");
    try
    {
      return writer.WriteSidecar(made, row, writeOptions, cancellationToken) is null && File.Exists(made) && WriteExportStageExecutor.SameBytes(made, target, cancellationToken);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return false;
    }
    finally
    {
      try
      {
        File.Delete(made);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        // Held open by another program: deleted with the folder of this check, or by the next check.
      }
    }
  }

  /// <summary>
  /// The folder of one check in the temporary folder, with a file held open while the check runs. When the check ends,
  /// the folder is deleted with every file in it; a folder that cannot be deleted then, and a folder or staged file
  /// another check left, is deleted when the next check starts, once no check holds it.
  /// </summary>
  private sealed class StagingFolder : IDisposable
  {
    private const string HeldName = "check.lock";

    private readonly FileStream held;

    private StagingFolder(string path, FileStream held)
    {
      Path = path;
      this.held = held;
    }

    public string Path { get; }

    public static StagingFolder Start(string temporary)
    {
      Directory.CreateDirectory(temporary);
      DeleteEnded(temporary);
      for (var attempt = 1; ; attempt++)
      {
        var path = System.IO.Path.Combine(temporary, Guid.NewGuid().ToString("N"));
        try
        {
          Directory.CreateDirectory(path);
          return new StagingFolder(path, new FileStream(System.IO.Path.Combine(path, HeldName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
        }
        catch (DirectoryNotFoundException) when (attempt < 3)
        {
          // Another check deleted the new folder before its file was held: make another.
        }
      }
    }

    public void Dispose()
    {
      held.Dispose();
      TryDelete(Path);
    }

    /// <summary>Deletes the staged files and the folders of checks that ended; a folder whose file is held is in use.</summary>
    private static void DeleteEnded(string temporary)
    {
      try
      {
        foreach (var file in Directory.EnumerateFiles(temporary, "*.staged"))
        {
          try
          {
            File.Delete(file);
          }
          catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
          {
          }
        }

        foreach (var folder in Directory.EnumerateDirectories(temporary))
        {
          if (Ended(folder))
          {
            TryDelete(folder);
          }
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    private static bool Ended(string folder)
    {
      try
      {
        using (new FileStream(System.IO.Path.Combine(folder, HeldName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        return true;
      }
      catch (FileNotFoundException)
      {
        return true;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        return false;
      }
    }

    private static void TryDelete(string folder)
    {
      try
      {
        Directory.Delete(folder, recursive: true);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }
  }
}
