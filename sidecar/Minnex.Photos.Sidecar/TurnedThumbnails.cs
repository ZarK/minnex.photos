namespace Minnex.Photos.Sidecar;

/// <summary>
/// The thumbnail of a photo the user turned, turned once and kept next to the thumbnails it comes from, so a
/// picture asked for again is a file served with its tag, not a decode and an encode. A file is named by the
/// thumbnail's content hash and the quarter turns, so a thumbnail made again or a photo turned again is a new file.
/// </summary>
internal static class TurnedThumbnails
{
  /// <summary>The folder of the turned files in the thumbnail cache.</summary>
  public const string Folder = "turned";

  /// <summary>The cache file path of a turned thumbnail for a given content hash and quarter turns.</summary>
  public static string PathFor(string cacheRoot, string contentSha256, bool webp, int quarterTurns)
  {
    var directory = Path.Combine(cacheRoot, Folder, contentSha256[..Math.Min(2, contentSha256.Length)]);
    return Path.Combine(directory, $"{contentSha256}-{quarterTurns}.{(webp ? "webp" : "jpg")}");
  }

  /// <summary>
  /// The turned file of a thumbnail, made when it is not there yet. Null when the thumbnail has no content hash to
  /// name the file by.
  /// </summary>
  public static string? Ensure(string cacheRoot, string thumbnailPath, string? contentSha256, bool webp, int quarterTurns)
  {
    if (string.IsNullOrEmpty(contentSha256))
    {
      return null;
    }

    var path = PathFor(cacheRoot, contentSha256, webp, quarterTurns);
    if (File.Exists(path))
    {
      return path;
    }

    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var bytes = Turn(thumbnailPath, webp, quarterTurns);
    // Written under another name and moved into place, so a request never reads half a file.
    var staged = $"{path}.{Guid.NewGuid():N}.staged";
    File.WriteAllBytes(staged, bytes);
    File.Move(staged, path, overwrite: true);
    return path;
  }

  /// <summary>
  /// The bytes of a thumbnail turned by quarter turns. A turn reads the picture in another order than it is stored,
  /// so the thumbnail is opened for reading in any order: read once from top to bottom, every thumbnail taller than
  /// the decoder's window of lines fails.
  /// </summary>
  public static byte[] Turn(string thumbnailPath, bool webp, int quarterTurns)
  {
    using var source = NetVips.Image.NewFromFile(thumbnailPath, access: NetVips.Enums.Access.Random);
    using var turned = quarterTurns switch { 1 => source.Rot90(), 2 => source.Rot180(), _ => source.Rot270() };
    return webp ? turned.WebpsaveBuffer(q: 85) : turned.JpegsaveBuffer(q: 85);
  }

  /// <summary>The tag of a turned thumbnail: the content hash of the thumbnail it was turned from and the turns.</summary>
  public static string Tag(string contentSha256, int quarterTurns) => $"{contentSha256}-{quarterTurns}";
}
