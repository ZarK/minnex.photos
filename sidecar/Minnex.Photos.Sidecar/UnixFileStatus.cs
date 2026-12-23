using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The facts of one file as the Unix stat family reports them: the device and inode that identify
/// the file on its volume, the type, size, times and (macOS) the file flags.
/// </summary>
/// <param name="Device">The device the file is on, as the kernel numbers it while the volume is mounted.</param>
/// <param name="Inode">The inode number; 0 when the file system gave none.</param>
/// <param name="ModifiedTicks">UTC, 100-nanosecond ticks.</param>
/// <param name="BirthTicks">UTC, 100-nanosecond ticks; null when the file system keeps no birth time.</param>
/// <param name="Flags">The BSD file flags on macOS; 0 on Linux.</param>
/// <param name="SpecialDevice">The device a device file stands for, numbered like <paramref name="Device"/> (Linux); 0 for other files.</param>
internal readonly record struct UnixFileStatus(
    ulong Device,
    ulong Inode,
    uint Mode,
    long Size,
    long ModifiedTicks,
    long? BirthTicks,
    uint Flags,
    ulong SpecialDevice = 0)
{
  private const uint TypeMask = 0xF000;
  private const uint DirectoryType = 0x4000;
  private const uint SymbolicLinkType = 0xA000;

  /// <summary>macOS <c>UF_HIDDEN</c>: the Finder hides the file.</summary>
  private const uint HiddenFlag = 0x00008000;

  /// <summary>macOS <c>SF_DATALESS</c>: the file's bytes are not on this device; reading them downloads them.</summary>
  private const uint DatalessFlag = 0x40000000;

  public bool IsDirectory => (Mode & TypeMask) == DirectoryType;

  public bool IsSymbolicLink => (Mode & TypeMask) == SymbolicLinkType;

  public bool IsHidden => (Flags & HiddenFlag) != 0;

  public bool IsDataless => (Flags & DatalessFlag) != 0;

  /// <summary>The device and inode of a folder, which tell folders apart on this computer while they stay mounted.</summary>
  public string FolderKey => string.Create(CultureInfo.InvariantCulture, $"{Device:x}-{Inode:x16}");

  /// <summary>The inode as the file id the scan compares, or null without one.</summary>
  public string? FileId => Inode == 0 ? null : Inode.ToString("x16", CultureInfo.InvariantCulture);
}

/// <summary>
/// Reads the structures the Unix stat calls fill. Every supported Unix target (Linux and macOS on
/// x64 and arm64) is little-endian and 64-bit, and each structure below has one layout on both
/// architectures of its system.
/// </summary>
internal static class UnixStatLayouts
{
  /// <summary>Linux <c>struct statx</c>: fixed-width fields, the same on every architecture.</summary>
  public const int LinuxStatxSize = 256;

  /// <summary>Linux <c>struct statfs</c> on a 64-bit architecture.</summary>
  public const int LinuxStatfsSize = 120;

  /// <summary>macOS <c>struct stat</c> with 64-bit inodes, the only layout on arm64 and the <c>$INODE64</c> one on x64.</summary>
  public const int MacStatSize = 144;

  /// <summary>macOS <c>struct statfs</c> with 64-bit inodes.</summary>
  public const int MacStatfsSize = 2168;

  /// <summary>The <c>stx_mask</c> bit that says <c>stx_ino</c> is filled.</summary>
  public const uint StatxInode = 0x00000100;

  /// <summary>The <c>stx_mask</c> bit that says <c>stx_btime</c> is filled.</summary>
  public const uint StatxBirthTime = 0x00000800;

  /// <summary><c>STATX_BASIC_STATS | STATX_BTIME</c>: what the listing asks for.</summary>
  public const uint StatxRequest = 0x000007FF | StatxBirthTime;

  private const long ExtMagic = 0xEF53;
  private const long BtrfsMagic = 0x9123683E;
  private const long ZfsMagic = 0x2FC12FC1;
  private const int MacPathMax = 1024;
  private const int MacTypeNameLength = 16;

