using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The files beside each photo of one folder listing as the scan sees them (<see cref="ScanCopy.CompanionStamp"/>):
/// the size and time of each file of <see cref="MetadataSidecarDetector.CompanionFileNames"/> that is there, so a file
/// beside an unchanged photo that was added, changed or removed makes the photo run again.
/// </summary>
internal sealed class CompanionStamps
{
  private static readonly string[] Extensions = { ".xmp", ".json", ".plist", ".aae", ".thm" };

  private readonly Dictionary<string, FileSystemEntry> folder;
  private readonly Dictionary<string, FileSystemEntry> metaFolder;
  private readonly bool ignoresCase;

  private CompanionStamps(Dictionary<string, FileSystemEntry> folder, Dictionary<string, FileSystemEntry> metaFolder, bool ignoresCase)
  {
    this.folder = folder;
    this.metaFolder = metaFolder;
    this.ignoresCase = ignoresCase;
  }

  public static LibrarySchemaPart SchemaPart { get; } = new("companion-stamps", new[]
  {
    """
    -- The size and time of each file beside a file copy that the metadata reader takes values from, as the scan last saw them:
    -- a different stamp makes the photo run again although the photo itself is unchanged.
    CREATE TABLE IF NOT EXISTS companion_file_stamps (
            file_copy_id TEXT PRIMARY KEY REFERENCES file_copies(id),
            stamp TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
  });

  /// <summary>
  /// Indexes the files of a folder listing, and of its <c>meta</c> folder when it was listed, that can be a file beside a
  /// photo. Hidden files count: the metadata reader only asks whether a file is there.
  /// </summary>
  public static CompanionStamps Of(IReadOnlyList<FileSystemEntry> entries, IReadOnlyList<FileSystemEntry>? metaEntries, bool ignoresCase)
  {
    ArgumentNullException.ThrowIfNull(entries);
    return new CompanionStamps(Index(entries, ignoresCase), Index(metaEntries ?? Array.Empty<FileSystemEntry>(), ignoresCase), ignoresCase);
  }

  /// <summary>
  /// The stamp of the files beside the photo of this name: one part <c>&lt;tag&gt;=&lt;size&gt;:&lt;modified ticks&gt;</c>
  /// for each file found, in the order of the table, joined by <c>;</c>. Null when none is there.
  /// </summary>
  public string? For(string mediaFileName) => Match(mediaFileName);

  /// <summary>
  /// Computes the companion stamp for <paramref name="mediaFileName"/> and optionally records the matched companion
  /// file name keys in <paramref name="matchedFolderKeys"/> (for same-folder sidecars) and
  /// <paramref name="matchedMetaKeys"/> (for <c>meta/</c> sidecars).
  /// </summary>
  public string? Match(
      string mediaFileName,
      HashSet<string>? matchedFolderKeys = null,
      HashSet<string>? matchedMetaKeys = null)
  {
    ArgumentException.ThrowIfNullOrEmpty(mediaFileName);
    if (folder.Count == 0 && metaFolder.Count == 0)
    {
      return null;
    }

    var stem = Path.GetFileNameWithoutExtension(mediaFileName);
    var mediaKey = PathKeys.Key(mediaFileName, ignoresCase);
    var isVideo = MetadataSidecarDetector.IsVideoPath(mediaFileName);
    StringBuilder? stamp = null;
    foreach (var companion in MetadataSidecarDetector.CompanionFileNames)
    {
      if (string.Equals(companion.SidecarType, MetadataSidecarDetector.VideoThmSidecarType, StringComparison.Ordinal) && !isVideo)
      {
        continue;
      }

      var index = companion.InMetaFolder ? metaFolder : folder;
      foreach (var name in MetadataSidecarDetector.CandidateNames(companion, stem, mediaFileName))
      {
        var key = PathKeys.Key(name, ignoresCase);

        // A media file whose own name carries the extension of a file beside it is not beside itself.
        if (!companion.InMetaFolder && string.Equals(key, mediaKey, StringComparison.Ordinal))
        {
          continue;
        }

        if (index.TryGetValue(key, out var entry))
        {
          if (companion.InMetaFolder)
          {
            matchedMetaKeys?.Add(key);
          }
          else
          {
            matchedFolderKeys?.Add(key);
          }

          stamp = stamp is null ? new StringBuilder() : stamp.Append(';');
          stamp.Append(CultureInfo.InvariantCulture, $"{companion.Tag}={entry.Size}:{entry.ModifiedTicks}");
          break;
        }
      }
    }

    return stamp?.ToString();
  }

  /// <summary>Records the stamp a file copy was last seen with, or forgets it when no file is beside the photo.</summary>
  public static void Write(SqliteCommand command, string fileCopyId, string? stamp)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = stamp is null
        ? "DELETE FROM companion_file_stamps WHERE file_copy_id = $id;"
        : "INSERT OR REPLACE INTO companion_file_stamps (file_copy_id, stamp) VALUES ($id, $stamp);";
    command.Parameters.AddWithValue("$id", fileCopyId);
    if (stamp is not null)
    {
      command.Parameters.AddWithValue("$stamp", stamp);
    }

    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The files that can be beside a photo, by name key; of two names with one key, the first in ordinal order.</summary>
  private static Dictionary<string, FileSystemEntry> Index(IReadOnlyList<FileSystemEntry> entries, bool ignoresCase)
  {
    var index = new Dictionary<string, FileSystemEntry>(StringComparer.Ordinal);
    foreach (var entry in entries.Where(IsCandidate).OrderBy(entry => entry.Name, StringComparer.Ordinal))
    {
      index.TryAdd(PathKeys.Key(entry.Name, ignoresCase), entry);
    }

    return index;
  }

  private static bool IsCandidate(FileSystemEntry entry) =>
      !entry.IsDirectory && Extensions.Any(extension => entry.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
}
