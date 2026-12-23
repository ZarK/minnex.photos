namespace Minnex.Photos.Sidecar;

/// <summary>
/// Staged tier files that a killed render left in the thumbnail cache. A render encodes each tier
/// to <c>{tier file}.{token}.staged</c> (a partial write to <c>.staged.tmp</c>) and then moves or
/// removes its own files; a turned thumbnail is staged the same way. A process that is killed during a render leaves them behind, and every
/// later render uses a new token, so only this sweep removes them.
/// </summary>
public static class ThumbnailStagedFiles
{
  private static readonly string[] Patterns = { "*.staged", "*.staged.tmp" };

  /// <summary>
  /// Deletes the staged tier files in the shard folders of <paramref name="cacheRoot"/> that were
  /// last written before <paramref name="writtenBeforeUtc"/>. A file that cannot be deleted stays,
  /// and a shard folder that cannot be read is skipped. Returns the number of deleted files.
  /// </summary>
  public static int DeleteStale(string cacheRoot, DateTime writtenBeforeUtc)
  {
    string[] shards;
    try
    {
      shards = Directory.GetDirectories(cacheRoot);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return 0;
    }

    try
    {
      // The turned thumbnails keep their own shard folders one level down.
      shards = shards.Concat(Directory.GetDirectories(Path.Combine(cacheRoot, TurnedThumbnails.Folder))).ToArray();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }

    var deleted = 0;
    foreach (var shard in shards)
    {
      try
      {
        foreach (var file in Patterns.SelectMany(pattern => Directory.EnumerateFiles(shard, pattern)))
        {
          try
          {
            if (File.GetLastWriteTimeUtc(file) < writtenBeforeUtc)
            {
              File.Delete(file);
              deleted++;
            }
          }
          catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
          {
          }
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    return deleted;
  }
}
