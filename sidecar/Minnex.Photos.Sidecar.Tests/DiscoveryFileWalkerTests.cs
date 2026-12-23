using Minnex.Photos.Sidecar;

internal static class DiscoveryFileWalkerTests
{
  public static void Run()
  {
    WalksSupportedMediaWithoutReadingContent();
    SpreadsTheFirstFilesOverTheFolders();
    IncludesHiddenFilesOnlyWhenRequested();
    ReportsMissingFoldersAndCancellation();
    FollowsDirectorySymlinksWhenPlatformAllowsSymlinks();
    ReportsBrokenDirectorySymlinksWhenPlatformAllowsSymlinks();
    ReportsSymlinkLoopsWhenPlatformAllowsSymlinks();
  }

  /// <summary>The folders the walk reads or leaves out by name, on real photos of the test corpora.</summary>
  public static void RunStores(string repoRoot)
  {
    CompanionCorpus.Require(repoRoot);
    ReadsPicasaOriginalsAndLeavesOutPreviewStores(repoRoot);
  }

  /// <summary>
  /// Picasa's originals are read although the folder is hidden, in any letter case; every other hidden folder is left out
  /// unless hidden files are asked for, and a Lightroom preview folder always is.
  /// </summary>
  private static void ReadsPicasaOriginalsAndLeavesOutPreviewStores(string repoRoot)
  {
    using var root = CreateRoot();
    CompanionCorpus.PlantStores(repoRoot, root.Path);
    var walker = new DiscoveryFileWalker();

    var defaultFiles = walker.Walk(root.Path).Where(item => item.File is not null).Select(item => item.File!.RelativePath.Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
    var includeHiddenFiles = walker.Walk(root.Path, new DiscoveryWalkOptions(IncludeHidden: true)).Where(item => item.File is not null).Select(item => item.File!.RelativePath.Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    Require(defaultFiles.SequenceEqual(new[] { "Album/.picasaoriginals/a.jpg", "Other/.PicasaOriginals/c.jpg", "root.jpg" }, StringComparer.Ordinal),
        $"The walk reads Picasa's originals and leaves out the other hidden folder and the preview folders; got {string.Join(", ", defaultFiles)}.");
    Require(includeHiddenFiles.SequenceEqual(new[] { ".other/b.jpg", "Album/.picasaoriginals/a.jpg", "Other/.PicasaOriginals/c.jpg", "root.jpg" }, StringComparer.Ordinal),
        $"With hidden files the walk also reads the other hidden folder, and still no preview folder; got {string.Join(", ", includeHiddenFiles)}.");
  }

  private static void WalksSupportedMediaWithoutReadingContent()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, "IMG_0001.JPG"), "not actually a jpeg");
    Write(Path.Combine(root.Path, "notes.txt"), "not media");
    Write(Path.Combine(root.Path, "IMG_0001.xmp"), "sidecar");
    Write(Path.Combine(root.Path, "$RECYCLE.BIN", "system.jpg"), "skip");
    Write(Path.Combine(root.Path, "@eaDir", "photo.jpg", "SYNOPHOTO_THUMB_XL.jpg"), "skip");
    Write(Path.Combine(root.Path, "share", "#recycle", "deleted.jpg"), "skip");
    Write(Path.Combine(root.Path, "share", ".@__thumb", "thumb.jpg"), "skip");
    Write(Path.Combine(root.Path, "nested", "clip.MP4"), "not actually a video");
    var walker = new DiscoveryFileWalker();

    var events = walker.Walk(root.Path).ToArray();
    var files = events.Where(item => item.File is not null).Select(item => item.File!).ToArray();

