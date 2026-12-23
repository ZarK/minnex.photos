using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>Watched folders: when a folder is looked at, and when that starts a scan.</summary>
internal static class FolderWatchingTests
{
  public static async Task RunAsync()
  {
    OnlyOnlineOnlyFilesCountAsInTheCloud();
    await ALiveFolderIsScannedOnceItIsQuietAsync();
    await ATimedFolderIsScannedWhenDueAndOnlyWhenItChangedAsync();
    await AScanThatCannotStartIsAskedForAgainAsync();
    await NothingWatchesAFolderUnlessAskedAsync();
    await AFolderThatNeverRestsIsStillLookedAtAsync();
    await OnlyPhotosAndVideosCountAsChangesAsync();
    await AFileInPicasaOriginalsCountsAsAChangeAsync();
    await AFileInAPreviewStoreStartsNoScanAsync();
    await AFileInALibraryPreviewFolderStartsNoScanAsync();
    await AFolderWithTheHiddenAttributeStartsNoScanAsync();
    await AChangedPlistStartsOneScanAsync();
    await AChangedLibraryDatabaseStartsOneScanAsync();
    ANetworkPathIsNotWatchedLive();
  }

  private static void OnlyOnlineOnlyFilesCountAsInTheCloud()
  {
    const uint CloudTag = 0x9000601A;
    Require(!Entry(CloudTag, FileAttributes.Normal).IsCloudPlaceholder, "A file the sync client has downloaded keeps its tag and is on this device.");
    Require(Entry(CloudTag, (FileAttributes)0x00400000).IsCloudPlaceholder, "Recall on data access: reading it downloads it.");
    Require(Entry(CloudTag, (FileAttributes)0x00040000).IsCloudPlaceholder, "Recall on open: reading it downloads it.");
    Require(Entry(0, FileAttributes.Offline).IsCloudPlaceholder, "An offline file is not on this device.");
    Require(!Entry(0, FileAttributes.Normal).IsCloudPlaceholder, "A plain file is on this device.");
  }

  private static FileSystemEntry Entry(uint tag, FileAttributes attributes) => new("a.jpg", false, 1, 1, null, attributes, tag, null);

  private static async Task ALiveFolderIsScannedOnceItIsQuietAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    watching.Set(Library.Source, WatchEvery.Live);
    await watching.LookAsync();
    Require(library.Scans == 1, "The first look scans the folder.");

    library.File("new.jpg");
    await WaitUntilAsync(() => library.Reported(watching));
    await watching.LookAsync();
    Require(library.Scans == 1, "A change that has just come waits for the folder to be quiet.");
    library.Clock.Advance(FolderWatching.Quiet);
    await watching.LookAsync();
    Require(library.Scans == 2, "A quiet folder that changed is scanned.");
    await watching.LookAsync();
    Require(library.Scans == 2, "Nothing has happened since.");