  public static UnixFileStatus ParseLinuxStatx(ReadOnlySpan<byte> statx)
  {
    if (statx.Length < LinuxStatxSize)
    {
      throw new ArgumentException($"A statx record has {LinuxStatxSize} bytes.", nameof(statx));
    }

    var mask = BinaryPrimitives.ReadUInt32LittleEndian(statx);
    var mode = BinaryPrimitives.ReadUInt16LittleEndian(statx[28..]);
    var inode = (mask & StatxInode) != 0 ? BinaryPrimitives.ReadUInt64LittleEndian(statx[32..]) : 0;
    var size = BinaryPrimitives.ReadInt64LittleEndian(statx[40..]);
    long? birth = (mask & StatxBirthTime) != 0 ? ToTicks(BinaryPrimitives.ReadInt64LittleEndian(statx[80..]), BinaryPrimitives.ReadUInt32LittleEndian(statx[88..])) : null;
    var modified = ToTicks(BinaryPrimitives.ReadInt64LittleEndian(statx[112..]), BinaryPrimitives.ReadUInt32LittleEndian(statx[120..]));
    var specialMajor = BinaryPrimitives.ReadUInt32LittleEndian(statx[128..]);
    var specialMinor = BinaryPrimitives.ReadUInt32LittleEndian(statx[132..]);
    var deviceMajor = BinaryPrimitives.ReadUInt32LittleEndian(statx[136..]);
    var deviceMinor = BinaryPrimitives.ReadUInt32LittleEndian(statx[140..]);
    return new UnixFileStatus(LinuxDevice(deviceMajor, deviceMinor), inode, mode, size, modified ?? 0, birth, 0, LinuxDevice(specialMajor, specialMinor));
  }

  /// <summary>A Linux device number as <see cref="UnixFileStatus.Device"/> holds it: the major number above the minor.</summary>
  public static ulong LinuxDevice(uint major, uint minor) => ((ulong)major << 32) | minor;

  /// <summary>
  /// The volume id of a Linux volume whose file system id does not last (<see cref="LinuxVolumeId"/>):
  /// the name of its link in <c>/dev/disk/by-uuid</c>. udev names each link by the file system's
  /// UUID, or the volume serial number of FAT and exFAT, and points it at the device the volume is
  /// mounted from, so the name stays when the drive comes back as another device. Null when no link
  /// points at <paramref name="device"/>, as for tmpfs and overlay, which have no device.
  /// </summary>
  /// <param name="links">The entries of <c>/dev/disk/by-uuid</c>: each name and the device file its link points at.</param>
  /// <param name="deviceOf">The device a device file stands for; null when it cannot be read.</param>
  public static string? LinuxVolumeSerial(IEnumerable<(string Name, string Target)> links, ulong device, Func<string, ulong?> deviceOf)
  {
    ArgumentNullException.ThrowIfNull(links);
    ArgumentNullException.ThrowIfNull(deviceOf);
    foreach (var (name, target) in links.OrderBy(link => link.Name, StringComparer.Ordinal))
    {
      if (name.Length > 0 && deviceOf(target) == device)
      {
        return "uuid-" + name.ToLowerInvariant();
      }
    }

    return null;
  }

