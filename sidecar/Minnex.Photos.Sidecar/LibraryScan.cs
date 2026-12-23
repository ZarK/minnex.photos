using System.Globalization;
using System.Text;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;
using Tjalve.Minnex.Storage.Folders;

namespace Minnex.Photos.Sidecar;

/// <summary>One supported file a folder listing found, with the facts the matching rules compare.</summary>
public sealed record ScanObservation(
    string RelativePath,
    string FolderKey,
    string NameKey,
    string AbsolutePath,
    long Size,
    long ModifiedTicks,
    long? CreatedTicks,
    string? FileId,
    string? VolumeId,
    bool CloudOnly,
    string FileFormat,
    string? CompanionStamp = null);

/// <summary>What the scan decided about one observation or one stored file copy.</summary>
public enum ScanOutcome
{
  /// <summary>Rule 7: a new file copy in a new minnex item, with an active first revision.</summary>
  New,

  /// <summary>Rule 1: the stored file copy is the file; nothing is read.</summary>
  Unchanged,

  /// <summary>Rule 1 on a missing file copy: it is present again.</summary>
  FoundAgain,

  /// <summary>Rule 5: a pending revision of the file copy at its path.</summary>
  Changed,

  /// <summary>Rules 2, 4 and 6: the file copy takes the observed path.</summary>
  Moved,

  /// <summary>Rule 3: the file copy takes the observed path and gets a pending revision.</summary>
  MovedChanged,

  /// <summary>
  /// Rule 1 on a file copy whose newest revision is still pending: its checks run again for the
  /// same revision.
  /// </summary>
  RetryPending,

  /// <summary>Settle: the file is gone from a folder that was listed completely.</summary>
  Missing,

  /// <summary>A new file with a media extension that holds no photo or video; it is recorded and gets no file copy.</summary>
  NotMedia,

  /// <summary>A recorded file of that kind is gone or has other facts.</summary>
  NotMediaGone,

  /// <summary>A catalogue folder was listed during the scan.</summary>
  CatalogueFound,

  /// <summary>A previously recorded catalogue folder was not found during the scan.</summary>
  CatalogueGone,
}

/// <summary>A recorded file with a media extension whose first bytes hold no photo or video, as the scan reads it.</summary>
/// <param name="ModifiedTicks">As <c>file_copies.modified_time</c>.</param>
public sealed record NotMediaFile(string FolderKey, string NameKey, string RelativePath, long Size, long ModifiedTicks, string Reason = "");

/// <summary>
/// One decision of a scan, with the ids it creates. <see cref="Copy"/> is the stored file copy it
/// is about (X or Y of the rules); null for a new file copy. <see cref="DisplacedCopyId"/> is the
/// present file copy that held the observed path and must leave it for a move. <see cref="NotMedia"/> is the recorded
/// file that holds no photo or video a <see cref="ScanOutcome.NotMediaGone"/> forgets.
/// </summary>
public sealed record ScanDecision(
    ScanOutcome Outcome,
    ScanObservation? Observation,
    ScanCopy? Copy,
    string SourceFolderId,
    string? NewFileCopyId = null,
    string? NewMinnexItemId = null,
    string? NewRevisionId = null,
    string? DisplacedCopyId = null,
    bool FoundAgain = false,
    bool Unfinished = false,
    NotMediaFile? NotMedia = null,
    string? CatalogueRelativePath = null,
    string? CatalogueKind = null,
    bool CompanionChanged = false,
    string? NotMediaReason = null);

/// <summary>A stored file copy as one scan sees it: its row, then what this scan decided about it.</summary>
public sealed class ScanCopy
{
  public required string Id { get; init; }
  public required string SourceFolderId { get; set; }
  public required string RelativePath { get; set; }
  public required string FolderKey { get; set; }
  public required string NameKey { get; set; }
  public required string FileFormat { get; set; }
  public required string MinnexItemId { get; init; }
  public required string State { get; set; }
  public required long Size { get; set; }
  public required long ModifiedTicks { get; set; }
  public string? VolumeId { get; set; }
  public string? FileId { get; set; }
  public string? ActiveRevisionId { get; init; }
  public string? PendingRevisionId { get; init; }
  public string StateChangedAt { get; init; } = string.Empty;
  public string Availability { get; set; } = "local";

  /// <summary>
  /// The size and time of each file beside the file copy that the metadata reader takes values from (XMP, Takeout JSON,
  /// osxphotos record, plist, AAE and <c>meta/&lt;stem&gt;.json</c>) when it was last read, or none: a file beside an
  /// unchanged photo that was added, changed or removed makes the photo run again, so it picks up what the files now say.
  /// </summary>
  public string? CompanionStamp { get; set; }

  /// <summary>Decided in this scan (found, changed or moved), so it never becomes missing in it.</summary>
  public bool Settled { get; set; }

  /// <summary>Another file copy took its path in this scan; it is missing unless found elsewhere.</summary>
  public bool Displaced { get; set; }
}

/// <summary>What one scan counted, for the Discover Files subtask and its job's source folders.</summary>
public sealed class ScanTally
{
  public int Checked;
  public int Unchanged;
  public int New;
  public int Changed;
  public int Moved;
  public int Missing;
  public int FoundAgain;
  public int Vanished;
  public int InTheCloud;
  public int NotConnectedFolders;
  public Dictionary<string, (long Files, long Bytes)> Skipped { get; } = new(StringComparer.Ordinal);
  public long InSkippedFolders;
  public long CompanionSidecars;
  public long TrackFiles;
  public long NotMediaFiles;
  public long NotMediaBytes;
  public long HiddenFiles;
  public long HiddenBytes;

  internal static bool IsTrackOrLocationFile(string absolutePath)
  {
    try
    {
      if (Stories.TrackFiles.Match(new Stories.TrackFileCandidate(absolutePath)) is not null)
      {
        return true;
      }

      return !Stories.LocationImports.NeverLocation(absolutePath)
          && Stories.LocationFiles.Match(new Stories.LocationFileCandidate(absolutePath)) is not null;
    }
    catch (IOException)
    {
      return false;
    }
    catch (UnauthorizedAccessException)
    {
      return false;
    }
  }

  /// <summary>The lower-case extension of a file name, or <c>.</c> when the name has none.</summary>
  public static string KindOf(string name)
  {
    ArgumentNullException.ThrowIfNull(name);
    var dot = name.LastIndexOf('.');
    if (dot <= 0 || dot == name.Length - 1)
    {
      return ".";
    }

    var kind = MediaFormatCatalog.NormalizeExtension(name);
    return kind.Length == 0 ? "." : kind;
  }

  public void AddSkipped(string name, long bytes)
  {
    var kind = KindOf(name);
    var current = Skipped.GetValueOrDefault(kind);
    Skipped[kind] = (current.Files + 1, current.Bytes + bytes);
  }

  public void AddNotMedia(long bytes)
  {
    NotMediaFiles++;
    NotMediaBytes += bytes;
  }

  public void AddHidden(long bytes)
  {
    HiddenFiles++;
    HiddenBytes += bytes;
  }

  public IReadOnlyList<SubtaskCount> ToCounts()
  {
    var counts = new List<SubtaskCount>(17 + (Skipped.Count * 2))
    {
      new("checked", string.Empty, Checked),
      new("unchanged", string.Empty, Unchanged),
      new("new", string.Empty, New),
      new("changed", string.Empty, Changed),
      new("moved", string.Empty, Moved),
      new("missing", string.Empty, Missing),
      new("found_again", string.Empty, FoundAgain),
      new("vanished", string.Empty, Vanished),
      new("in_the_cloud", string.Empty, InTheCloud),
      new("not_connected_folders", string.Empty, NotConnectedFolders),
      new("in_skipped_folders", string.Empty, InSkippedFolders),
      new("companion_sidecars", string.Empty, CompanionSidecars),
      new("track_files", string.Empty, TrackFiles),
      new("not_media_files", string.Empty, NotMediaFiles),
      new("not_media_bytes", string.Empty, NotMediaBytes),
      new("hidden_files", string.Empty, HiddenFiles),
      new("hidden_bytes", string.Empty, HiddenBytes),
    };
    foreach (var (kind, (files, bytes)) in Skipped)
    {
      counts.Add(new SubtaskCount("skipped_files", kind, files));
      counts.Add(new SubtaskCount("skipped_bytes", kind, bytes));
    }

    return counts;
  }

  public bool HasCounts =>
      Checked != 0 || Unchanged != 0 || New != 0 || Changed != 0 || Moved != 0 || Missing != 0
      || FoundAgain != 0 || Vanished != 0 || InTheCloud != 0 || NotConnectedFolders != 0
      || InSkippedFolders != 0 || CompanionSidecars != 0 || TrackFiles != 0 || NotMediaFiles != 0 || NotMediaBytes != 0
      || HiddenFiles != 0 || HiddenBytes != 0 || Skipped.Count > 0;

  public void AddCounts(ScanTally other)
  {
    ArgumentNullException.ThrowIfNull(other);
    Checked += other.Checked;
    Unchanged += other.Unchanged;
    New += other.New;
    Changed += other.Changed;
    Moved += other.Moved;
    Missing += other.Missing;
    FoundAgain += other.FoundAgain;
    Vanished += other.Vanished;
    InTheCloud += other.InTheCloud;
    NotConnectedFolders += other.NotConnectedFolders;
    InSkippedFolders += other.InSkippedFolders;
    CompanionSidecars += other.CompanionSidecars;
    TrackFiles += other.TrackFiles;
    NotMediaFiles += other.NotMediaFiles;
    NotMediaBytes += other.NotMediaBytes;
    HiddenFiles += other.HiddenFiles;
    HiddenBytes += other.HiddenBytes;
    foreach (var (kind, (files, bytes)) in other.Skipped)
    {
      var current = Skipped.GetValueOrDefault(kind);
      Skipped[kind] = (current.Files + files, current.Bytes + bytes);
    }
  }

