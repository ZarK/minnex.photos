using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One entry of a folder listing with the facts the scan compares: size, times, attributes, the
/// reparse tag and the file id. Nothing is opened to read them.
/// </summary>
/// <param name="ModifiedTicks">UTC, 100-nanosecond ticks.</param>
/// <param name="FileId">The file system's file id as hex; null when the platform or file system gives none.</param>
public sealed record FileSystemEntry(
    string Name,
    bool IsDirectory,
    long Size,
    long ModifiedTicks,
    long? CreatedTicks,
    FileAttributes Attributes,
    uint ReparseTag,
    string? FileId)
{
  private const uint ReparseTagSymlink = 0xA000000C;
  private const uint ReparseTagMountPoint = 0xA0000003;
  private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
  private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

  /// <summary>A symbolic link or a junction. Other reparse points, such as cloud placeholders, are ordinary entries.</summary>
  public bool IsLink => Attributes.HasFlag(FileAttributes.ReparsePoint) && ReparseTag is ReparseTagSymlink or ReparseTagMountPoint;

  /// <summary>
  /// A file whose bytes are not on this device. The cloud reparse tag does not say so: a file the sync client has
  /// downloaded keeps it.
  /// </summary>
  public bool IsCloudPlaceholder => (Attributes & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0;

  public bool IsHidden => Name.StartsWith('.') || Attributes.HasFlag(FileAttributes.Hidden);
}

/// <summary>A folder listed once: its entries, whether the listing completed, and the folder's volume id.</summary>
/// <param name="FolderFileId">
/// The file id of the folder that was listed, after any link, unique on this computer while the scan
/// runs; null when the platform gives none.
/// </param>
public sealed record FolderListing(bool Complete, string? VolumeId, IReadOnlyList<FileSystemEntry> Entries, string? Error = null, string? FolderFileId = null);

/// <summary>The file system facts of a location root.</summary>
public sealed record VolumeFacts(string? VolumeId, string FileSystem, string IdReliability);

/// <summary>
/// Lists folders with file ids. On Windows one handle per folder returns every entry's 128-bit file
/// id, size, times, attributes and reparse tag through <c>GetFileInformationByHandleEx</c>, and the
/// volume serial number. On Linux and macOS each entry's device and inode come from the stat calls
/// of the C library (<see cref="UnixFileSystem"/>), and the volume id from the volume's UUID or file
/// system id. Where neither is possible the entries carry no file id.
/// </summary>
public static class FileSystemListing
{
  private const uint FileListDirectory = 0x0001;
  private const uint FileReadAttributes = 0x0080;
  private const uint FileShareAll = 0x0001 | 0x0002 | 0x0004;
  private const uint OpenExisting = 3;
  private const uint FileFlagBackupSemantics = 0x02000000;
  private const uint FileFlagOpenReparsePoint = 0x00200000;
  private const int FileIdBothDirectoryInfo = 10;
  private const int FileIdBothDirectoryRestartInfo = 11;
  private const int FileIdInfo = 18;
  private const int FileIdExtdDirectoryInfo = 19;
  private const int FileIdExtdDirectoryRestartInfo = 20;
  private const int ErrorNoMoreFiles = 18;
  private const int ErrorInvalidParameter = 87;
  private const int ErrorNotSupported = 50;
  private const int ErrorInvalidLevel = 124;
  private const int ListingBufferSize = 64 * 1024;

  /// <summary>The reparse tag of a symbolic link, which Linux and macOS listings give their links.</summary>
  private const uint SymbolicLinkTag = 0xA000000C;

  /// <summary>Lists one folder. A folder that cannot be listed completely returns <c>Complete: false</c>.</summary>
  public static FolderListing List(string folderPath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
    return OperatingSystem.IsWindows() ? ListWindows(folderPath)
        : UnixFileSystem.IsSupported ? ListUnix(folderPath)
        : ListPortable(folderPath);
  }

  /// <summary>
  /// The volume id and file id of the file at <paramref name="path"/>, without opening its content;
  /// null when nothing is there or the platform gives no ids.
  /// </summary>
  public static (string? VolumeId, string? FileId)? ReadFileId(string path)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    if (!OperatingSystem.IsWindows())
    {
      if (!UnixFileSystem.IsSupported)
      {
        return File.Exists(path) || Directory.Exists(path) ? (null, null) : null;
      }

      if (!UnixFileSystem.TryGetStatus(path, followLinks: false, out var status, out _))
      {
        return null;
      }

      // The volume id is the one of the folder that holds the file, as the listing reports it.
      var folder = Path.GetDirectoryName(Path.GetFullPath(path));
      if (folder is null || !UnixFileSystem.TryGetStatus(folder, followLinks: true, out var folderStatus, out _) || folderStatus.Device != status.Device)
      {
        return (null, null);
      }

      return UnixFileSystem.VolumeId(folder) is { } volumeId ? (volumeId, status.FileId) : (null, null);
    }

    using var handle = CreateFileW(ExtendedLengthPath(path), FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
    if (handle.IsInvalid)
    {
      return null;
    }

    return ReadIdInfo(handle) is { } info ? (info.VolumeId, info.FileId) : (null, null);
  }

  /// <summary>The volume id, file system and id reliability of a location root.</summary>
  public static VolumeFacts ReadVolume(string rootPath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
    var fileSystem = FileSystemOf(rootPath);
    string? volumeId = null;
    if (OperatingSystem.IsWindows())
    {
      using var handle = CreateFileW(ExtendedLengthPath(rootPath), FileListDirectory, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
      if (!handle.IsInvalid)
      {
        volumeId = ReadIdInfo(handle)?.VolumeId;
      }
    }
    else
    {
      volumeId = UnixFileSystem.VolumeId(rootPath);
    }

    return new VolumeFacts(volumeId, fileSystem, ReliabilityOf(fileSystem));
  }

  /// <summary>
  /// The id reliability of a file system: <c>strong</c> when a matching file id proves a move,
  /// <c>weak</c> when it only nominates a candidate, <c>unusable</c> when ids are never used.
  /// </summary>
  public static string ReliabilityOf(string fileSystem) => fileSystem switch
  {
    "ntfs" or "refs" or "apfs" => "strong",
    "ext4" or "xfs" or "btrfs" or "zfs" or "hfsplus" or "smb" => "weak",
    _ => "unusable",
  };

  /// <summary>
  /// Whether the file system of <paramref name="rootPath"/> ignores letter case, tested once by
  /// looking up the root, or an entry of it, with its case changed. Without letters to change the
  /// platform's rule applies.
  /// </summary>
  public static bool IgnoresCase(string rootPath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
    var trimmed = Path.TrimEndingDirectorySeparator(rootPath);
    if (SwapCase(Path.GetFileName(trimmed)) is { } swappedRoot && Path.GetDirectoryName(trimmed) is { } parent)
    {
      return Directory.Exists(Path.Combine(parent, swappedRoot));
    }

    try
    {
      foreach (var entry in Directory.EnumerateFileSystemEntries(trimmed))
      {
        if (SwapCase(Path.GetFileName(entry)) is { } swapped)
        {
          var probe = Path.Combine(trimmed, swapped);
          return File.Exists(probe) || Directory.Exists(probe);
        }
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }

    return !OperatingSystem.IsLinux();
  }

  private static string? SwapCase(string name)
  {
    if (!name.Any(char.IsLetter))
    {
      return null;
    }

    var swapped = new string(name.Select(character => char.IsUpper(character) ? char.ToLowerInvariant(character) : char.ToUpperInvariant(character)).ToArray());
    return string.Equals(swapped, name, StringComparison.Ordinal) ? null : swapped;
  }

  private static string FileSystemOf(string rootPath)
  {
    try
    {
      if (OperatingSystem.IsWindows() && (rootPath.StartsWith(@"\\", StringComparison.Ordinal) || IsRemoteDrive(rootPath)))
      {
        return "smb";
      }

      // On Linux and macOS the drive of a path is the mount that holds it, so the whole path is given.
      var fullPath = Path.GetFullPath(rootPath);
      var driveFormat = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(fullPath) ?? rootPath : fullPath).DriveFormat;
      return driveFormat.ToLowerInvariant() switch
      {
        "ntfs" or "ntfs3" => "ntfs",
        "refs" => "refs",
        "apfs" => "apfs",
        "hfs" or "hfs+" or "hfsplus" => "hfsplus",
        "ext4" or "ext3" or "ext2" or "ext" => "ext4",
        "xfs" => "xfs",
        "btrfs" => "btrfs",
        "zfs" => "zfs",
        "fat32" or "fat" or "fat16" or "fat12" or "msdos" or "vfat" => "fat32",
        "exfat" => "exfat",
        "smbfs" or "cifs" or "smb2" or "smb3" or "nfs" or "nfs4" => "smb",
        _ => "unknown",
      };
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
    {
      return "unknown";
    }
  }

  private static bool IsRemoteDrive(string rootPath)
  {
    var driveRoot = Path.GetPathRoot(Path.GetFullPath(rootPath));
    return driveRoot is not null && new DriveInfo(driveRoot).DriveType == DriveType.Network;
  }

  private static FolderListing ListPortable(string folderPath)
  {
    try
    {
      var entries = new List<FileSystemEntry>();
      foreach (var info in new DirectoryInfo(folderPath).EnumerateFileSystemInfos())
      {
        var isDirectory = info.Attributes.HasFlag(FileAttributes.Directory);
        var isLink = info.LinkTarget is not null;
        entries.Add(new FileSystemEntry(
            info.Name,
            isDirectory,
            isDirectory ? 0 : ((FileInfo)info).Length,
            FileTimes.ToTicks(info.LastWriteTimeUtc),
            FileTimes.ToTicks(info.CreationTimeUtc),
            info.Attributes,
            isLink ? SymbolicLinkTag : 0,
            null));
      }

      return new FolderListing(true, null, entries);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
    {
      return new FolderListing(false, null, Array.Empty<FileSystemEntry>(), ex.Message);
    }
  }

  private static FolderListing ListUnix(string folderPath)
  {
    // The folder after any link: its volume, and its own id for the scan's loop check.
    if (!UnixFileSystem.TryGetStatus(folderPath, followLinks: true, out var folder, out var folderError))
    {
      return new FolderListing(false, null, Array.Empty<FileSystemEntry>(), UnixErrorMessage(folderPath, folderError));
    }

    if (!folder.IsDirectory)
    {
      return new FolderListing(false, null, Array.Empty<FileSystemEntry>(), $"'{folderPath}' is not a folder.");
    }

    // Without a lasting volume id the entries have no file ids, as the scan compares them with stored ones.
    var volumeId = UnixFileSystem.VolumeId(folderPath);
    try
    {
      var entries = new List<FileSystemEntry>();
      foreach (var path in Directory.EnumerateFileSystemEntries(folderPath))
      {
        if (!UnixFileSystem.TryGetStatus(path, followLinks: false, out var status, out var error))
        {
          if (error == UnixFileSystem.NoSuchEntry)
          {
            // Gone since the folder was read.
            continue;
          }

          return new FolderListing(false, volumeId, Array.Empty<FileSystemEntry>(), UnixErrorMessage(path, error));
        }

        var entry = ToEntry(Path.GetFileName(path), path, status, folder.Device);
        entries.Add(volumeId is null ? entry with { FileId = null } : entry);
      }

      return new FolderListing(true, volumeId, entries, FolderFileId: folder.FolderKey);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
    {
      return new FolderListing(false, volumeId, Array.Empty<FileSystemEntry>(), ex.Message);
    }
  }

  /// <summary>
  /// One entry from its Unix status. A link is a folder when its target is one. A file on another
  /// device than its folder, such as a file mounted over its name, has no file id on the folder's volume.
  /// </summary>
  internal static FileSystemEntry ToEntry(string name, string path, UnixFileStatus status, ulong folderDevice)
  {
    var isLink = status.IsSymbolicLink;
    var isDirectory = status.IsDirectory
        || (isLink && UnixFileSystem.TryGetStatus(path, followLinks: true, out var target, out _) && target.IsDirectory);
    var attributes = (FileAttributes)0;
    attributes |= isDirectory ? FileAttributes.Directory : 0;
    attributes |= isLink ? FileAttributes.ReparsePoint : 0;
    attributes |= name.StartsWith('.') || status.IsHidden ? FileAttributes.Hidden : 0;
    attributes |= status.IsDataless ? FileAttributes.Offline : 0;
    return new FileSystemEntry(
        name,
        isDirectory,
        isDirectory || isLink ? 0 : status.Size,
        status.ModifiedTicks,
        status.BirthTicks,
        attributes == 0 ? FileAttributes.Normal : attributes,
        isLink ? SymbolicLinkTag : 0,
        status.Device == folderDevice ? status.FileId : null);
  }

  private static string UnixErrorMessage(string path, int error) =>
      $"'{path}' could not be read: {Marshal.GetPInvokeErrorMessage(error)}";

  private static FolderListing ListWindows(string folderPath)
  {
    using var handle = CreateFileW(ExtendedLengthPath(folderPath), FileListDirectory, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
    if (handle.IsInvalid)
    {
      return new FolderListing(false, null, Array.Empty<FileSystemEntry>(), new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
    }

    // The handle follows links, so these are the ids of the folder that is listed.
    var folderId = ReadIdInfo(handle);
    var volumeId = folderId?.VolumeId;
    var buffer = ArrayPool<byte>.Shared.Rent(ListingBufferSize);
    var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
    try
    {
      var entries = new List<FileSystemEntry>();
      var extended = true;
      var first = true;
      while (true)
      {
        var informationClass = extended
            ? (first ? FileIdExtdDirectoryRestartInfo : FileIdExtdDirectoryInfo)
            : (first ? FileIdBothDirectoryRestartInfo : FileIdBothDirectoryInfo);
        if (!GetFileInformationByHandleEx(handle, informationClass, pinned.AddrOfPinnedObject(), (uint)buffer.Length))
        {
          var error = Marshal.GetLastWin32Error();
          if (error == ErrorNoMoreFiles)
          {
            return new FolderListing(true, volumeId, entries, FolderFileId: folderId?.FileId);
          }

          if (extended && first && error is ErrorInvalidParameter or ErrorNotSupported or ErrorInvalidLevel)
          {
            // File systems without 128-bit ids (FAT32, exFAT, some network shares) give 64-bit ids.
            extended = false;
            continue;
          }

          return new FolderListing(false, volumeId, Array.Empty<FileSystemEntry>(), new System.ComponentModel.Win32Exception(error).Message);
        }

        first = false;
        ReadEntries(buffer, extended, entries);
      }
    }
    finally
    {
      pinned.Free();
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }

  private static void ReadEntries(byte[] buffer, bool extended, List<FileSystemEntry> entries)
  {
    var offset = 0;
    while (true)
    {
      var span = buffer.AsSpan(offset);
      var next = BinaryPrimitives.ReadInt32LittleEndian(span);
      var created = BinaryPrimitives.ReadInt64LittleEndian(span[8..]);
      var modified = BinaryPrimitives.ReadInt64LittleEndian(span[24..]);
      var size = BinaryPrimitives.ReadInt64LittleEndian(span[40..]);
      var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(span[56..]);
      var nameLength = BinaryPrimitives.ReadInt32LittleEndian(span[60..]);
      var eaSizeOrTag = BinaryPrimitives.ReadUInt32LittleEndian(span[64..]);
      uint reparseTag;
      string fileId;
      int nameOffset;
      if (extended)
      {
        reparseTag = BinaryPrimitives.ReadUInt32LittleEndian(span[68..]);
        fileId = Convert.ToHexStringLower(span.Slice(72, 16));
        nameOffset = 88;
      }
      else
      {
        // In FILE_ID_BOTH_DIR_INFO the EaSize field holds the reparse tag of a reparse point.
        reparseTag = attributes.HasFlag(FileAttributes.ReparsePoint) ? eaSizeOrTag : 0;
        fileId = BinaryPrimitives.ReadUInt64LittleEndian(span[96..]).ToString("x16", CultureInfo.InvariantCulture);
        nameOffset = 104;
      }

      var name = MemoryMarshal.Cast<byte, char>(span.Slice(nameOffset, nameLength)).ToString();
      if (name is not ("." or ".."))
      {
        var isDirectory = attributes.HasFlag(FileAttributes.Directory);
        entries.Add(new FileSystemEntry(
            name,
            isDirectory,
            isDirectory ? 0 : size,
            FileTicksToUtcTicks(modified),
            created > 0 ? FileTicksToUtcTicks(created) : null,
            attributes,
            reparseTag,
            fileId));
      }

      if (next == 0)
      {
        return;
      }

      offset += next;
    }
  }

  private static long FileTicksToUtcTicks(long fileTime) => fileTime <= 0 ? 0 : DateTime.FromFileTimeUtc(fileTime).Ticks;

  private static (string VolumeId, string FileId)? ReadIdInfo(SafeFileHandle handle)
  {
    // FILE_ID_INFO: the 64-bit volume serial number and the 128-bit file id.
    var info = new byte[24];
    var pinned = GCHandle.Alloc(info, GCHandleType.Pinned);
    try
    {
      if (!GetFileInformationByHandleEx(handle, FileIdInfo, pinned.AddrOfPinnedObject(), (uint)info.Length))
      {
        return null;
      }
    }
    finally
    {
      pinned.Free();
    }

    var volume = BinaryPrimitives.ReadUInt64LittleEndian(info);
    return (volume.ToString("x16", CultureInfo.InvariantCulture), Convert.ToHexStringLower(info.AsSpan(8, 16)));
  }

  // MAX_PATH less the room of an 8.3 file name: the limit of a folder path.
  private const int WindowsShortPathLimit = 248;
  private const string ExtendedPrefix = @"\\?\";
  private const string DevicePrefix = @"\\.\";
  private const string UncPrefix = @"\\";
  private const string ExtendedUncPrefix = @"\\?\UNC\";

  /// <summary>
  /// The path for the Win32 file functions. A full path near MAX_PATH or longer gets the extended-length
  /// prefix: without it those functions refuse the path unless long paths are enabled for the whole system.
  /// </summary>
  internal static string ExtendedLengthPath(string path)
  {
    var full = Path.GetFullPath(path);
    if (full.Length < WindowsShortPathLimit || full.StartsWith(ExtendedPrefix, StringComparison.Ordinal) || full.StartsWith(DevicePrefix, StringComparison.Ordinal))
    {
      return full;
    }

    return full.StartsWith(UncPrefix, StringComparison.Ordinal) ? ExtendedUncPrefix + full[UncPrefix.Length..] : ExtendedPrefix + full;
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateFileW(
      string lpFileName,
      uint dwDesiredAccess,
      uint dwShareMode,
      IntPtr lpSecurityAttributes,
      uint dwCreationDisposition,
      uint dwFlagsAndAttributes,
      IntPtr hTemplateFile);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandleEx(
      SafeFileHandle hFile,
      int fileInformationClass,
      IntPtr lpFileInformation,
      uint dwBufferSize);
}