  public static UnixFileStatus ParseMacStat(ReadOnlySpan<byte> stat)
  {
    if (stat.Length < MacStatSize)
    {
      throw new ArgumentException($"A stat record has {MacStatSize} bytes.", nameof(stat));
    }

    // dev_t st_dev; mode_t st_mode; nlink_t st_nlink; ino64_t st_ino; uid, gid, rdev; four
    // timespecs from offset 32 (access, modification, change, birth); off_t st_size; blkcnt_t;
    // blksize_t; uint32_t st_flags.
    var device = BinaryPrimitives.ReadUInt32LittleEndian(stat);
    var mode = BinaryPrimitives.ReadUInt16LittleEndian(stat[4..]);
    var inode = BinaryPrimitives.ReadUInt64LittleEndian(stat[8..]);
    var modified = ToTicks(BinaryPrimitives.ReadInt64LittleEndian(stat[48..]), BinaryPrimitives.ReadInt64LittleEndian(stat[56..]));
    var birthSeconds = BinaryPrimitives.ReadInt64LittleEndian(stat[80..]);
    var birthNanoseconds = BinaryPrimitives.ReadInt64LittleEndian(stat[88..]);
    var size = BinaryPrimitives.ReadInt64LittleEndian(stat[96..]);
    var flags = BinaryPrimitives.ReadUInt32LittleEndian(stat[116..]);

    // A file system without birth times reports 0 or -1 seconds.
    long? birth = birthSeconds > 0 || (birthSeconds == 0 && birthNanoseconds > 0) ? ToTicks(birthSeconds, birthNanoseconds) : null;
    return new UnixFileStatus(device, inode, mode, size, modified ?? 0, birth, flags);
  }

  /// <summary>
  /// The volume id in a Linux <c>struct statfs</c>: its <c>f_fsid</c> where the file system derives
  /// it from its own UUID or GUID (ext2 to ext4, Btrfs, ZFS), so it stays the same whichever
  /// device the volume is mounted from. Other file systems, such as XFS, FAT, exFAT or tmpfs, derive
  /// it from the device number, which changes when a drive is plugged in another order: null.
  /// </summary>
  public static string? LinuxVolumeId(ReadOnlySpan<byte> statfs)
  {
    if (statfs.Length < LinuxStatfsSize)
    {
      throw new ArgumentException($"A statfs record has {LinuxStatfsSize} bytes.", nameof(statfs));
    }

    var type = BinaryPrimitives.ReadInt64LittleEndian(statfs);
    var id = statfs.Slice(56, 8);
    return type is ExtMagic or BtrfsMagic or ZfsMagic && id.IndexOfAnyExcept((byte)0) >= 0
        ? Convert.ToHexStringLower(id)
        : null;
  }

  /// <summary>The <c>f_fsid</c>, <c>f_fstypename</c> and <c>f_mntonname</c> of a macOS <c>struct statfs</c>.</summary>
  public static (byte[] FileSystemId, string TypeName, string MountPoint) ParseMacStatfs(ReadOnlySpan<byte> statfs)
  {
    if (statfs.Length < MacStatfsSize)
    {
      throw new ArgumentException($"A statfs record has {MacStatfsSize} bytes.", nameof(statfs));
    }

    return (statfs.Slice(48, 8).ToArray(), CString(statfs.Slice(72, MacTypeNameLength)), CString(statfs.Slice(88, MacPathMax)));
  }

  /// <summary>
  /// The volume UUID from a macOS <c>getattrlist</c> buffer that asked for <c>ATTR_VOL_UUID</c>
  /// only: the returned length, then the 16 bytes of the UUID.
  /// </summary>
  public static byte[]? MacVolumeUuid(ReadOnlySpan<byte> attributes)
  {
    if (attributes.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(attributes) < 20)
    {
      return null;
    }

    var uuid = attributes.Slice(4, 16);
    return uuid.IndexOfAnyExcept((byte)0) < 0 ? null : uuid.ToArray();
  }

  /// <summary>UTC ticks of a Unix time, as .NET reports file times; null outside the range of <see cref="DateTime"/>.</summary>
  public static long? ToTicks(long seconds, long nanoseconds)
  {
    // 0001-01-01T00:00:00Z and 9999-12-31T23:59:59Z as Unix times.
    const long MinSeconds = -62_135_596_800L;
    const long MaxSeconds = 253_402_300_799L;
    if (seconds < MinSeconds || seconds > MaxSeconds || nanoseconds is < 0 or >= 1_000_000_000)
    {
      return null;
    }

    return DateTime.UnixEpoch.Ticks + (seconds * TimeSpan.TicksPerSecond) + (nanoseconds / 100);
  }

