namespace Minnex.Photos.Sidecar;

/// <summary>
/// The folders import treats by name: one hidden folder it reads, and the folders of previews it leaves out. Both rules
/// apply to folders only, never to a file, and ignore letter case.
/// </summary>
internal static class DiscoveryFolderRules
{
  /// <summary>A hidden folder that import reads: Picasa's originals.</summary>
  public static bool ReadAlthoughHidden(string folderName) =>
      string.Equals(folderName, ".picasaoriginals", StringComparison.OrdinalIgnoreCase);

  /// <summary>
  /// A folder of previews that holds no photo of its own: Lightroom's "&lt;catalogue&gt; Previews.lrdata" and
  /// "&lt;catalogue&gt; Smart Previews.lrdata".
  /// </summary>
  public static bool IsPreviewStore(string folderName) =>
      folderName.EndsWith(".lrdata", StringComparison.OrdinalIgnoreCase);

  /// <summary>
  /// A folder directly inside a catalogue folder that holds previews or thumbnails rather than originals.
  /// </summary>
  public static bool IsPreviewStoreIn(string parentFolderName, string folderName)
  {
    if (CatalogueReaders.Of(parentFolderName, isFolder: true) is not { } reader)
    {
      return false;
    }

    foreach (var previewFolder in reader.PreviewFolderNames)
    {
      if (string.Equals(folderName, previewFolder, StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }
    }

    return false;
  }
}
