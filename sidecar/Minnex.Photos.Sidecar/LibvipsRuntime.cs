using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Process-wide libvips configuration and the one way decode code opens a
/// source image. Every item is decoded once, so the operation cache is
/// disabled: it would only keep loader handles on source files and decode
/// workspaces open, and concurrent lanes must never adjust it per item.
/// </summary>
internal static class LibvipsRuntime
{
  /// <summary>
  /// Win32 MAX_PATH counts the terminating null, so a full path of this many
  /// characters no longer opens through the libvips file loaders on Windows.
  /// </summary>
  internal const int WindowsMaxPathLength = 260;

  static LibvipsRuntime()
  {
    NetVips.NetVips.Concurrency = 1;
    Cache.Max = 0;
    Cache.MaxFiles = 0;
    Cache.MaxMem = 0;
  }

  /// <summary>Applies the process-wide configuration before first use.</summary>
  internal static void EnsureConfigured()
  {
  }

  /// <summary>
  /// Opens <paramref name="path"/> lazily. On Windows a full path of
  /// <see cref="WindowsMaxPathLength"/> characters or more is read through a
  /// .NET file stream, which supports long paths; the stream closes with the image.
  /// </summary>
  internal static Image Open(
          string path,
          Enums.Access access,
          Enums.FailOn? failOn = null,
          bool revalidate = false,
          VOption? kwargs = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    if (!RequiresStream(path))
    {
      return Image.NewFromFile(path, access: access, failOn: failOn, revalidate: revalidate, kwargs: kwargs);
    }

    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    try
    {
      var image = Image.NewFromStream(stream, access: access, failOn: failOn, kwargs: kwargs);
      image.OnPostClose += stream.Dispose;
      return image;
    }
    catch
    {
      stream.Dispose();
      throw;
    }
  }

  /// <summary>
  /// Opens <paramref name="path"/> at about <paramref name="edge"/> pixels on its longest side, never larger: the loader
  /// decodes at a fraction of the size where the format allows (shrink-on-load), so a large original is never decoded
  /// whole for a small picture. The picture is not turned by its orientation: the caller turns it.
  /// </summary>
  internal static Image OpenShrunk(string path, int edge, Enums.FailOn? failOn = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    if (!RequiresStream(path))
    {
      return Image.Thumbnail(path, edge, height: edge, size: Enums.Size.Down, noRotate: true, failOn: failOn);
    }

    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    try
    {
      var image = Image.ThumbnailStream(stream, edge, height: edge, size: Enums.Size.Down, noRotate: true, failOn: failOn);
      image.OnPostClose += stream.Dispose;
      return image;
    }
    catch
    {
      stream.Dispose();
      throw;
    }
  }

  internal static bool RequiresStream(string path) =>
          OperatingSystem.IsWindows() && Path.GetFullPath(path).Length >= WindowsMaxPathLength;
}
