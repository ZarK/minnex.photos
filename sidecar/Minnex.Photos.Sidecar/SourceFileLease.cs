namespace Minnex.Photos.Sidecar;

/// <summary>
/// Holds a read handle on a source file while a stage reads it. The handle allows other readers but
/// denies writers where the platform enforces sharing, so every read of the stage (content hashing,
/// or a decode through libvips and the decode tools) sees the same bytes. <see cref="SourceMetadataStillMatches"/>
/// detects a size or modification-time change where sharing is not enforced.
/// </summary>
internal sealed class SourceFileLease : IDisposable
{
  private readonly FileStream sourceGuard;

  private SourceFileLease(FileStream sourceGuard, long sourceLength, DateTime sourceLastWriteUtc)
  {
    this.sourceGuard = sourceGuard;
    SourceLength = sourceLength;
    SourceLastWriteUtc = sourceLastWriteUtc;
  }

  /// <summary>The source length when the lease was acquired.</summary>
  public long SourceLength { get; }

  /// <summary>The source modification time (UTC) when the lease was acquired.</summary>
  public DateTime SourceLastWriteUtc { get; }

  public static SourceFileLease Acquire(string path)
  {
    if (string.IsNullOrWhiteSpace(path))
    {
      throw new ArgumentException("Source path must be non-empty.", nameof(path));
    }

    var guard = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1,
            FileOptions.None);
    try
    {
      return new SourceFileLease(guard, guard.Length, File.GetLastWriteTimeUtc(path));
    }
    catch
    {
      guard.Dispose();
      throw;
    }
  }

  public bool SourceMetadataStillMatches()
  {
    try
    {
      return sourceGuard.Length == SourceLength
              && File.GetLastWriteTimeUtc(sourceGuard.Name) == SourceLastWriteUtc;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }

  public void Dispose() => sourceGuard.Dispose();
}
