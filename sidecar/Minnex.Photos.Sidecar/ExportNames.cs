using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The one place with the rule of names across the photos of one export plan (FR-32-012): when a file would get a name
/// that a file planned before it already has in its folder, the photo takes the first numbered suffix
/// (<see cref="WithSuffix"/>) that gives all its files in that folder names no file planned before has. The file
/// planned first keeps its name. Names are compared by their path keys (<see cref="PathKeys"/>): Unicode NFC, with
/// letter case ignored when the file system of the target folder ignores it. A file that is in the target folder
/// before the export takes no part: the write stage never overwrites it and fails its photo. One instance names the
/// photos of one plan, in export order; the start and the preview both name their plan with it.
/// </summary>
internal sealed class ExportNames
{
  private readonly bool ignoresCase;
  private readonly HashSet<string> taken = new(StringComparer.Ordinal);

  public ExportNames(bool ignoresCase)
  {
    this.ignoresCase = ignoresCase;
  }

  /// <summary>
  /// The names of a plan for this target folder: its file system is tested for letter case, or that of its nearest
  /// existing parent folder while the export has not made it yet.
  /// </summary>
  public static ExportNames ForTarget(string targetFolder) => new(TargetIgnoresCase(targetFolder));

  /// <summary>The numbered suffix of FR-09-008 after a base name: <c>IMG_0001</c> and 1 give <c>IMG_0001 (1)</c>.</summary>
  public static string WithSuffix(string baseName, int n) => $"{baseName} ({n.ToString(CultureInfo.InvariantCulture)})";

  /// <summary>
  /// The photo with the names its files take, given after every photo planned before it. A file whose name changed has
  /// <see cref="ExportFileRow.Suffixed"/> set. A photo without files, or one whose names no earlier file has, is given
  /// back as it is.
  /// </summary>
  public ExportPlannedItem Apply(ExportPlannedItem item)
  {
    if (item.Files.Count == 0)
    {
      return item;
    }

    var baseName = item.BaseName ?? throw new InvalidOperationException($"Photo '{item.MinnexItemId}' writes files without a base name.");
    if (baseName.Length == 0)
    {
      return item;
    }

    ExportFileRow[]? named = null;
    var duplicateName = false;
    var ownKeys = new HashSet<string>(StringComparer.Ordinal);
    var done = new bool[item.Files.Count];
    // Pass 1: visual and pair rows in one folder take one suffix together, so the two halves of a pair keep one base
    // name and the visual file keeps its name ahead of any edited version of the photo.
    for (var start = 0; start < item.Files.Count; start++)
    {
      if (done[start] || item.Files[start].Role == ExportPlanner.EditedRole)
      {
        continue;
      }

      var group = new List<int>(2);
      var groupKeys = new HashSet<string>(StringComparer.Ordinal);
      var folderKey = PathKeys.Key(item.Files[start].RelativeFolder, ignoresCase);
      for (var at = start; at < item.Files.Count; at++)
      {
        var file = item.Files[at];
        if (!done[at]
            && file.Role != ExportPlanner.EditedRole
            && PathKeys.Key(file.RelativeFolder, ignoresCase) == folderKey
            && groupKeys.Add(KeyOf(file.RelativeFolder, file.FileName)))
        {
          group.Add(at);
          done[at] = true;
        }
      }

      var n = 0;
      while (group.Any(at => taken.Contains(KeyOf(item.Files[at].RelativeFolder, NameOf(item.Files[at], baseName, n)))))
      {
        n++;
      }

      if (n > 0)
      {
        duplicateName = true;
      }

      foreach (var at in group)
      {
        var file = item.Files[at];
        var name = NameOf(file, baseName, n);
        var key = KeyOf(file.RelativeFolder, name);
        taken.Add(key);
        ownKeys.Add(key);
        if (n > 0)
        {
          named ??= item.Files.ToArray();
          named[at] = file with { FileName = name, Suffixed = true };
        }
      }
    }

    // Pass 2: edited versions are named individually in seq order after the visual and pair files, keeping their own
    // base name when its extension does not collide and taking the first free numbered suffix otherwise.
    for (var at = 0; at < item.Files.Count; at++)
    {
      var file = item.Files[at];
      if (file.Role != ExportPlanner.EditedRole)
      {
        continue;
      }

      var baseKey = KeyOf(file.RelativeFolder, file.FileName);
      var n = 0;
      while (taken.Contains(KeyOf(file.RelativeFolder, NameOf(file, baseName, n))))
      {
        n++;
      }

      if (n > 0 && !ownKeys.Contains(baseKey))
      {
        duplicateName = true;
      }

      var name = NameOf(file, baseName, n);
      var key = KeyOf(file.RelativeFolder, name);
      taken.Add(key);
      ownKeys.Add(key);
      if (n > 0)
      {
        named ??= item.Files.ToArray();
        named[at] = file with { FileName = name, Suffixed = true };
      }
    }

    return named is null ? item : item with { Files = named, DuplicateName = item.DuplicateName || duplicateName };
  }

  /// <summary>Whether the file system of the target folder, or of its nearest existing parent folder, ignores letter case.</summary>
  private static bool TargetIgnoresCase(string targetFolder)
  {
    try
    {
      string? existing = Path.GetFullPath(targetFolder);
      while (existing is not null && !Directory.Exists(existing))
      {
        existing = Path.GetDirectoryName(existing);
      }

      if (existing is not null)
      {
        return FileSystemListing.IgnoresCase(existing);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
    {
    }

    // No folder to test: the platform's rule, as FileSystemListing.IgnoresCase gives without letters to change.
    return !OperatingSystem.IsLinux();
  }

  /// <summary>The name of a file of the photo with the suffix n, 0 for none: the base name, the suffix, the file's own extension.</summary>
  private static string NameOf(ExportFileRow file, string baseName, int n) =>
      n == 0 ? file.FileName : WithSuffix(baseName, n) + file.FileName[baseName.Length..];

  private string KeyOf(string folder, string name) => PathKeys.Key(folder.Length == 0 ? name : folder + "/" + name, ignoresCase);
}