  /// <summary>What was counted since <paramref name="reported"/>, which becomes the current counts.</summary>
  public ScanTally TakeDelta(ScanTally reported)
  {
    var delta = new ScanTally
    {
      Checked = Checked - reported.Checked,
      Unchanged = Unchanged - reported.Unchanged,
      New = New - reported.New,
      Changed = Changed - reported.Changed,
      Moved = Moved - reported.Moved,
      Missing = Missing - reported.Missing,
      FoundAgain = FoundAgain - reported.FoundAgain,
      Vanished = Vanished - reported.Vanished,
      InTheCloud = InTheCloud - reported.InTheCloud,
      NotConnectedFolders = NotConnectedFolders - reported.NotConnectedFolders,
      InSkippedFolders = InSkippedFolders - reported.InSkippedFolders,
      CompanionSidecars = CompanionSidecars - reported.CompanionSidecars,
      TrackFiles = TrackFiles - reported.TrackFiles,
      NotMediaFiles = NotMediaFiles - reported.NotMediaFiles,
      NotMediaBytes = NotMediaBytes - reported.NotMediaBytes,
      HiddenFiles = HiddenFiles - reported.HiddenFiles,
      HiddenBytes = HiddenBytes - reported.HiddenBytes,
    };
    reported.Checked = Checked;
    reported.Unchanged = Unchanged;
    reported.New = New;
    reported.Changed = Changed;
    reported.Moved = Moved;
    reported.Missing = Missing;
    reported.FoundAgain = FoundAgain;
    reported.Vanished = Vanished;
    reported.InTheCloud = InTheCloud;
    reported.NotConnectedFolders = NotConnectedFolders;
    reported.InSkippedFolders = InSkippedFolders;
    reported.CompanionSidecars = CompanionSidecars;
    reported.TrackFiles = TrackFiles;
    reported.NotMediaFiles = NotMediaFiles;
    reported.NotMediaBytes = NotMediaBytes;
    reported.HiddenFiles = HiddenFiles;
    reported.HiddenBytes = HiddenBytes;
    foreach (var (kind, (files, bytes)) in Skipped)
    {
      var previous = reported.Skipped.GetValueOrDefault(kind);
      var deltaFiles = files - previous.Files;
      var deltaBytes = bytes - previous.Bytes;
      if (deltaFiles != 0 || deltaBytes != 0)
      {
        delta.Skipped[kind] = (deltaFiles, deltaBytes);
        reported.Skipped[kind] = (files, bytes);
      }
    }

    return delta;
  }

  public void Add(ScanDecision decision)
  {
    switch (decision.Outcome)
    {
      case ScanOutcome.New:
        New++;
        break;
      case ScanOutcome.Unchanged:
        Unchanged++;
        break;
      case ScanOutcome.RetryPending:
        Changed++;
        FoundAgain += decision.FoundAgain ? 1 : 0;
        break;
      case ScanOutcome.FoundAgain:
        FoundAgain++;
        break;
      case ScanOutcome.Changed:
        Changed++;
        FoundAgain += decision.FoundAgain ? 1 : 0;
        break;
      case ScanOutcome.Moved or ScanOutcome.MovedChanged:
        Moved++;
        break;
      case ScanOutcome.Missing:
        Missing++;
        break;
      case ScanOutcome.NotMedia:
        if (decision.Observation is { } observation)
        {
          AddNotMedia(observation.Size);
        }

        break;
    }
  }
}

/// <summary>The part of a source folder one scan walks.</summary>
public sealed record ScanScope(SourceFolderRow SourceFolder, SourceFolderLocationRow Location, string RelativeRoot);

/// <summary>
/// The scan of one source folder scope: it lists each folder once, matches every
/// supported file against the stored file copies of that folder with the matching rules, and
/// settles the source folder at the end. Decisions stream out in walk order through
/// <c>decide</c>; they are written by <see cref="LibraryScanWriter"/>. An unchanged file costs one
/// listing entry and an in-memory comparison; its contents are never read. A new or changed file is typed by its first
/// bytes: a file whose name and content disagree takes the type of its content, and a new file with a media extension
/// that holds no photo or video gets no file copy; it is recorded and read again only when its size or time changes.
/// </summary>
/// <remarks>
/// The matching rules, for an observed file and X, the file copy at its path key; the first rule
/// that applies wins:
/// <list type="number">
/// <item>Unchanged: X has the observed size and modification time, and no other file copy has the observed file id.</item>
/// <item>Moved: another file copy has the observed file id and its path no longer holds it, with the same size and time; proven by the id on a file system with strong ids, else by the content hash.</item>
/// <item>Moved and changed: as rule 2 with other facts, on a file system with strong ids only.</item>
/// <item>Moved onto a path: X exists, and a file copy that left its path has the same size and time; the content hash decides.</item>
/// <item>Changed in place: X exists; it gets a pending revision.</item>
/// <item>Moved without file ids: no X, and a file copy that left its path has the same size; the content hash decides.
/// A new file copy with the name of a file copy that went missing in the same scan names it as its rename candidate (rule 6b).</item>
/// <item>New: a new file copy in a new minnex item.</item>
/// </list>
/// </remarks>
public sealed class LibraryScan
{
  private const string CopyColumns = """
      c.id, c.source_folder_id, c.relative_path, c.folder_key, c.name_key, c.file_format, c.minnex_item_id,
      c.state, c.size, c.modified_time, c.fs_volume_id, c.fs_file_id, c.active_revision_id, c.state_changed_at, c.availability,
      (SELECT r.id FROM file_copy_revisions AS r WHERE r.file_copy_id = c.id AND r.state = 'pending' ORDER BY r.seq DESC LIMIT 1),
      (SELECT s.stamp FROM companion_file_stamps AS s WHERE s.file_copy_id = c.id)
      """;

  private static readonly UTF8Encoding StrictUtf8 = new(false, true);

  private const int ReadChunkSize = 2_000;
  private const int FolderProbeBatchSize = 200;

  private readonly Func<SqliteConnection> openRead;
  private readonly ScanScope scope;
  private readonly MediaFormatCatalog catalog;
  private readonly DiscoveryWalkOptions options;
  private readonly Func<bool> cancellationRequested;
  private readonly Action<ScanDecision> decide;

  /// <summary>Picks the next folder to list: the same on every scan of the same folder.</summary>
  private Random? mixing;
  private readonly Action<StageExecutionWarning, object?> warn;
  private readonly Func<string, byte[]?> hashFile;
  private readonly IMediaContentCheck contentCheck;
  private readonly IReadOnlyDictionary<string, SourceFolderLocationRow> locations;
  private readonly IReadOnlyDictionary<string, SourceFolderRow> sourceFolders;
  private readonly Dictionary<string, ScanCopy> copies = new(StringComparer.Ordinal);
  private readonly Dictionary<string, Dictionary<string, List<ScanCopy>>> folderCopies = new(StringComparer.Ordinal);
  private readonly HashSet<string> listedFolders = new(StringComparer.Ordinal);
  private readonly HashSet<string> unlistedFolders = new(StringComparer.Ordinal);
  private readonly HashSet<(string VolumeId, string FileId)> visitedDirectories = new();
  private readonly List<ScanCopy> notObserved = new();
  private readonly List<DeferredObservation> deferred = new();
  private readonly List<(string NameKey, string FileCopyId)> newCopies = new();
  private readonly List<ScanCopy> becameMissing = new();
  private readonly Dictionary<string, string?> lastHashes = new(StringComparer.Ordinal);
  private readonly Dictionary<long, List<ScanCopy>> copiesBySize = new();
  private readonly Dictionary<string, bool> pathHoldsFacts = new(StringComparer.Ordinal);

  /// <summary>The recorded files of the source folder that hold no photo or video, by folder key, then name key.</summary>
  private readonly Dictionary<string, Dictionary<string, NotMediaFile>> notMedia = new(StringComparer.Ordinal);
  private readonly Dictionary<string, (string RelativePath, string Kind, string? Stamp)> storedCatalogues = new(StringComparer.Ordinal);
  private readonly HashSet<string> seenCatalogueKeys = new(StringComparer.Ordinal);
  private readonly Dictionary<string, string> catalogueStamps = new(StringComparer.Ordinal);
  private readonly List<(string RelativePath, string Kind, string Stamp, string? PreviousStamp)> listedCatalogues = new();
  private readonly Dictionary<string, HashSet<string>> matchedMetaKeysByFolder = new(StringComparer.Ordinal);
  private long lastCopyBeforeScan;

  /// <summary>The file copies of the source folder whose last import left a step blocked or failed.</summary>
  private readonly HashSet<string> unfinished = new(StringComparer.Ordinal);

  public LibraryScan(
      Func<SqliteConnection> openRead,
      ScanScope scope,
      MediaFormatCatalog catalog,
      DiscoveryWalkOptions options,
      IReadOnlyDictionary<string, SourceFolderRow> sourceFolders,
      IReadOnlyDictionary<string, SourceFolderLocationRow> locations,
      Action<ScanDecision> decide,
      Action<StageExecutionWarning, object?> warn,
      Func<string, byte[]?> hashFile,
      IMediaContentCheck contentCheck,
      Func<bool> cancellationRequested)
  {
    this.openRead = openRead ?? throw new ArgumentNullException(nameof(openRead));
    this.scope = scope;
    this.catalog = catalog;
    this.options = options;
    this.sourceFolders = sourceFolders;
    this.locations = locations;
    this.decide = decide;
    this.warn = warn;
    this.hashFile = hashFile;
    this.contentCheck = contentCheck;
    this.cancellationRequested = cancellationRequested;
  }