  private static string CString(ReadOnlySpan<byte> bytes)
  {
    var end = bytes.IndexOf((byte)0);
    return System.Text.Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
  }
}

/// <summary>
/// The stat calls of the C library on Linux and macOS: the status of a path, with or without
/// following a final link, and the id of the volume a path is on. Nothing is opened.
/// </summary>
internal static class UnixFileSystem
{
  public const int NoSuchEntry = 2;

  private const int CurrentDirectory = -100;
  private const int NoFollow = 0x100;
  private const int NoAutomount = 0x800;
  private const ushort AttributeBitmapCount = 5;
  private const uint VolumeInfo = 0x80000000;
  private const uint VolumeUuid = 0x00040000;

  private static readonly Lazy<bool> Supported = new(Probe);

  /// <summary>Whether this process can read device and inode numbers: Linux with <c>statx</c>, or macOS.</summary>
  public static bool IsSupported => Supported.Value;

  private static bool IsMacX64 => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

  /// <summary>
  /// The status of <paramref name="path"/>, of the link itself unless <paramref name="followLinks"/>.
  /// On failure <paramref name="error"/> is the C library's error number.
  /// </summary>
  public static unsafe bool TryGetStatus(string path, bool followLinks, out UnixFileStatus status, out int error)
  {
    status = default;
    if (!IsSupported)
    {
      error = 0;
      return false;
    }

    if (OperatingSystem.IsLinux())
    {
      var buffer = stackalloc byte[UnixStatLayouts.LinuxStatxSize];
      if (LinuxStatx(CurrentDirectory, path, NoAutomount | (followLinks ? 0 : NoFollow), UnixStatLayouts.StatxRequest, buffer) != 0)
      {
        error = Marshal.GetLastPInvokeError();
        return false;
      }

      status = UnixStatLayouts.ParseLinuxStatx(new ReadOnlySpan<byte>(buffer, UnixStatLayouts.LinuxStatxSize));
    }
    else
    {
      var buffer = stackalloc byte[UnixStatLayouts.MacStatSize];
      var result = (IsMacX64, followLinks) switch
      {
        (true, true) => MacStatX64(path, buffer),
        (true, false) => MacLstatX64(path, buffer),
        (false, true) => MacStat(path, buffer),
        (false, false) => MacLstat(path, buffer),
      };
      if (result != 0)
      {
        error = Marshal.GetLastPInvokeError();
        return false;
      }

      status = UnixStatLayouts.ParseMacStat(new ReadOnlySpan<byte>(buffer, UnixStatLayouts.MacStatSize));
    }

    error = 0;
    return true;
  }

  /// <summary>
  /// The id of the volume <paramref name="path"/> is on, the same however and wherever the volume
  /// is mounted: on macOS the volume UUID; on Linux the file system id of the file systems that
  /// derive it from their UUID (<see cref="UnixStatLayouts.LinuxVolumeId"/>), else the UUID or serial
  /// number that names the volume's device in <c>/dev/disk/by-uuid</c>
  /// (<see cref="UnixStatLayouts.LinuxVolumeSerial"/>), as for FAT, exFAT and XFS drives. Null
  /// otherwise: a device number would change between mounts and make the source folder look like
  /// another volume.
  /// </summary>
  public static unsafe string? VolumeId(string path)
  {
    if (!IsSupported)
    {
      return null;
    }

    if (OperatingSystem.IsLinux())
    {
      var statfs = stackalloc byte[UnixStatLayouts.LinuxStatfsSize];
      if (LinuxStatfs(path, statfs) == 0)
      {
        return UnixStatLayouts.LinuxVolumeId(new ReadOnlySpan<byte>(statfs, UnixStatLayouts.LinuxStatfsSize))
            ?? (TryGetStatus(path, followLinks: true, out var status, out _) ? LinuxVolumeSerial(status.Device) : null);
      }
    }
    else
    {
      var statfs = stackalloc byte[UnixStatLayouts.MacStatfsSize];
      if ((IsMacX64 ? MacStatfsX64(path, statfs) : MacStatfs(path, statfs)) == 0)
      {
        var (_, _, mountPoint) = UnixStatLayouts.ParseMacStatfs(new ReadOnlySpan<byte>(statfs, UnixStatLayouts.MacStatfsSize));
        if (MacVolumeUuid(mountPoint) is { } uuid)
        {
          return Convert.ToHexStringLower(uuid);
        }
      }
    }

    return null;
  }