    library.Clock.Advance(FolderWatching.LiveCheck);
    await watching.LookAsync();
    Require(library.Scans == 2, "The look now and then starts nothing when the folder is as it was.");
  }

  private static async Task ATimedFolderIsScannedWhenDueAndOnlyWhenItChangedAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    watching.Set(Library.Source, WatchEvery.Daily);
    await watching.LookAsync();
    Require(library.Scans == 1, "The first look scans the folder.");

    library.File("new.jpg");
    library.Clock.Advance(TimeSpan.FromHours(23));
    await watching.LookAsync();
    Require(library.Scans == 1, "A daily folder waits for its day.");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "A day later the new file is found.");
    library.Clock.Advance(TimeSpan.FromDays(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "A day without changes starts nothing.");

    File.Delete(Path.Combine(library.Folder, "new.jpg"));
    library.Clock.Advance(TimeSpan.FromDays(1));
    await watching.LookAsync();
    Require(library.Scans == 3, "A file that went is a change too.");
  }

  private static async Task AFolderThatNeverRestsIsStillLookedAtAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    watching.Set(Library.Source, WatchEvery.Live);
    await watching.LookAsync();
    await watching.LookAsync();
    library.File("b.jpg");
    await WaitUntilAsync(() => library.Reported(watching));
    library.Clock.Advance(FolderWatching.LiveCheck);
    library.File("c.jpg");
    await watching.LookAsync();
    Require(library.Scans == 2, "A change every few seconds does not hold back the look now and then.");
  }

  private static async Task OnlyPhotosAndVideosCountAsChangesAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    watching.Set(Library.Source, WatchEvery.Hourly);
    await watching.LookAsync();
    await watching.LookAsync();
    library.File("notes.txt");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 1, "A document in the folder starts no scan.");
  }

  private static async Task AFileInPicasaOriginalsCountsAsAChangeAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    watching.Set(Library.Source, WatchEvery.Hourly);
    await watching.LookAsync();
    await watching.LookAsync();
    library.File(".picasaoriginals/b.jpg");
    if (OperatingSystem.IsWindows())
    {
      var originals = new DirectoryInfo(Path.Combine(library.Folder, ".picasaoriginals"));
      originals.Attributes |= FileAttributes.Hidden;
    }

    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "A new photo in Picasa's originals, a hidden folder, starts a scan.");
  }

  /// <summary>
  /// On Windows, a folder or file with the hidden or system attribute and no leading dot is left out of the watch and of
  /// the plan of what an import would read, as the scan leaves it out; Picasa's originals with the attribute are in.
  /// </summary>
  private static async Task AFolderWithTheHiddenAttributeStartsNoScanAsync()
  {
    if (!OperatingSystem.IsWindows())
    {
      return;
    }

    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    library.File(".picasaoriginals/b.jpg");
    library.File("Private/c.jpg");
    library.File("System/d.jpg");
    library.File("e.jpg");
    new DirectoryInfo(Path.Combine(library.Folder, ".picasaoriginals")).Attributes |= FileAttributes.Hidden;
    new DirectoryInfo(Path.Combine(library.Folder, "Private")).Attributes |= FileAttributes.Hidden;
    new DirectoryInfo(Path.Combine(library.Folder, "System")).Attributes |= FileAttributes.System;
    System.IO.File.SetAttributes(Path.Combine(library.Folder, "e.jpg"), FileAttributes.Hidden);

    var (plan, _, _) = await watching.PlanAsync(library.Folder);
    Require(plan.Read.Files + plan.Settling.Files == 2, $"The plan counts a.jpg and Picasa's originals only; got {plan.Read.Files + plan.Settling.Files}.");

    watching.Set(Library.Source, WatchEvery.Hourly);
    await watching.LookAsync();
    await watching.LookAsync();
    library.File("Private/f.jpg");
    library.File("System/g.jpg");
    System.IO.File.AppendAllText(Path.Combine(library.Folder, "e.jpg"), "4567");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 1, "A file in a folder with the hidden or system attribute, or a hidden file, starts no scan.");

    library.File(".picasaoriginals/h.jpg");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "A new photo in Picasa's originals with the hidden attribute starts a scan.");
  }

  private static async Task AFileInAPreviewStoreStartsNoScanAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    watching.Set(Library.Source, WatchEvery.Hourly);
    await watching.LookAsync();
    await watching.LookAsync();
    library.File("Cat Previews.lrdata/x.jpg");
    library.File(".other/y.jpg");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 1, "A file in a Lightroom preview folder or in another hidden folder starts no scan.");
  }

  private static async Task AFileInALibraryPreviewFolderStartsNoScanAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    watching.Set(Library.Source, WatchEvery.Hourly);
    await watching.LookAsync();
    await watching.LookAsync();
    var previewFolder = new ApertureLibraryReader().PreviewFolderNames[0];
    library.File($"Family.aplibrary/{previewFolder}/x.jpg");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 1, "A file in an Aperture library preview folder starts no scan.");
  }

  private static async Task AChangedPlistStartsOneScanAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    library.File("a.plist");
    watching.Set(Library.Source, WatchEvery.Hourly);
    await watching.LookAsync();
    await watching.LookAsync();
    System.IO.File.WriteAllBytes(Path.Combine(library.Folder, "a.plist"), [4, 5, 6, 7]);
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "A changed plist beside a photo starts a scan.");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "Once scanned, the same plist starts no other scan.");
  }

  private static async Task AChangedLibraryDatabaseStartsOneScanAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    var recordFile = new ApertureLibraryReader().RecordFiles[0];
    var relativeRecordPath = $"Family.aplibrary/{recordFile}";
    library.File("a.jpg");
    library.File(relativeRecordPath);
    watching.Set(Library.Source, WatchEvery.Hourly);
    await watching.LookAsync();
    await watching.LookAsync();
    Require(library.Scans == 1, "Initial hourly look scans the folder once.");

    System.IO.File.WriteAllBytes(Path.Combine(library.Folder, relativeRecordPath.Replace('/', Path.DirectorySeparatorChar)), [4, 5, 6, 7]);
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "A changed Aperture library database starts one scan.");

    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "Once scanned, an unchanged Aperture library database starts no other scan.");

    // Non-record files inside the library folder must not trigger a scan.
    library.File("Family.aplibrary/Database/apdb/Library.apdb-wal");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "A non-record file inside the library starts no scan.");
  }

  private static async Task AScanThatCannotStartIsAskedForAgainAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    watching.Set(Library.Source, WatchEvery.Hourly);
    library.Job("job_running", "running");
    await watching.LookAsync();
    Require(library.Scans == 0, "Nothing starts while an import runs.");
    library.Job("job_running", "completed");
    await watching.LookAsync();
    Require(library.Scans == 1, "The folder stayed due.");

    library.JobsEndAs = "cancelled";
    library.File("b.jpg");
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 2, "It is scanned.");
    await watching.LookAsync();
    library.JobsEndAs = "completed";
    library.Clock.Advance(TimeSpan.FromHours(1));
    await watching.LookAsync();
    Require(library.Scans == 3, "A scan that was cancelled found nothing: the new file is scanned again at the next look.");
  }

  private static async Task NothingWatchesAFolderUnlessAskedAsync()
  {
    using var library = new Library();
    using var watching = library.Watching();
    library.File("a.jpg");
    await watching.LookAsync();
    Require(library.Scans == 0, "Watching is off until it is turned on.");
    watching.Set(Library.Source, WatchEvery.Daily);
    watching.Set(Library.Source, null);
    await watching.LookAsync();
    Require(library.Scans == 0, "Turned off, it is off.");
  }

  private static void ANetworkPathIsNotWatchedLive()
  {
    Require(!FolderWatching.CanWatchLive(@"\\nas\photos"), "A Windows UNC share does not report its changes reliably.");
    Require(!FolderWatching.CanWatchLive("//nas/photos"), "A slash-prefixed UNC share does not report its changes reliably.");
    Require(FolderWatching.CanWatchLive(Path.GetTempPath()), "A local folder does.");

    const string linuxMountInfo = """
      22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw
      48 22 0:42 / /mnt/nas rw,relatime shared:30 - cifs //fileserver.example/photos rw,vers=3.1.1
      49 22 0:43 / /mnt/Family\040Photos ro,relatime shared:31 - smb3 //fileserver.example/family ro
      50 22 0:44 / /srv/nfs rw,relatime shared:32 - nfs4 203.0.113.10:/export/photos rw
      51 22 0:45 / /media/remote rw,nosuid,nodev shared:33 - fuse.sshfs user@host.example:/photos rw
      52 22 8:2 / /mnt/nas-local rw,relatime shared:34 - ext4 /dev/sdb1 rw
      """;
    Require(FolderWatching.CanWatchLiveFromLinuxMountInfo("/home/owner/Photos", linuxMountInfo) == true, "Linux ext4 root mount can be watched live.");
    Require(FolderWatching.CanWatchLiveFromLinuxMountInfo("/mnt/nas/2024", linuxMountInfo) == false, "Linux CIFS mount falls back to scheduled sweeps.");
    Require(FolderWatching.CanWatchLiveFromLinuxMountInfo("/mnt/Family Photos/Summer", linuxMountInfo) == false, "Linux SMB3 mount with escaped spaces falls back to scheduled sweeps.");
    Require(FolderWatching.CanWatchLiveFromLinuxMountInfo("/srv/nfs/archive", linuxMountInfo) == false, "Linux NFSv4 mount falls back to scheduled sweeps.");
    Require(FolderWatching.CanWatchLiveFromLinuxMountInfo("/media/remote/camera", linuxMountInfo) == false, "Linux SSHFS mount falls back to scheduled sweeps.");
    Require(FolderWatching.CanWatchLiveFromLinuxMountInfo("/mnt/nas-local/2024", linuxMountInfo) == true, "Prefix boundary keeps local /mnt/nas-local live-watchable.");

    var macMounts = new[]
    {
      new FolderWatching.MountEntry("/", DriveType.Fixed, "apfs"),
      new FolderWatching.MountEntry("/Volumes/FamilyNAS", DriveType.Fixed, "smbfs"),
      new FolderWatching.MountEntry("/Volumes/ExportNFS", DriveType.Unknown, "nfs"),
      new FolderWatching.MountEntry("/Volumes/TimeCapsule", DriveType.Fixed, "afpfs"),
      new FolderWatching.MountEntry("/Volumes/CloudDAV", DriveType.Fixed, "webdav"),
      new FolderWatching.MountEntry("/Volumes/ExternalSSD", DriveType.Fixed, "apfs"),
    };
    Require(FolderWatching.CanWatchLiveFromMounts("/Users/owner/Pictures", macMounts, StringComparison.OrdinalIgnoreCase), "macOS local APFS root can be watched live.");
    Require(FolderWatching.CanWatchLiveFromMounts("/Volumes/ExternalSSD/Photos", macMounts, StringComparison.OrdinalIgnoreCase), "macOS local external APFS volume can be watched live.");
    Require(!FolderWatching.CanWatchLiveFromMounts("/Volumes/FamilyNAS/Photos", macMounts, StringComparison.OrdinalIgnoreCase), "macOS smbfs mount falls back to scheduled sweeps.");
    Require(!FolderWatching.CanWatchLiveFromMounts("/Volumes/ExportNFS/Photos", macMounts, StringComparison.OrdinalIgnoreCase), "macOS nfs mount falls back to scheduled sweeps.");
    Require(!FolderWatching.CanWatchLiveFromMounts("/Volumes/TimeCapsule/Photos", macMounts, StringComparison.OrdinalIgnoreCase), "macOS afpfs mount falls back to scheduled sweeps.");
    Require(!FolderWatching.CanWatchLiveFromMounts("/Volumes/CloudDAV/Photos", macMounts, StringComparison.OrdinalIgnoreCase), "macOS webdav mount falls back to scheduled sweeps.");

    using var library = new Library();
    using var watching = library.Watching();
    watching.KeepWatchers(new[] { new WatchedFolder("net_1", @"\\fileserver.example\photos", WatchEvery.Live, null, null) });
    Require(watching.ActiveWatcherCount == 0, "Reconciling a Live watch on a network share registers no FileSystemWatcher.");
    watching.KeepWatchers(new[] { new WatchedFolder("local_1", library.Folder, WatchEvery.Live, null, null) });
    Require(watching.ActiveWatcherCount == 1, "Reconciling a Live watch on a local folder registers a FileSystemWatcher.");
  }

  private static Task WaitUntilAsync(Func<bool> done) =>
      TestWait.UntilAsync(done, "Folder watching condition was not met.", pollMilliseconds: 50);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class Clock : TimeProvider
  {
    private DateTimeOffset now = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan by) => now += by;
  }

  private sealed class Library : IDisposable
  {
    public const string Source = "source_one";
    private readonly string root = Path.Combine(Path.GetTempPath(), "minnex.photos", "folder-watching", Guid.NewGuid().ToString("N"));
    private readonly string databasePath;

    public Library()
    {
      Folder = Path.Combine(root, "photos");
      Directory.CreateDirectory(Folder);
      databasePath = Path.Combine(root, "library.sqlite");
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL;";
      command.ExecuteNonQuery();
      TestLibrarySchema.Apply(command);
      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO source_folders (id, name, root_name, ignores_case, created_at) VALUES ('source_one', 'photos', 'photos', 0, '2026-10-31');
          INSERT INTO source_folder_locations (source_folder_id, host_id, root_path, file_system, id_reliability) VALUES ('source_one', $host, $root, 'ntfs', 'strong');
          """;
      command.Parameters.AddWithValue("$host", LibraryHost.Id);
      command.Parameters.AddWithValue("$root", Folder);
      command.ExecuteNonQuery();
    }

    public string Folder { get; }

    public int Scans { get; private set; }

    public string JobsEndAs { get; set; } = "completed";

    public Clock Clock { get; } = new();

    public FolderWatching Watching() => new(databasePath, _ =>
    {
      Scans++;
      var id = $"job_{Scans}";
      Job(id, JobsEndAs);
      return id;
    }, Clock);

    public void Job(string id, string state)
    {
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, created_at)
          VALUES ($id, 'import', 'Scan', $state, '[]', '{}', '{}', '2026-10-31')
          ON CONFLICT (id) DO UPDATE SET state = excluded.state;
          """;
      command.Parameters.AddWithValue("$id", id);
      command.Parameters.AddWithValue("$state", state);
      command.ExecuteNonQuery();
    }

    public void File(string name)
    {
      var path = Path.Combine(Folder, name);
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      System.IO.File.WriteAllBytes(path, [1, 2, 3]);
    }

    public bool Reported(FolderWatching watching) => watching.HasChanges(Source);

    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(root);
  }
}