  public ScanTally Tally { get; } = new();

  /// <summary>True when every folder of the scope was listed completely.</summary>
  public bool Complete => unlistedFolders.Count == 0;

  /// <summary>New file copies of this scan that share a name key with a file copy that became missing in it.</summary>
  public IReadOnlyList<(string NewFileCopyId, string MissingFileCopyId)> RenameCandidates { get; private set; } = Array.Empty<(string, string)>();

  /// <summary>Catalogue folders listed during this scan, with their current and previously stored stamps.</summary>
  internal IReadOnlyList<(string RelativePath, string Kind, string Stamp, string? PreviousStamp)> ListedCatalogues => listedCatalogues;

  private bool IgnoresCase => scope.SourceFolder.IgnoresCase;

  private string SourceFolderId => scope.SourceFolder.Id;

  private string IdReliability => scope.Location.IdReliability;

  /// <summary>Walks the scope folder by folder, then settles it.</summary>
  public void Run()
  {
    Read(connection =>
    {
      using var command = connection.CreateCommand();
      // The file copies this scan creates come after this row; they are never candidates of a move.
      command.CommandText = "SELECT COALESCE(MAX(rowid), 0) FROM file_copies;";
      lastCopyBeforeScan = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);

      // An unchanged file runs again when its last import left a step blocked or failed (a model that was not
      // installed, a tool that failed), so a new import does all it can for it. Incremental watched-folder scans
      // skip this so already-imported files are fast-skipped without re-running historical pipeline work.
      if (options.RetryUnfinished)
      {
        command.CommandText = """
            SELECT DISTINCT d.file_copy_id
            FROM job_subtask_items AS item
            JOIN discovered_files AS d ON d.id = item.discovered_file_id
            JOIN file_copies AS c ON c.id = d.file_copy_id AND c.source_folder_id = $sourceFolderId
            WHERE item.state IN ('blocked', 'failed') AND item.discovered_file_id IS NOT NULL
              AND d.id = (
                  SELECT latest.id FROM discovered_files AS latest
                  WHERE latest.file_copy_id = d.file_copy_id
                  ORDER BY latest.discovered_at DESC, latest.id DESC
                  LIMIT 1);
            """;
        command.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          unfinished.Add(reader.GetString(0));
        }
      }
    });

    LoadNotMedia();
    Read(connection =>
    {
      foreach (var (relPath, kind, stamp) in Catalogues.ListForSourceFolder(connection, SourceFolderId))
      {
        storedCatalogues[PathKeys.Key(relPath, IgnoresCase)] = (relPath, kind, stamp);
      }
    });

    // The folders go in a mixed order, the same on every scan of the scope: a random one of the shallowest not listed
    // yet (every year before any of its months). With the files numbered in a mixed order as they are emitted, photos
    // arrive from all over the years and places from the start. A folder's own decisions stay in name order.
    var rootFolder = scope.RelativeRoot;
    mixing = new Random(StableSeed(scope.Location.RootPath + "/" + rootFolder));
    var unlisted = new SortedDictionary<int, List<string>> { [0] = new List<string> { rootFolder } };
    var linked = new Queue<string>();
    while (unlisted.Count > 0 || linked.Count > 0)
    {
      ThrowIfCancelled();

      // Folders reached through a link come after every other folder of the scope, so a link to a
      // folder of the scope, or a loop, finds that folder listed and is skipped.
      string folder;
      var depth = 0;
      if (unlisted.Count > 0)
      {
        (depth, var level) = unlisted.First();
        var at = mixing.Next(level.Count);
        folder = level[at];
        level[at] = level[^1];
        level.RemoveAt(level.Count - 1);
        if (level.Count == 0)
        {
          unlisted.Remove(depth);
        }
      }
      else
      {
        folder = linked.Dequeue();
      }

      var (subfolders, links) = ScanFolder(folder);

      if (subfolders.Count > 0)
      {
        if (!unlisted.TryGetValue(depth + 1, out var deeper))
        {
          unlisted[depth + 1] = deeper = new List<string>();
        }

        deeper.AddRange(subfolders);
      }

      foreach (var link in links)
      {
        linked.Enqueue(link);
      }
    }

    Settle();
  }

  /// <summary>Lists and matches one folder; returns its subfolders and its folder links to walk, in name order.</summary>
  private (List<string> Subfolders, List<string> Links) ScanFolder(string relativeFolder)
  {
    var folderKey = PathKeys.Key(relativeFolder, IgnoresCase);
    var absoluteFolder = PathKeys.ToAbsolute(scope.Location.RootPath, relativeFolder);
    if (MinnexFolders.Holding(absoluteFolder) is { } minnexFolder)
    {
      // Minnex's own folders hold no photos to add: other apps' data, previews, models and logs.
      unlistedFolders.Add(folderKey);
      warn(new StageExecutionWarning("minnex_folder", "Skipped a folder that is in Minnex's own folders; it holds no photos to add.", Priority: relativeFolder == scope.RelativeRoot ? EventPriority.High : EventPriority.Normal), new { path = absoluteFolder, minnexFolder });
      return (new List<string>(), new List<string>());
    }

    var listing = FileSystemListing.List(absoluteFolder);
    if (!listing.Complete)
    {
      unlistedFolders.Add(folderKey);
      var gone = !Directory.Exists(absoluteFolder);
      warn(new StageExecutionWarning(gone ? "missing_source_folder" : "folder_not_listed", gone ? "A source folder was not found." : "A folder could not be listed; nothing below it was checked.", Priority: relativeFolder == scope.RelativeRoot ? EventPriority.High : EventPriority.Normal), new { path = absoluteFolder, reason = listing.Error });
      return (new List<string>(), new List<string>());
    }

    if (listing.FolderFileId is { } folderFileId && !visitedDirectories.Add((listing.VolumeId ?? string.Empty, folderFileId)))
    {
      // A folder link that leads back to a folder this scan listed: its files are there already.
      warn(new StageExecutionWarning("folder_link_loop", "Skipped a folder link that leads to a folder this scan already listed."), new { path = absoluteFolder });
      return (new List<string>(), new List<string>());
    }

    var stored = LoadFolder(folderKey);
    var currentFolderName = CatalogueReaders.FolderName(scope.Location.RootPath, relativeFolder);
    if (CatalogueReaders.Of(currentFolderName, isFolder: true) is { } catalogueReader)
    {
      seenCatalogueKeys.Add(folderKey);
      var stamp = StampOfCatalogue(relativeFolder, catalogueReader);
      var previousStamp = storedCatalogues.TryGetValue(folderKey, out var previous) ? previous.Stamp : null;
      listedCatalogues.Add((relativeFolder, catalogueReader.Kind, stamp, previousStamp));
      Emit(new ScanDecision(
          ScanOutcome.CatalogueFound,
          null,
          null,
          SourceFolderId,
          CatalogueRelativePath: relativeFolder,
          CatalogueKind: catalogueReader.Kind));
    }

    var metaListing = ListMetaFolder(absoluteFolder, listing, out var metaFolderName);
    var stamps = CompanionStamps.Of(listing.Entries, metaListing, IgnoresCase);
    var sortedEntries = listing.Entries.OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
    var matchedFolderKeys = new HashSet<string>(StringComparer.Ordinal);
    var matchedMetaKeys = new HashSet<string>(StringComparer.Ordinal);
    var passOneKeys = new HashSet<string>(StringComparer.Ordinal);
    foreach (var entry in sortedEntries)
    {
      if (entry.IsDirectory || !IsValidName(entry.Name))
      {
        continue;
      }

      var key = PathKeys.Key(entry.Name, IgnoresCase);
      if (!passOneKeys.Add(key) || (entry.IsLink && !options.FollowSymlinks))
      {
        continue;
      }

      var fileClassification = catalog.Classify(entry.Name);
      if (fileClassification?.IsDiscoverableMedia != true)
      {
        continue;
      }

      if (entry.IsHidden && !options.IncludeHidden && !IsCompanionBackedDotMedia(entry, fileClassification, stamps))
      {
        continue;
      }

      stamps.Match(entry.Name, matchedFolderKeys, matchedMetaKeys);
    }

    if (matchedMetaKeys.Count > 0 && metaFolderName is not null)
    {
      var metaRelative = relativeFolder.Length == 0 ? metaFolderName : $"{relativeFolder}/{metaFolderName}";
      matchedMetaKeysByFolder[PathKeys.Key(metaRelative, IgnoresCase)] = matchedMetaKeys;
    }

    matchedMetaKeysByFolder.TryGetValue(folderKey, out var parentMatchedMetaKeys);

    var seenKeys = new HashSet<string>(StringComparer.Ordinal);
    var seenNormalized = new HashSet<string>(StringComparer.Ordinal);
    var subfolders = new List<string>();
    var links = new List<string>();
    foreach (var entry in sortedEntries)
    {
      ThrowIfCancelled();
      var relativePath = relativeFolder.Length == 0 ? entry.Name : $"{relativeFolder}/{entry.Name}";
      if (!IsValidName(entry.Name))
      {
        warn(new StageExecutionWarning("name_not_utf8", "Skipped a name that is not valid Unicode."), new { folder = absoluteFolder });
        continue;
      }

      var nameKey = PathKeys.Key(entry.Name, IgnoresCase);
      if (entry.IsDirectory)
      {
        if (MinnexFolders.Holding(Path.Combine(absoluteFolder, entry.Name)) is not null)
        {
          continue;
        }

        var skippedFolder = FileAttributeRules.IsSystemFolderName(entry.Name)
            || DiscoveryFolderRules.IsPreviewStore(entry.Name)
            || DiscoveryFolderRules.IsPreviewStoreIn(currentFolderName, entry.Name)
            || (entry.IsHidden && !options.IncludeHidden && !DiscoveryFolderRules.ReadAlthoughHidden(entry.Name));
        if (skippedFolder)
        {
          if (!entry.IsLink)
          {
            Tally.InSkippedFolders += CountFilesBelow(PathKeys.ToAbsolute(scope.Location.RootPath, relativePath));
          }

          continue;
        }

        if ((options.FollowSymlinks || !entry.IsLink) && !LinksIntoAnotherSourceFolder(entry, absoluteFolder))
        {
          (entry.IsLink ? links : subfolders).Add(relativePath);
        }

        continue;
      }

      var normalizedName = PathKeys.Key(entry.Name, false);
      if (!seenKeys.Add(nameKey))
      {
        // Two names with one key: the first in ordinal order is the file copy there.
        warn(seenNormalized.Contains(normalizedName)
            ? new StageExecutionWarning("names_collide_after_normalization", "Skipped a file whose name equals another after Unicode normalization.")
            : new StageExecutionWarning("names_collide_by_case", "Skipped a file whose name differs from another only in letter case."), new { path = PathKeys.ToAbsolute(scope.Location.RootPath, relativePath) });
        continue;
      }

      seenNormalized.Add(normalizedName);
      if (matchedFolderKeys.Contains(nameKey) || (parentMatchedMetaKeys is not null && parentMatchedMetaKeys.Contains(nameKey)))
      {
        Tally.CompanionSidecars++;
        continue;
      }

      var classification = catalog.Classify(entry.Name);
      if (entry.IsHidden && !options.IncludeHidden && !IsCompanionBackedDotMedia(entry, classification, stamps))
      {
        Tally.AddHidden(entry.Size);
        continue;
      }

      if (classification?.IsDiscoverableMedia != true)
      {
        if (ScanTally.IsTrackOrLocationFile(PathKeys.ToAbsolute(scope.Location.RootPath, relativePath)))
        {
          Tally.TrackFiles++;
        }
        else
        {
          Tally.AddSkipped(entry.Name, entry.Size);
        }

        continue;
      }

      var absolutePath = PathKeys.ToAbsolute(scope.Location.RootPath, relativePath);
      var facts = entry;
      if (entry.IsLink)
      {
        // A link to a file is followed to its target, whose size and time the scan compares.
        if (!options.FollowSymlinks)
        {
          Tally.AddSkipped(entry.Name, entry.Size);
          continue;
        }

        if (FollowFileLink(absolutePath, entry) is not { } target)
        {
          warn(new StageExecutionWarning("broken_symlink", "Skipped a symlink whose target is missing or unreadable."), new { path = absolutePath });
          continue;
        }

        facts = target;
      }

      var observation = new ScanObservation(
          relativePath,
          folderKey,
          nameKey,
          absolutePath,
          facts.Size,
          facts.ModifiedTicks,
          facts.CreatedTicks,
          facts.FileId,
          facts.FileId is null ? null : listing.VolumeId,
          facts.IsCloudPlaceholder,
          classification.FileFormat,
          CompanionStampFor(relativePath, entry.Name, stamps));
      if (notMedia.TryGetValue(folderKey, out var recorded) && recorded.TryGetValue(nameKey, out var row))
      {
        if (row.Size == observation.Size && FileTimes.Equal(row.ModifiedTicks, observation.ModifiedTicks, scope.Location.FileSystem))
        {
          // A recorded file that holds no photo or video and has not changed: it is not read again.
          Tally.Checked++;
          Tally.AddNotMedia(observation.Size);
          continue;
        }

        Emit(new ScanDecision(ScanOutcome.NotMediaGone, null, null, SourceFolderId, NotMedia: row));
      }

      Tally.Checked++;
      Tally.InTheCloud += observation.CloudOnly ? 1 : 0;
      Match(observation, stored);
    }

    // Only now is the folder listed completely: until here, a stored file copy the walk has not
    // reached in it may still be at its path.
    listedFolders.Add(folderKey);
    if (notMedia.TryGetValue(folderKey, out var folderNotMedia))
    {
      foreach (var row in folderNotMedia.Values.Where(row => !seenKeys.Contains(row.NameKey)))
      {
        Emit(new ScanDecision(ScanOutcome.NotMediaGone, null, null, SourceFolderId, NotMedia: row));
      }
    }

    // A stored file copy of a listed folder that no observation took is gone from its path, unless
    // a later folder of this scan finds it. Hidden files that the options skip are not checked.
    foreach (var list in stored.Values)
    {
      foreach (var copy in list)
      {
        if (copy.State == "present" && !copy.Settled && !copy.Displaced && !seenKeys.Contains(copy.NameKey))
        {
          notObserved.Add(copy);
        }
        else if (copy.State == "present" && !copy.Settled && seenKeys.Contains(copy.NameKey))
        {
          // A name the options skipped, such as a hidden file: not checked in this scan.
          copy.Settled = true;
        }
      }
    }

    return (subfolders, links);
  }

  /// <summary>Counts every non-directory entry below a skipped folder at every depth, following no links and reading no file content.</summary>
  private long CountFilesBelow(string absoluteFolder)
  {
    long files = 0;
    var pending = new Stack<string>();
    pending.Push(absoluteFolder);
    while (pending.Count > 0)
    {
      ThrowIfCancelled();
      var folder = pending.Pop();
      var listing = FileSystemListing.List(folder);
      if (!listing.Complete)
      {
        continue;
      }

      foreach (var entry in listing.Entries)
      {
        if (!entry.IsDirectory)
        {
          files++;
        }
        else if (!entry.IsLink)
        {
          pending.Push(Path.Combine(folder, entry.Name));
        }
      }
    }

    return files;
  }

  /// <summary>Applies the matching rules to one observation; the first rule that applies wins.</summary>
  private void Match(ScanObservation observation, Dictionary<string, List<ScanCopy>> stored)
  {
    var x = FindX(stored, observation.NameKey);
    var idsUsable = IdReliability != "unusable" && observation.FileId is not null && observation.VolumeId is not null;

    // Rule 1: unchanged.
    if (x is not null && x.Size == observation.Size && FileTimes.Equal(x.ModifiedTicks, observation.ModifiedTicks, scope.Location.FileSystem))
    {
      var sameId = x.FileId is not null && string.Equals(x.FileId, observation.FileId, StringComparison.Ordinal) && string.Equals(x.VolumeId, observation.VolumeId, StringComparison.Ordinal);
      if (sameId || !idsUsable || FindByFileId(observation, exclude: x) is null)
      {
        var companionChanged = !CompanionsEqual(x, observation);
        if (x.PendingRevisionId is not null || x.State != "present")
        {
          // A photo found again, or with a revision still pending, runs again so that a file beside it that was added,
          // changed or removed is read.
          Emit(new ScanDecision(
              x.PendingRevisionId is null ? ScanOutcome.FoundAgain : ScanOutcome.RetryPending,
              observation,
              x,
              SourceFolderId,
              FoundAgain: x.State != "present",
              Unfinished: companionChanged,
              CompanionChanged: companionChanged));
        }
        else if (FactsChanged(x, observation) || unfinished.Contains(x.Id) || companionChanged)
        {
          // A new file id, a case-only rename or a new cloud availability is recorded; a file its last import
          // left unfinished runs again, and so does one beside which a file the metadata reader takes values from
          // (XMP, Takeout JSON, osxphotos record, plist, AAE or meta/<stem>.json) was added, changed or removed.
          Emit(new ScanDecision(
              ScanOutcome.Unchanged,
              observation,
              x,
              SourceFolderId,
              Unfinished: unfinished.Contains(x.Id) || companionChanged,
              CompanionChanged: companionChanged));
        }
        else
        {
          // The common case: nothing is read and nothing is written.
          Tally.Unchanged++;
        }

        x.Settled = true;
        Apply(x, observation, "present");
        return;
      }
    }

    // Rules 2 and 3: the file id of another file copy on this volume, whose path no longer holds it.
    if (idsUsable && FindByFileId(observation, exclude: x) is { } y && !PathHoldsFileId(y, observation))
    {
      var sameFacts = y.Size == observation.Size && FileTimes.Equal(y.ModifiedTicks, observation.ModifiedTicks, scope.Location.FileSystem);
      if (sameFacts && (IdReliability == "strong" || HashEquals(observation, y)))
      {
        EmitMove(ScanOutcome.Moved, observation, y, x);
        return;
      }

      if (!sameFacts && IdReliability == "strong")
      {
        EmitMove(ScanOutcome.MovedChanged, observation, y, x);
        return;
      }
    }

    // Rules 4 and 6: a file copy that left its path has the same size (and time); the content hash decides at settle.
    var candidates = HashCandidates(observation, x);
    if (candidates.Count > 0 && !observation.CloudOnly)
    {
      if (x is not null)
      {
        x.Settled = true;
      }

      deferred.Add(new DeferredObservation(observation, x, candidates));
      return;
    }

    // Bytes that are not on this computer are read by nobody: reading them would download them. They come in, or are
    // found changed, at a scan after the user has them here.
    if (observation.CloudOnly)
    {
      if (x is not null)
      {
        x.Settled = true;
      }

      return;
    }

    // Rule 5: changed in place.
    if (x is not null)
    {
      EmitChanged(observation, x);
      return;
    }

    // Rule 7: new.
    EmitNew(observation);
  }

  private void EmitNew(ScanObservation observation)
  {
    if (Typed(observation) is not { } typed)
    {
      var reason = MediaContentCheck.DescribeNonMediaFile(observation.AbsolutePath, observation.Size);
      Emit(new ScanDecision(ScanOutcome.NotMedia, observation, null, SourceFolderId, NotMediaReason: reason));
      return;
    }

    observation = typed;
    var decision = new ScanDecision(
        ScanOutcome.New,
        observation,
        null,
        SourceFolderId,
        NewFileCopyId: $"file_copy_{Guid.NewGuid():N}",
        NewMinnexItemId: $"{MinnexItems.IdPrefix}{Guid.NewGuid():N}",
        NewRevisionId: $"{FileCopyRevisions.IdPrefix}{Guid.NewGuid():N}");
    var copy = new ScanCopy
    {
      Id = decision.NewFileCopyId!,
      SourceFolderId = SourceFolderId,
      RelativePath = observation.RelativePath,
      FolderKey = observation.FolderKey,
      NameKey = observation.NameKey,
      FileFormat = observation.FileFormat,
      MinnexItemId = decision.NewMinnexItemId!,
      State = "present",
      Size = observation.Size,
      ModifiedTicks = observation.ModifiedTicks,
      VolumeId = observation.VolumeId,
      FileId = observation.FileId,
      ActiveRevisionId = decision.NewRevisionId,
      Settled = true,
    };
    Track(copy);
    newCopies.Add((observation.NameKey, copy.Id));
    Emit(decision);
  }

  private void EmitChanged(ScanObservation observation, ScanCopy x)
  {
    // A stored file copy whose new content is not media gets its pending revision; its format becomes that of its name.
    observation = Typed(observation) ?? observation;
    x.FileFormat = observation.FileFormat;
    var foundAgain = x.State != "present";
    Emit(new ScanDecision(ScanOutcome.Changed, observation, x, SourceFolderId, NewRevisionId: $"{FileCopyRevisions.IdPrefix}{Guid.NewGuid():N}", FoundAgain: foundAgain));
    x.Settled = true;
    Apply(x, observation, "present");
  }

  private void EmitMove(ScanOutcome outcome, ScanObservation observation, ScanCopy y, ScanCopy? x)
  {
    if (outcome == ScanOutcome.MovedChanged)
    {
      observation = Typed(observation) ?? observation;
      y.FileFormat = observation.FileFormat;
    }

    string? displaced = null;
    if (x is not null && x.State == "present" && !ReferenceEquals(x, y))
    {
      x.Displaced = true;
      x.State = "missing";
      displaced = x.Id;
    }

    var companionChanged = outcome == ScanOutcome.Moved && !CompanionsEqual(y, observation);
    Emit(new ScanDecision(
        outcome,
        observation,
        y,
        SourceFolderId,
        NewRevisionId: outcome == ScanOutcome.MovedChanged ? $"{FileCopyRevisions.IdPrefix}{Guid.NewGuid():N}" : null,
        DisplacedCopyId: displaced,
        FoundAgain: y.State != "present",
        Unfinished: companionChanged,
        CompanionChanged: companionChanged));
    Untrack(y);
    y.SourceFolderId = SourceFolderId;
    y.RelativePath = observation.RelativePath;
    y.FolderKey = observation.FolderKey;
    y.NameKey = observation.NameKey;
    y.Displaced = false;
    y.Settled = true;
    Apply(y, observation, "present");
    Track(y);
  }

  /// <summary>Whether the files beside a stored file copy, as last seen, are the files beside the observed file.</summary>
  private static bool CompanionsEqual(ScanCopy copy, ScanObservation observation) =>
      string.Equals(copy.CompanionStamp, observation.CompanionStamp, StringComparison.Ordinal);

  /// <summary>
  /// The stamp of files beside an observed photo, plus the enclosing catalogue's record-file stamp when the photo
  /// sits inside a catalogue folder.
  /// </summary>
  private string? CompanionStampFor(string relativePath, string fileName, CompanionStamps stamps)
  {
    var fileStamp = stamps.For(fileName);
    var rootFolderName = CatalogueReaders.FolderName(scope.Location.RootPath, string.Empty);
    if (CatalogueReaders.Enclosing(relativePath, rootFolderName) is not { } enclosing)
    {
      return fileStamp;
    }

    var cataloguePart = $"catalogue={StampOfCatalogue(enclosing.CatalogueRelativePath, enclosing.Reader)}";
    return fileStamp is null ? cataloguePart : $"{fileStamp};{cataloguePart}";
  }

  /// <summary>Computes and caches the record-file stamp of one catalogue for the lifetime of this scan.</summary>
  private string StampOfCatalogue(string catalogueRelativePath, ICatalogueReader reader)
  {
    var key = PathKeys.Key(catalogueRelativePath, IgnoresCase);
    if (!catalogueStamps.TryGetValue(key, out var stamp))
    {
      var absolutePath = catalogueRelativePath.Length == 0
          ? scope.Location.RootPath
          : PathKeys.ToAbsolute(scope.Location.RootPath, catalogueRelativePath);
      stamp = CatalogueStamps.Of(reader, absolutePath);
      catalogueStamps[key] = stamp;
    }

    return stamp;
  }

  /// <summary>
  /// A dot-prefixed file (never an AppleDouble <c>._*</c> stub and never carrying <see cref="FileAttributes.Hidden"/>)
  /// with a discoverable media extension and a matched companion sidecar is imported even when hidden files are off.
  /// </summary>
  private static bool IsCompanionBackedDotMedia(
      FileSystemEntry entry,
      MediaFormatClassification? classification,
      CompanionStamps stamps) =>
      !entry.Attributes.HasFlag(FileAttributes.Hidden)
      && entry.Name.StartsWith('.')
      && !entry.Name.StartsWith("._", StringComparison.Ordinal)
      && classification?.IsDiscoverableMedia == true
      && stamps.For(entry.Name) is not null;

  /// <summary>
  /// The entries of the <c>meta</c> folder of a listed folder, where a lifelogging uploader keeps a file beside each photo;
  /// null when there is none or it cannot be listed completely.
  /// </summary>
  private IReadOnlyList<FileSystemEntry>? ListMetaFolder(string absoluteFolder, FolderListing listing, out string? metaFolderName)
  {
    var metaKey = PathKeys.Key(MetadataSidecarDetector.MetaFolderName, IgnoresCase);
    var meta = listing.Entries.FirstOrDefault(entry => entry.IsDirectory && string.Equals(PathKeys.Key(entry.Name, IgnoresCase), metaKey, StringComparison.Ordinal));
    if (meta is null)
    {
      metaFolderName = null;
      return null;
    }

    metaFolderName = meta.Name;
    var metaListing = FileSystemListing.List(Path.Combine(absoluteFolder, meta.Name));
    return metaListing.Complete ? metaListing.Entries : null;
  }

  /// <summary>
  /// The observation typed by its first bytes: with the format of its content when that is another media type, or null
  /// when it holds no photo or video. A file in the cloud is not read, and an empty file keeps the type of its name.
  /// </summary>
  private ScanObservation? Typed(ScanObservation observation)
  {
    if (observation.CloudOnly || observation.Size == 0)
    {
      return observation;
    }

    var verdict = contentCheck.Check(observation.AbsolutePath, observation.FileFormat);
    return verdict.Match switch
    {
      MediaContentMatch.OtherMedia => observation with { FileFormat = verdict.FileFormat! },
      MediaContentMatch.NotMedia => null,
      _ => observation,
    };
  }

  private void Emit(ScanDecision decision)
  {
    // An unchanged, found-again, retried or moved file is not read: its discovered file and work item carry the stored
    // format, not the format of its name.
    if (decision is { Copy: { } copy, Observation: { } observation, Outcome: not (ScanOutcome.Changed or ScanOutcome.MovedChanged) }
        && !string.Equals(observation.FileFormat, copy.FileFormat, StringComparison.Ordinal))
    {
      decision = decision with { Observation = observation with { FileFormat = copy.FileFormat } };
    }

    Tally.Add(decision);
    decide(decision);
  }

  /// <summary>A seed from a path, the same in every process (string hash codes are not).</summary>
  private static int StableSeed(string path)
  {
    var hash = 2166136261u;
    foreach (var character in path)
    {
      hash = (hash ^ char.ToUpperInvariant(character)) * 16777619u;
    }

    return (int)(hash & 0x7fffffff);
  }

  /// <summary>
  /// X of the rules: the present file copy at the path key, else the most recently missing one.
  /// A replaced file copy is never X.
  /// </summary>
  private static ScanCopy? FindX(Dictionary<string, List<ScanCopy>> stored, string nameKey)
  {
    if (!stored.TryGetValue(nameKey, out var list))
    {
      return null;
    }

    return list.FirstOrDefault(copy => copy.State == "present" && !copy.Settled)
        ?? list.Where(copy => copy.State == "missing" && !copy.Settled && !copy.Displaced)
            .OrderByDescending(copy => copy.StateChangedAt, StringComparer.Ordinal)
            .FirstOrDefault();
  }

  /// <summary>The file copy other than <paramref name="exclude"/> that has the observation's file id on its volume.</summary>
  private ScanCopy? FindByFileId(ScanObservation observation, ScanCopy? exclude)
  {
    var matches = Read(connection =>
    {
      using var command = connection.CreateCommand();
      command.CommandText = $"SELECT {CopyColumns} FROM file_copies AS c WHERE c.fs_volume_id = $volumeId AND c.fs_file_id = $fileId AND c.state <> 'replaced';";
      command.Parameters.AddWithValue("$volumeId", observation.VolumeId);
      command.Parameters.AddWithValue("$fileId", observation.FileId);
      return ReadCopies(command)
          .Where(copy => !ReferenceEquals(copy, exclude) && copy.Id != exclude?.Id)
          .Where(copy => string.Equals(copy.FileId, observation.FileId, StringComparison.Ordinal) && string.Equals(copy.VolumeId, observation.VolumeId, StringComparison.Ordinal))
          .ToArray();
    });

    // A copy that this scan already found at its path holds the file there: the observation is a hard link to it.
    return matches.FirstOrDefault(copy => !(copy.Settled && copy.State == "present"));
  }

  /// <summary>Whether a file copy's own path still holds the observation's file id.</summary>
  private bool PathHoldsFileId(ScanCopy copy, ScanObservation observation)
  {
    if (AbsolutePathOf(copy) is not { } path)
    {
      return false;
    }

    return FileSystemListing.ReadFileId(path) is { FileId: { } fileId } found
        && string.Equals(fileId, observation.FileId, StringComparison.Ordinal)
        && string.Equals(found.VolumeId, observation.VolumeId, StringComparison.Ordinal);
  }

  /// <summary>
  /// Candidates of rules 4 and 6: file copies with the observation's size, missing or whose path no
  /// longer holds a file with their size and time, in a connected source folder. Rule 4 needs the
  /// same modification time as well; rule 6 needs no X. The file copies of one size are read once
  /// per scan and each path is checked once, so many files of one size cost one pass each.
  /// </summary>
  private List<ScanCopy> HashCandidates(ScanObservation observation, ScanCopy? x)
  {
    if (!copiesBySize.TryGetValue(observation.Size, out var sameSize))
    {
      sameSize = Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {CopyColumns} FROM file_copies AS c WHERE c.size = $size AND c.state <> 'replaced' AND c.rowid <= $lastCopy;";
        command.Parameters.AddWithValue("$size", observation.Size);
        command.Parameters.AddWithValue("$lastCopy", lastCopyBeforeScan);
        return ReadCopies(command);
      });
      copiesBySize[observation.Size] = sameSize;
    }

    var candidates = new List<ScanCopy>();
    foreach (var copy in sameSize)
    {
      // A copy this scan moved may have taken another size; it is settled and present.
      if (copy.Id == x?.Id || (copy.Settled && copy.State == "present") || copy.Size != observation.Size)
      {
        continue;
      }

      var sameTime = FileTimes.Equal(copy.ModifiedTicks, observation.ModifiedTicks, scope.Location.FileSystem);
      if (x is not null && !sameTime)
      {
        // Rule 6 applies only without X; rule 4 needs the same time.
        continue;
      }

      if (copy.State == "missing" || copy.Displaced || !PathHoldsFacts(copy))
      {
        candidates.Add(copy);
      }
    }

    return candidates;
  }

  /// <summary>
  /// Whether a present file copy's path still holds a file with its size and time. For a folder
  /// this scan listed the walk knows: a copy it did not settle there is gone. Other paths are
  /// checked once per scan.
  /// </summary>
  private bool PathHoldsFacts(ScanCopy copy)
  {
    if (copy.SourceFolderId == SourceFolderId && listedFolders.Contains(copy.FolderKey))
    {
      return false;
    }

    if (pathHoldsFacts.TryGetValue(copy.Id, out var holds))
    {
      return holds;
    }

    if (AbsolutePathOf(copy) is not { } path)
    {
      // Not in a connected source folder on this host: not a candidate.
      holds = true;
    }
    else
    {
      var file = new FileInfo(path);
      holds = file.Exists && file.Length == copy.Size && FileTimes.Equal(FileTimes.ToTicks(file.LastWriteTimeUtc), copy.ModifiedTicks, scope.Location.FileSystem);
    }

    pathHoldsFacts[copy.Id] = holds;
    return holds;
  }

  private string? AbsolutePathOf(ScanCopy copy)
  {
    if (copy.SourceFolderId == SourceFolderId)
    {
      return PathKeys.ToAbsolute(scope.Location.RootPath, copy.RelativePath);
    }

    return locations.TryGetValue(copy.SourceFolderId, out var location) && Directory.Exists(location.RootPath)
        ? PathKeys.ToAbsolute(location.RootPath, copy.RelativePath)
        : null;
  }

  private bool HashEquals(ScanObservation observation, ScanCopy copy)
  {
    var lastHash = LastContentHash(copy);
    return lastHash is not null && hashFile(observation.AbsolutePath) is { } hash && string.Equals(Convert.ToHexStringLower(hash), lastHash, StringComparison.Ordinal);
  }

  /// <summary>The content hash of a file copy's active revision, or of its newest fully hashed revision.</summary>
  private string? LastContentHash(ScanCopy copy)
  {
    if (lastHashes.TryGetValue(copy.Id, out var cached))
    {
      return cached;
    }

    var hash = Read(connection =>
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT f.content_hash_hex
          FROM file_copy_revisions AS r
          JOIN fingerprints AS f ON f.revision_id = r.id AND f.hash_status = 'complete'
          WHERE r.file_copy_id = $fileCopyId AND r.state IN ('active', 'superseded')
          ORDER BY r.state = 'active' DESC, r.seq DESC
          LIMIT 1;
          """;
      command.Parameters.AddWithValue("$fileCopyId", copy.Id);
      return command.ExecuteScalar() as string;
    });
    lastHashes[copy.Id] = hash;
    return hash;
  }

  /// <summary>
  /// Settles the scope once every folder was listed: pairs the observations that wait for their content
  /// hash, marks the file copies that are gone as missing, and records
  /// rename candidates.
  /// </summary>
  private void Settle()
  {
    SettleDeferred();

    foreach (var copy in notObserved)
    {
      ThrowIfCancelled();
      if (!copy.Settled && copy.State == "present" && AbsolutePathOf(copy) is { } path && !File.Exists(path))
      {
        MarkMissing(copy);
      }
    }

    foreach (var copy in copies.Values.Where(copy => copy.Displaced && !copy.Settled).ToArray())
    {
      MarkMissing(copy);
    }

    SettleUnlistedFolders();

    foreach (var (storedKey, (storedPath, storedKind, _)) in storedCatalogues)
    {
      if (seenCatalogueKeys.Contains(storedKey))
      {
        continue;
      }

      var parentFolder = storedPath.Length == 0
          ? string.Empty
          : storedPath.LastIndexOf('/') is var slash and > 0 ? storedPath[..slash] : string.Empty;
      var parentKey = PathKeys.Key(parentFolder, IgnoresCase);
      if (listedFolders.Contains(parentKey) && !Directory.Exists(PathKeys.ToAbsolute(scope.Location.RootPath, storedPath)))
      {
        Emit(new ScanDecision(
            ScanOutcome.CatalogueGone,
            null,
            null,
            SourceFolderId,
            CatalogueRelativePath: storedPath,
            CatalogueKind: storedKind));
      }
    }

    // Rule 6b: each file copy that became missing is the rename candidate of at most one new file
    // copy with the same name key, taken in ordinal order of their paths.
    var candidates = new List<(string, string)>();
    var taken = new HashSet<string>(StringComparer.Ordinal);
    foreach (var created in newCopies.OrderBy(created => copies[created.FileCopyId].RelativePath, StringComparer.Ordinal))
    {
      var missing = becameMissing
          .Where(copy => !taken.Contains(copy.Id) && string.Equals(copy.NameKey, created.NameKey, StringComparison.Ordinal))
          .OrderBy(copy => copy.RelativePath, StringComparer.Ordinal)
          .FirstOrDefault();
      if (missing is not null)
      {
        taken.Add(missing.Id);
        candidates.Add((created.FileCopyId, missing.Id));
      }
    }

    RenameCandidates = candidates;
  }

  /// <summary>
  /// Hashes the observations that have candidates and pairs them with the candidates whose last
  /// content hash is equal: pairs with the same name key first, then the rest in ordinal order of
  /// the previous and the observed relative path. Each observation and each file copy is used once.
  /// </summary>
  private void SettleDeferred()
  {
    if (deferred.Count == 0)
    {
      return;
    }

    var hashed = new List<(DeferredObservation Deferred, string Hash)>();
    foreach (var item in deferred)
    {
      ThrowIfCancelled();
      var hash = hashFile(item.Observation.AbsolutePath);
      if (hash is null)
      {
        // The file vanished after it was listed: it is neither new nor an error.
        Tally.Vanished++;
        if (item.X is not null)
        {
          item.X.Settled = false;
        }

        continue;
      }

      hashed.Add((item, Convert.ToHexStringLower(hash)));
    }

    var paired = new HashSet<DeferredObservation>();
    var used = new HashSet<string>(StringComparer.Ordinal);
    foreach (var group in hashed.GroupBy(entry => entry.Hash, StringComparer.Ordinal))
    {
      var observations = group.Select(entry => entry.Deferred).ToArray();
      // A candidate that the walk found at a path after it was named, such as a missing file copy
      // found again or a file the walk reached later in its folder, holds its file: it is not moved.
      var candidates = observations
          .SelectMany(entry => entry.Candidates)
          .DistinctBy(candidate => candidate.Id)
          .Where(candidate => !(candidate.Settled && candidate.State == "present"))
          .Where(candidate => string.Equals(LastContentHash(candidate), group.Key, StringComparison.Ordinal))
          .ToArray();
      var pairs = new List<(DeferredObservation Observation, ScanCopy Copy)>();
      foreach (var observation in observations.OrderBy(entry => entry.Observation.RelativePath, StringComparer.Ordinal))
      {
        var sameName = candidates
            .Where(candidate => !used.Contains(candidate.Id) && string.Equals(candidate.NameKey, observation.Observation.NameKey, StringComparison.Ordinal))
            .OrderBy(candidate => candidate.RelativePath, StringComparer.Ordinal)
            .FirstOrDefault();
        if (sameName is not null)
        {
          used.Add(sameName.Id);
          paired.Add(observation);
          pairs.Add((observation, sameName));
        }
      }

      var remainingCandidates = candidates.Where(candidate => !used.Contains(candidate.Id)).OrderBy(candidate => candidate.RelativePath, StringComparer.Ordinal).ToArray();
      var remainingObservations = observations.Where(entry => !paired.Contains(entry)).OrderBy(entry => entry.Observation.RelativePath, StringComparer.Ordinal).ToArray();
      for (var index = 0; index < Math.Min(remainingCandidates.Length, remainingObservations.Length); index++)
      {
        used.Add(remainingCandidates[index].Id);
        paired.Add(remainingObservations[index]);
        pairs.Add((remainingObservations[index], remainingCandidates[index]));
      }

      foreach (var (observation, copy) in pairs.OrderBy(pair => pair.Observation.Observation.RelativePath, StringComparer.Ordinal))
      {
        EmitMove(ScanOutcome.Moved, observation.Observation, copy, observation.X);
      }
    }

    // What no candidate took is changed in place when a file copy holds its path, and new otherwise.
    foreach (var (item, _) in hashed.Where(entry => !paired.Contains(entry.Deferred)))
    {
      if (item.X is { Displaced: false } x)
      {
        EmitChanged(item.Observation, x);
      }
      else
      {
        EmitNew(item.Observation);
      }
    }
  }

  /// <summary>
  /// File copies in folders of the scope that were not listed: those whose folder is gone, and
  /// whose nearest existing ancestor was listed completely, are missing; the others are not checked.
  /// Discovers distinct folders via an index skip-scan on <c>idx_file_copies_present_path</c> and
  /// loads only gone folders in bounded chunks on short-lived read connections.
  /// </summary>
  private void SettleUnlistedFolders()
  {
    var rootKey = PathKeys.Key(scope.RelativeRoot, IgnoresCase);
    var folderGone = new Dictionary<string, bool>(StringComparer.Ordinal);
    var candidateFolders = DiscoverPresentFoldersInScope(rootKey);

    foreach (var (folderKey, sampleRelativePath) in candidateFolders)
    {
      ThrowIfCancelled();
      if (listedFolders.Contains(folderKey) || unlistedFolders.Contains(folderKey))
      {
        continue;
      }

      if (!folderGone.TryGetValue(folderKey, out var gone))
      {
        gone = IsGoneBelowListedFolder(sampleRelativePath);
        folderGone[folderKey] = gone;
      }

      if (!gone)
      {
        continue;
      }

      string? afterName = null;
      while (true)
      {
        ThrowIfCancelled();
        var chunk = Read(connection =>
        {
          using var command = connection.CreateCommand();
          command.CommandText = afterName is null
              ? $"""
                SELECT {CopyColumns}
                FROM file_copies AS c
                WHERE c.source_folder_id = $sourceFolderId AND c.folder_key = $folderKey AND c.state = 'present'
                ORDER BY c.name_key
                LIMIT $limit;
                """
              : $"""
                SELECT {CopyColumns}
                FROM file_copies AS c
                WHERE c.source_folder_id = $sourceFolderId AND c.folder_key = $folderKey AND c.state = 'present'
                  AND c.name_key > $afterName
                ORDER BY c.name_key
                LIMIT $limit;
                """;
          command.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);
          command.Parameters.AddWithValue("$folderKey", folderKey);
          command.Parameters.AddWithValue("$limit", ReadChunkSize);
          if (afterName is not null)
          {
            command.Parameters.AddWithValue("$afterName", afterName);
          }

          return ReadCopies(command);
        });
        if (chunk.Count == 0)
        {
          break;
        }

        foreach (var copy in chunk)
        {
          ThrowIfCancelled();
          if (!copy.Settled && !copy.Displaced && copy.State == "present")
          {
            MarkMissing(copy);
          }
        }

        if (chunk.Count < ReadChunkSize)
        {
          break;
        }

        afterName = chunk[^1].NameKey;
      }
    }

    // A recorded file that holds no photo or video, in a folder that is gone below a folder this scan listed.
    foreach (var (folderKey, rows) in notMedia)
    {
      if (listedFolders.Contains(folderKey) || unlistedFolders.Contains(folderKey))
      {
        continue;
      }

      foreach (var row in rows.Values)
      {
        ThrowIfCancelled();
        if (!folderGone.TryGetValue(folderKey, out var gone))
        {
          gone = IsGoneBelowListedFolder(row.RelativePath);
          folderGone[folderKey] = gone;
        }

        if (gone)
        {
          Emit(new ScanDecision(ScanOutcome.NotMediaGone, null, null, SourceFolderId, NotMedia: row));
        }
      }
    }
  }

  /// <summary>
  /// Distinct <c>folder_key</c> values in scope that have at least one present file copy, each with one
  /// sample relative path, found via O(distinct folders) index skip-scan probes on short-lived read connections.
  /// </summary>
  private List<(string FolderKey, string SampleRelativePath)> DiscoverPresentFoldersInScope(string rootKey)
  {
    var folders = new List<(string FolderKey, string SampleRelativePath)>();
    if (rootKey.Length == 0)
    {
      string? afterFolder = null;
      var hasMore = true;
      while (hasMore)
      {
        ThrowIfCancelled();
        Read(connection =>
        {
          using var first = connection.CreateCommand();
          first.CommandText = """
              SELECT folder_key, relative_path
              FROM file_copies INDEXED BY idx_file_copies_present_path
              WHERE source_folder_id = $sourceFolderId AND state = 'present'
              ORDER BY folder_key
              LIMIT 1;
              """;
          first.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);

          using var next = connection.CreateCommand();
          next.CommandText = """
              SELECT folder_key, relative_path
              FROM file_copies INDEXED BY idx_file_copies_present_path
              WHERE source_folder_id = $sourceFolderId AND state = 'present' AND folder_key > $afterFolder
              ORDER BY folder_key
              LIMIT 1;
              """;
          next.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);
          var afterParam = next.Parameters.Add("$afterFolder", SqliteType.Text);
          next.Prepare();

          for (var probed = 0; probed < FolderProbeBatchSize; probed++)
          {
            SqliteCommand probe;
            if (afterFolder is null)
            {
              probe = first;
            }
            else
            {
              afterParam.Value = afterFolder;
              probe = next;
            }

            using var reader = probe.ExecuteReader();
            if (!reader.Read())
            {
              hasMore = false;
              break;
            }

            afterFolder = reader.GetString(0);
            folders.Add((afterFolder, reader.GetString(1)));
          }
        });
      }

      return folders;
    }

    Read(connection =>
    {
      using var exact = connection.CreateCommand();
      exact.CommandText = """
          SELECT folder_key, relative_path
          FROM file_copies INDEXED BY idx_file_copies_present_path
          WHERE source_folder_id = $sourceFolderId AND folder_key = $rootKey AND state = 'present'
          LIMIT 1;
          """;
      exact.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);
      exact.Parameters.AddWithValue("$rootKey", rootKey);
      using var reader = exact.ExecuteReader();
      if (reader.Read())
      {
        folders.Add((reader.GetString(0), reader.GetString(1)));
      }
    });

    var afterSubfolder = rootKey + "/";
    var upperBound = rootKey + "0";
    var moreSubfolders = true;
    while (moreSubfolders)
    {
      ThrowIfCancelled();
      Read(connection =>
      {
        using var next = connection.CreateCommand();
        next.CommandText = """
            SELECT folder_key, relative_path
            FROM file_copies INDEXED BY idx_file_copies_present_path
            WHERE source_folder_id = $sourceFolderId AND state = 'present'
              AND folder_key > $afterFolder AND folder_key < $upperBound
            ORDER BY folder_key
            LIMIT 1;
            """;
        next.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);
        var afterParam = next.Parameters.Add("$afterFolder", SqliteType.Text);
        next.Parameters.AddWithValue("$upperBound", upperBound);
        next.Prepare();

        for (var probed = 0; probed < FolderProbeBatchSize; probed++)
        {
          afterParam.Value = afterSubfolder;
          using var reader = next.ExecuteReader();
          if (!reader.Read())
          {
            moreSubfolders = false;
            break;
          }

          afterSubfolder = reader.GetString(0);
          folders.Add((afterSubfolder, reader.GetString(1)));
        }
      });
    }

    return folders;
  }

  /// <summary>Reads the recorded files of the source folder that hold no photo or video, once for the scan.</summary>
  private void LoadNotMedia()
  {
    Read(connection =>
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT folder_key, name_key, relative_path, size, modified_time, reason FROM not_media_files WHERE source_folder_id = $sourceFolderId;";
      command.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var row = new NotMediaFile(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? string.Empty : reader.GetString(5));
        if (!notMedia.TryGetValue(row.FolderKey, out var folder))
        {
          folder = new Dictionary<string, NotMediaFile>(StringComparer.Ordinal);
          notMedia[row.FolderKey] = folder;
        }

        folder[row.NameKey] = row;
      }
    });
  }

  /// <summary>
  /// True when the file's folder no longer exists and the folder above the gone part was listed
  /// completely in this scan. A folder that exists but was not listed, or one
  /// outside the scope, is not checked.
  /// </summary>
  private bool IsGoneBelowListedFolder(string relativePath)
  {
    var rootKey = PathKeys.Key(scope.RelativeRoot, IgnoresCase);
    var current = PathKeys.Split(relativePath).Folder;
    while (true)
    {
      var key = PathKeys.Key(current, IgnoresCase);
      if (key == rootKey || !PathKeys.IsAtOrBelow(key, rootKey) || unlistedFolders.Contains(key) || Directory.Exists(PathKeys.ToAbsolute(scope.Location.RootPath, current)))
      {
        return false;
      }

      var parent = PathKeys.Split(current).Folder;
      if (listedFolders.Contains(PathKeys.Key(parent, IgnoresCase)))
      {
        return true;
      }

      current = parent;
    }
  }

  private void MarkMissing(ScanCopy copy)
  {
    if (copy.Settled && copy.State == "present")
    {
      return;
    }

    copy.State = "missing";
    copy.Settled = true;
    becameMissing.Add(copy);
    Emit(new ScanDecision(ScanOutcome.Missing, null, copy, copy.SourceFolderId));
  }

  /// <summary>The stored file copies of one folder, keyed by name key: present and absent, with this scan's decisions applied.</summary>
  private Dictionary<string, List<ScanCopy>> LoadFolder(string folderKey)
  {
    // Read present and absent rows in bounded keyset chunks on short-lived read connections so flat folders
    // with hundreds of thousands of files never pin the WAL read mark across one long query.
    string? afterPresentName = null;
    while (true)
    {
      ThrowIfCancelled();
      var count = Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = afterPresentName is null
            ? $"""
              SELECT {CopyColumns} FROM file_copies AS c
              WHERE c.source_folder_id = $sourceFolderId AND c.folder_key = $folderKey AND c.state = 'present'
              ORDER BY c.name_key
              LIMIT $limit;
              """
            : $"""
              SELECT {CopyColumns} FROM file_copies AS c
              WHERE c.source_folder_id = $sourceFolderId AND c.folder_key = $folderKey AND c.state = 'present'
                AND c.name_key > $afterName
              ORDER BY c.name_key
              LIMIT $limit;
              """;
        command.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);
        command.Parameters.AddWithValue("$folderKey", folderKey);
        command.Parameters.AddWithValue("$limit", ReadChunkSize);
        if (afterPresentName is not null)
        {
          command.Parameters.AddWithValue("$afterName", afterPresentName);
        }

        var rows = ReadCopies(command);
        if (rows.Count > 0)
        {
          afterPresentName = rows[^1].NameKey;
        }

        return rows.Count;
      });
      if (count < ReadChunkSize)
      {
        break;
      }
    }

    string? afterAbsentName = null;
    long afterAbsentRowId = 0;
    while (true)
    {
      ThrowIfCancelled();
      var count = Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = afterAbsentName is null
            ? $"""
              SELECT {CopyColumns}, c.rowid FROM file_copies AS c
              WHERE c.source_folder_id = $sourceFolderId AND c.folder_key = $folderKey AND c.state <> 'present'
              ORDER BY c.name_key, c.rowid
              LIMIT $limit;
              """
            : $"""
              SELECT {CopyColumns}, c.rowid FROM file_copies AS c
              WHERE c.source_folder_id = $sourceFolderId AND c.folder_key = $folderKey AND c.state <> 'present'
                AND (c.name_key > $afterName OR (c.name_key = $afterName AND c.rowid > $afterRowId))
              ORDER BY c.name_key, c.rowid
              LIMIT $limit;
              """;
        command.Parameters.AddWithValue("$sourceFolderId", SourceFolderId);
        command.Parameters.AddWithValue("$folderKey", folderKey);
        command.Parameters.AddWithValue("$limit", ReadChunkSize);
        if (afterAbsentName is not null)
        {
          command.Parameters.AddWithValue("$afterName", afterAbsentName);
          command.Parameters.AddWithValue("$afterRowId", afterAbsentRowId);
        }

        var readCount = 0;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          readCount++;
          var copy = ReadOneCopy(reader);
          afterAbsentName = copy.NameKey;
          afterAbsentRowId = reader.GetInt64(17);
        }

        return readCount;
      });
      if (count < ReadChunkSize)
      {
        break;
      }
    }

    return FolderMapFor(SourceFolderId, folderKey);
  }

  private void Read(Action<SqliteConnection> action)
  {
    using var connection = openRead();
    action(connection);
  }

  private T Read<T>(Func<SqliteConnection, T> action)
  {
    using var connection = openRead();
    return action(connection);
  }

  /// <summary>
  /// Reads file copies, returning for each the scan's own object: a file copy this scan already
  /// knows keeps what the scan decided, which the database may not show yet.
  /// </summary>
  private List<ScanCopy> ReadCopies(SqliteCommand command)
  {
    var result = new List<ScanCopy>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      result.Add(ReadOneCopy(reader));
    }

    return result;
  }

  private ScanCopy ReadOneCopy(SqliteDataReader reader)
  {
    var id = reader.GetString(0);
    if (copies.TryGetValue(id, out var known))
    {
      return known;
    }

    var copy = new ScanCopy
    {
      Id = id,
      SourceFolderId = reader.GetString(1),
      RelativePath = reader.GetString(2),
      FolderKey = reader.GetString(3),
      NameKey = reader.GetString(4),
      FileFormat = reader.GetString(5),
      MinnexItemId = reader.GetString(6),
      State = reader.GetString(7),
      Size = reader.GetInt64(8),
      ModifiedTicks = reader.GetInt64(9),
      VolumeId = reader.IsDBNull(10) ? null : reader.GetString(10),
      FileId = reader.IsDBNull(11) ? null : reader.GetString(11),
      ActiveRevisionId = reader.IsDBNull(12) ? null : reader.GetString(12),
      StateChangedAt = reader.GetString(13),
      Availability = reader.GetString(14),
      PendingRevisionId = reader.IsDBNull(15) ? null : reader.GetString(15),
      CompanionStamp = reader.IsDBNull(16) ? null : reader.GetString(16),
    };
    Track(copy);
    return copy;
  }

  private void Track(ScanCopy copy)
  {
    copies[copy.Id] = copy;
    var map = FolderMapFor(copy.SourceFolderId, copy.FolderKey);
    if (!map.TryGetValue(copy.NameKey, out var list))
    {
      list = new List<ScanCopy>();
      map[copy.NameKey] = list;
    }

    if (!list.Contains(copy))
    {
      list.Add(copy);
    }
  }

  private void Untrack(ScanCopy copy)
  {
    var map = FolderMapFor(copy.SourceFolderId, copy.FolderKey);
    if (map.TryGetValue(copy.NameKey, out var list))
    {
      list.Remove(copy);
    }
  }

  private Dictionary<string, List<ScanCopy>> FolderMapFor(string sourceFolderId, string folderKey)
  {
    var mapKey = $"{sourceFolderId}\n{folderKey}";
    if (!folderCopies.TryGetValue(mapKey, out var map))
    {
      map = new Dictionary<string, List<ScanCopy>>(StringComparer.Ordinal);
      folderCopies[mapKey] = map;
    }

    return map;
  }

  private static bool FactsChanged(ScanCopy copy, ScanObservation observation) =>
      (observation.FileId is not null && !string.Equals(copy.FileId, observation.FileId, StringComparison.Ordinal))
      || (observation.VolumeId is not null && !string.Equals(copy.VolumeId, observation.VolumeId, StringComparison.Ordinal))
      || !string.Equals(copy.RelativePath, observation.RelativePath, StringComparison.Ordinal)
      || !string.Equals(copy.Availability, observation.CloudOnly ? "cloud_only" : "local", StringComparison.Ordinal);

  private static void Apply(ScanCopy copy, ScanObservation observation, string state)
  {
    copy.State = state;
    copy.Size = observation.Size;
    copy.ModifiedTicks = observation.ModifiedTicks;
    copy.FileId = observation.FileId ?? copy.FileId;
    copy.VolumeId = observation.VolumeId ?? copy.VolumeId;
    copy.Availability = observation.CloudOnly ? "cloud_only" : "local";
    copy.CompanionStamp = observation.CompanionStamp;
  }

  /// <summary>A link into another source folder's root is not followed, so one file never becomes two file copies that way.</summary>
  private bool LinksIntoAnotherSourceFolder(FileSystemEntry entry, string absoluteFolder)
  {
    if (!entry.IsLink)
    {
      return false;
    }

    try
    {
      var target = new DirectoryInfo(Path.Combine(absoluteFolder, entry.Name)).ResolveLinkTarget(returnFinalTarget: true);
      if (target is null)
      {
        return true;
      }

      return locations.Values.Any(location => location.SourceFolderId != SourceFolderId
          && sourceFolders.ContainsKey(location.SourceFolderId)
          && SourceFolders.RelativeTo(location.RootPath, target.FullName) is not null);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return true;
    }
  }

  /// <summary>The facts of a linked file's target; null when the target is missing or unreadable.</summary>
  private static FileSystemEntry? FollowFileLink(string path, FileSystemEntry link)
  {
    try
    {
      var target = new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) as FileInfo;
      if (target is null || !target.Exists)
      {
        return null;
      }

      return link with
      {
        Size = target.Length,
        ModifiedTicks = FileTimes.ToTicks(target.LastWriteTimeUtc),
        CreatedTicks = FileTimes.ToTicks(target.CreationTimeUtc),
        Attributes = target.Attributes,
        ReparseTag = 0,
        FileId = null,
      };
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  private static bool IsValidName(string name)
  {
    try
    {
      _ = StrictUtf8.GetByteCount(name);
      return true;
    }
    catch (EncoderFallbackException)
    {
      return false;
    }
  }

  private void ThrowIfCancelled()
  {
    if (cancellationRequested())
    {
      throw new OperationCanceledException("The scan was cancelled.");
    }
  }

  private sealed record DeferredObservation(ScanObservation Observation, ScanCopy? X, IReadOnlyList<ScanCopy> Candidates);
}