    Require(files.Select(file => file.RelativePath.Replace('\\', '/')).Order(StringComparer.Ordinal).SequenceEqual(new[] { "IMG_0001.JPG", "nested/clip.MP4" }, StringComparer.Ordinal), "Walker should recurse and discover supported media only.");
    Require(walker.Walk(root.Path).Where(item => item.File is not null).Select(item => item.File!.RelativePath).SequenceEqual(files.Select(file => file.RelativePath), StringComparer.Ordinal), "Walking the same folders again gives the same order.");
    Require(files.Select(file => file.FileFormat).Order(StringComparer.Ordinal).SequenceEqual(new[] { "jpg", "mp4" }, StringComparer.Ordinal), "Walker should use MediaFormatCatalog extension normalization.");
    Require(events.All(item => item.Warning is null), "Unsupported files, sidecars, and platform system folders should not emit warnings.");
  }

  /// <summary>
  /// The first files come from many folders and from all over each one, not from the first folder in name order:
  /// photos then arrive from all over the years from the start.
  /// </summary>
  private static void SpreadsTheFirstFilesOverTheFolders()
  {
    using var root = CreateRoot();
    for (var year = 2000; year < 2020; year++)
    {
      for (var month = 1; month <= 12; month++)
      {
        for (var photo = 0; photo < 10; photo++)
        {
          Write(Path.Combine(root.Path, year.ToString(), month.ToString("00"), $"IMG_{photo:0000}.JPG"), "photo");
        }
      }
    }

    var first = new DiscoveryFileWalker().Walk(root.Path).Where(item => item.File is not null).Select(item => item.File!.RelativePath.Replace('\\', '/')).Take(200).ToArray();
    var years = first.Select(path => path[..4]).Distinct().Count();
    var lastInFolder = first.Count(path => path.EndsWith("IMG_0009.JPG", StringComparison.Ordinal));
    Require(years >= 8, $"The first 200 of 2,400 files come from many years, got {years}.");
    Require(lastInFolder > 0, "Files come from all over a folder, not only its first names.");
  }

  private static void IncludesHiddenFilesOnlyWhenRequested()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, ".hidden", "secret.jpg"), "hidden folder");
    Write(Path.Combine(root.Path, ".hidden-file.png"), "hidden file");
    Write(Path.Combine(root.Path, "visible.jpg"), "visible");
    var walker = new DiscoveryFileWalker();

    var defaultFiles = walker.Walk(root.Path).Where(item => item.File is not null).Select(item => item.File!.RelativePath.Replace('\\', '/')).ToArray();
    var includeHiddenFiles = walker.Walk(root.Path, new DiscoveryWalkOptions(IncludeHidden: true)).Where(item => item.File is not null).Select(item => item.File!.RelativePath.Replace('\\', '/')).ToArray();

    Require(defaultFiles.SequenceEqual(new[] { "visible.jpg" }, StringComparer.Ordinal), "Walker should skip dot-hidden files and folders by default.");
    Require(includeHiddenFiles.Order(StringComparer.Ordinal).SequenceEqual(new[] { ".hidden-file.png", ".hidden/secret.jpg", "visible.jpg" }, StringComparer.Ordinal), "includeHidden should include dot-hidden files and folders.");
  }

  private static void ReportsMissingFoldersAndCancellation()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, "photo.jpg"), "media");
    var walker = new DiscoveryFileWalker();

    var missing = walker.Walk(Path.Combine(root.Path, "missing")).Single();
    Require(missing.Warning?.WarningType == "missing_source_folder", "Walker should report missing source folders as warnings.");

    var cancelled = false;
    var exception = RequireThrows<OperationCanceledException>(() => walker.Walk(root.Path, cancellationRequested: () =>
    {
      if (cancelled)
      {
        return true;
      }

      cancelled = true;
      return false;
    }).ToArray(), "Walker should honor cancellation between directory reads.");
    Require(exception.Message.Contains("cancelled", StringComparison.OrdinalIgnoreCase), "Cancellation should surface a clear operation-cancelled exception.");
  }

  private static void FollowsDirectorySymlinksWhenPlatformAllowsSymlinks()
  {
    using var root = CreateRoot();
    using var target = CreateRoot();
    Write(Path.Combine(target.Path, "linked.jpg"), "media");
    var link = Path.Combine(root.Path, "linked");
    try
    {
      Directory.CreateSymbolicLink(link, target.Path);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
      return;
    }

    var files = new DiscoveryFileWalker()
        .Walk(root.Path)
        .Where(item => item.File is not null)
        .Select(item => item.File!.RelativePath.Replace('\\', '/'))
        .ToArray();

    Require(files.SequenceEqual(new[] { "linked/linked.jpg" }, StringComparer.Ordinal), "Walker should follow directory symlinks through the selected source path.");
  }

  private static void ReportsBrokenDirectorySymlinksWhenPlatformAllowsSymlinks()
  {
    using var root = CreateRoot();
    var broken = Path.Combine(root.Path, "broken");
    try
    {
      Directory.CreateSymbolicLink(broken, Path.Combine(root.Path, "missing-target"));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
      return;
    }

    var warnings = new DiscoveryFileWalker()
        .Walk(root.Path)
        .Where(item => item.Warning is not null)
        .Select(item => item.Warning!.WarningType)
        .ToArray();

    Require(warnings.Contains("broken_symlink", StringComparer.Ordinal), "Walker should warn and continue when a directory symlink target is missing.");
  }

  private static void ReportsSymlinkLoopsWhenPlatformAllowsSymlinks()
  {
    using var root = CreateRoot();
    var loop = Path.Combine(root.Path, "loop");
    try
    {
      Directory.CreateSymbolicLink(loop, root.Path);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
      return;
    }

    var warnings = new DiscoveryFileWalker()
        .Walk(root.Path)
        .Where(item => item.Warning is not null)
        .Select(item => item.Warning!.WarningType)
        .ToArray();

    Require(warnings.Contains("symlink_loop", StringComparer.Ordinal), "Walker should warn and stop when following a symlink would loop.");
  }

  private static TestRoot CreateRoot()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "discovery-walker-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    return new TestRoot(root);
  }

  private static void Write(string path, string content)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"Missing directory for {path}."));
    File.WriteAllText(path, content);
  }

  private static TException RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed record TestRoot(string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Path);
  }
}
