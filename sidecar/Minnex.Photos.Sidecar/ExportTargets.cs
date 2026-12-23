namespace Minnex.Photos.Sidecar;

/// <summary>
/// One optional target application preset for an export: its stable identifier, display name, and the setting defaults
/// it pre-fills when the caller leaves them unset.
/// </summary>
internal sealed record ExportTarget(string Id, string Name, IReadOnlyList<KeyValuePair<string, string>> Defaults);

/// <summary>
/// Target application presets for exports, ordered as presented in the API and Export sheet, with defaults derived
/// from each application's documented import behavior.
/// </summary>
internal static class ExportTargets
{
  /// <summary>All export target presets in presentation order.</summary>
  public static IReadOnlyList<ExportTarget> All { get; } = new ExportTarget[]
  {
    // Direct import into Apple Photos assumes no folder layout or copy defaults.
    new("apple_photos", "Apple Photos", Array.Empty<KeyValuePair<string, string>>()),

    // osxphotos import builds nested albums from folder paths (--album "{filepath.parent.name}"), adds skipped
    // duplicates to every album (--skip-dups --dup-albums), and reads XMP sidecars named <file name>.xmp
    // (--sidecar, docs/M32-export.md, FR-32-003).
    new("apple_photos_osxphotos", "Apple Photos through osxphotos import", new KeyValuePair<string, string>[]
    {
      new("layout", ExportSettings.AlbumsLayout),
      new("albumCopies", ExportSettings.EachAlbum),
      new("sidecar", ExportSettings.XmpSidecar),
    }),

    // Google Photos upload assumes no folder layout or copy defaults.
    new("google_photos", "Google Photos", Array.Empty<KeyValuePair<string, string>>()),

    // Lightroom or similar catalog import assumes no folder layout or copy defaults.
    new("lightroom", "Lightroom or a similar application", Array.Empty<KeyValuePair<string, string>>()),

    // Generic export assumes no application-specific defaults.
    new("generic", "Generic", Array.Empty<KeyValuePair<string, string>>()),
  };

  /// <summary>Finds a target preset by exact ordinal identifier, or returns null.</summary>
  public static ExportTarget? Find(string id)
  {
    foreach (var target in All)
    {
      if (string.Equals(target.Id, id, StringComparison.Ordinal))
      {
        return target;
      }
    }

    return null;
  }
}