  private const string LinuxVolumeLinks = "/dev/disk/by-uuid";

  /// <summary>The name of the <c>/dev/disk/by-uuid</c> link that points at <paramref name="device"/>, as a volume id.</summary>
  private static string? LinuxVolumeSerial(ulong device)
  {
    List<(string Name, string Target)> links;
    try
    {
      links = new DirectoryInfo(LinuxVolumeLinks).EnumerateFileSystemInfos()
          .Where(entry => entry.LinkTarget is not null)
          .Select(entry => (entry.Name, Path.GetFullPath(entry.LinkTarget!, LinuxVolumeLinks)))
          .ToList();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
    {
      return null;
    }

    return UnixStatLayouts.LinuxVolumeSerial(links, device, target => TryGetStatus(target, followLinks: true, out var file, out _) && file.SpecialDevice != 0 ? file.SpecialDevice : null);
  }

  private static unsafe byte[]? MacVolumeUuid(string mountPoint)
  {
    // struct attrlist: bitmapcount, reserved, then the common, volume, directory, file and fork groups.
    var request = stackalloc byte[24];
    new Span<byte>(request, 24).Clear();
    BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(request, 2), AttributeBitmapCount);
    BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(request + 8, 4), VolumeInfo | VolumeUuid);
    var reply = stackalloc byte[32];
    return MacGetAttributeList(mountPoint, request, reply, 32, 0) == 0
        ? UnixStatLayouts.MacVolumeUuid(new ReadOnlySpan<byte>(reply, 32))
        : null;
  }

  private static unsafe bool Probe()
  {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
    {
      return false;
    }

    try
    {
      if (OperatingSystem.IsLinux())
      {
        // statx needs glibc 2.28 or later; without it the listing has no file ids.
        var buffer = stackalloc byte[UnixStatLayouts.LinuxStatxSize];
        _ = LinuxStatx(CurrentDirectory, "/", 0, UnixStatLayouts.StatxRequest, buffer);
        var statfs = stackalloc byte[UnixStatLayouts.LinuxStatfsSize];
        _ = LinuxStatfs("/", statfs);
      }
      else
      {
        var buffer = stackalloc byte[UnixStatLayouts.MacStatSize];
        _ = IsMacX64 ? MacLstatX64("/", buffer) : MacLstat("/", buffer);
      }

      return true;
    }
    catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
    {
      return false;
    }
  }

  [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
  private static extern unsafe int LinuxStatx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* buffer);

  [DllImport("libc", EntryPoint = "statfs", SetLastError = true)]
  private static extern unsafe int LinuxStatfs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

  [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
  private static extern unsafe int MacStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

  [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
  private static extern unsafe int MacLstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

  [DllImport("libc", EntryPoint = "statfs", SetLastError = true)]
  private static extern unsafe int MacStatfs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

  [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
  private static extern unsafe int MacStatX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

  [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
  private static extern unsafe int MacLstatX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

  [DllImport("libc", EntryPoint = "statfs$INODE64", SetLastError = true)]
  private static extern unsafe int MacStatfsX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

  [DllImport("libc", EntryPoint = "getattrlist", SetLastError = true)]
  private static extern unsafe int MacGetAttributeList([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* request, byte* reply, nuint replySize, nuint options);
}
