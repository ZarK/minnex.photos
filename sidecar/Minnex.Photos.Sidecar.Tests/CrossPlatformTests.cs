using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Minnex.Photos.Sidecar;

/// <summary>
/// The parts of the engine that differ by platform: the Unix stat structures the folder listing
/// reads, the entries it makes of them, the model device of each platform and the Unix listing
/// itself where the tests run on Linux or macOS.
/// <para>
/// The structures below are transcribed field by field from the system headers (Linux
/// <c>include/uapi/linux/stat.h</c> and <c>asm-generic/statfs.h</c>; macOS <c>sys/stat.h</c>,
/// <c>sys/mount.h</c> and <c>sys/attr.h</c>) and laid out by the runtime with the C alignment rules
/// of the 64-bit targets. The parsers read fixed offsets; the tests check both against each other.
/// </para>
/// </summary>
internal static class CrossPlatformTests
{
  public static void Run()
  {
    TheStructureSizesMatchTheSystemHeaders();
    ReadsALinuxStatxRecord();
    ReadsAMacStatRecord();
    ReadsTheFileSystemIdsOfBothSystems();
    NamesLinuxVolumesByTheirUuidLinks();
    ConvertsUnixTimesAsDotNetReportsFileTimes();
    MakesEntriesOfUnixStatuses();
    ChoosesTheModelDeviceOfEachPlatform();
    ConfiguresMacOsTlsSwitch();
    ListsFoldersWithDeviceAndInodeOnUnix();
  }

  private static void TheStructureSizesMatchTheSystemHeaders()
  {
    Require(Unsafe.SizeOf<LinuxStatx>() == UnixStatLayouts.LinuxStatxSize && UnixStatLayouts.LinuxStatxSize == 256, $"struct statx has 256 bytes; the transcription has {Unsafe.SizeOf<LinuxStatx>()}.");
    Require(Unsafe.SizeOf<LinuxStatfs>() == UnixStatLayouts.LinuxStatfsSize && UnixStatLayouts.LinuxStatfsSize == 120, $"struct statfs on 64-bit Linux has 120 bytes; the transcription has {Unsafe.SizeOf<LinuxStatfs>()}.");
    Require(Unsafe.SizeOf<MacStat>() == UnixStatLayouts.MacStatSize && UnixStatLayouts.MacStatSize == 144, $"struct stat on macOS has 144 bytes; the transcription has {Unsafe.SizeOf<MacStat>()}.");
    Require(Unsafe.SizeOf<MacStatfs>() == UnixStatLayouts.MacStatfsSize && UnixStatLayouts.MacStatfsSize == 2168, $"struct statfs on macOS has 2168 bytes; the transcription has {Unsafe.SizeOf<MacStatfs>()}.");
  }

  private static void ReadsALinuxStatxRecord()
  {
    var record = new LinuxStatx
    {
      Mask = 0x7FF | UnixStatLayouts.StatxBirthTime,
      BlockSize = 4096,
      LinkCount = 1,
      Mode = 0x81A4, // regular file, rw-r--r--
      Inode = 0x0000_0012_3456_789AUL,
      Size = 4_718_592,
      Blocks = 9216,
      Access = new StatxTimestamp { Seconds = 1_790_000_000, Nanoseconds = 1 },
      Birth = new StatxTimestamp { Seconds = 1_700_000_000, Nanoseconds = 123_456_789 },
      Change = new StatxTimestamp { Seconds = 1_780_000_000, Nanoseconds = 2 },
      Modification = new StatxTimestamp { Seconds = 1_759_140_000, Nanoseconds = 987_654_321 },
      DeviceMajor = 259,
      DeviceMinor = 3,
      MountId = 29,
    };
    var status = UnixStatLayouts.ParseLinuxStatx(Bytes(ref record));
    Require(status.Inode == 0x0000_0012_3456_789AUL && status.FileId == "000000123456789a", "statx gives the inode as the file id.");
    Require(status.Device == ((259UL << 32) | 3), "statx gives the device as major and minor.");
    Require(status.Size == 4_718_592 && !status.IsDirectory && !status.IsSymbolicLink && status.Flags == 0, "statx gives the size and the type of a regular file.");
    Require(status.ModifiedTicks == DateTimeOffset.FromUnixTimeSeconds(1_759_140_000).AddTicks(9_876_543).UtcTicks, "statx gives the modification time to the tick.");
    Require(status.BirthTicks == DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).AddTicks(1_234_567).UtcTicks, "statx gives the birth time when its mask says so.");

    record.Mode = 0x61B0; // block device, rw-rw----
    record.RdevMajor = 8;
    record.RdevMinor = 17;
    var blockDevice = UnixStatLayouts.ParseLinuxStatx(Bytes(ref record));
    Require(blockDevice.SpecialDevice == UnixStatLayouts.LinuxDevice(8, 17) && status.SpecialDevice == 0, "statx gives the device a device file stands for, and none for a regular file.");
    record.RdevMajor = 0;
    record.RdevMinor = 0;

    record.Mask = 0x7FF;
    record.Mode = 0xA1FF; // symbolic link
    var link = UnixStatLayouts.ParseLinuxStatx(Bytes(ref record));
    Require(link.BirthTicks is null && link.IsSymbolicLink, "Without the birth-time bit there is no birth time; a link is a link.");
    record.Mask = 0x7FF & ~UnixStatLayouts.StatxInode;
    record.Mode = 0x41ED; // directory
    var noInode = UnixStatLayouts.ParseLinuxStatx(Bytes(ref record));
    Require(noInode.FileId is null && noInode.IsDirectory, "A file system that gives no inode gives no file id.");
  }

  /// <summary>
  /// A Linux volume without a lasting file system id is named by its link in /dev/disk/by-uuid: a
  /// listing of that folder as <c>ls -l</c> prints it, with the device numbers of the device files
  /// (<c>/sys/class/block/*/dev</c>). The FAT drive keeps its id when it comes back as another device.
  /// </summary>
  private static void NamesLinuxVolumesByTheirUuidLinks()
  {
    const string Listing = """
        lrwxrwxrwx 1 root root 15 Sep 29 08:12 0a1b2c3d-4e5f-4071-8293-a4b5c6d7e8f9 -> ../../nvme0n1p2
        lrwxrwxrwx 1 root root 10 Sep 29 08:12 64A1-F3B2 -> ../../sdb1
        lrwxrwxrwx 1 root root 10 Sep 29 08:12 5F3E-1C2D -> ../../sdc1
        lrwxrwxrwx 1 root root 10 Sep 29 08:12 9f86d081-884c-4d63-9a3b-2c1d8e1f2a3b -> ../../dm-0
        """;
    // Each link points two folders up, into /dev.
    var links = Listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Select(fields => (Name: fields[^3], Target: "/dev/" + fields[^1]["../../".Length..]))
        .ToArray();
    Dictionary<string, ulong> Devices(params (string Name, uint Major, uint Minor)[] devices) =>
        devices.ToDictionary(device => "/dev/" + device.Name, device => UnixStatLayouts.LinuxDevice(device.Major, device.Minor), StringComparer.Ordinal);
    ulong? DeviceOf(Dictionary<string, ulong> devices, string target) => devices.TryGetValue(target, out var device) ? device : null;

    var plugged = Devices(("nvme0n1p2", 259, 2), ("sdb1", 8, 17), ("sdc1", 8, 33), ("dm-0", 253, 0));
    Require(UnixStatLayouts.LinuxVolumeSerial(links, UnixStatLayouts.LinuxDevice(8, 17), target => DeviceOf(plugged, target)) == "uuid-64a1-f3b2", "A FAT drive on sdb1 is named by the serial number of its link.");
    Require(UnixStatLayouts.LinuxVolumeSerial(links, UnixStatLayouts.LinuxDevice(253, 0), target => DeviceOf(plugged, target)) == "uuid-9f86d081-884c-4d63-9a3b-2c1d8e1f2a3b", "An XFS volume on an encrypted device is named by its UUID.");
    Require(UnixStatLayouts.LinuxVolumeSerial(links, UnixStatLayouts.LinuxDevice(0, 45), target => DeviceOf(plugged, target)) is null, "tmpfs, on no device, has no volume id.");
    Require(UnixStatLayouts.LinuxVolumeSerial(links, UnixStatLayouts.LinuxDevice(8, 17), _ => null) is null, "Without the device numbers of the links there is no volume id.");

    // Plugged in another order, the FAT drive is sdc1 and the other one sdb1: its id stays.
    var swapped = links.Select(link => link.Name switch
    {
      "64A1-F3B2" => (link.Name, Target: "/dev/sdc1"),
      "5F3E-1C2D" => (link.Name, Target: "/dev/sdb1"),
      _ => link,
    }).ToArray();
    Require(UnixStatLayouts.LinuxVolumeSerial(swapped, UnixStatLayouts.LinuxDevice(8, 33), target => DeviceOf(plugged, target)) == "uuid-64a1-f3b2", "The FAT drive keeps its id when it comes back as sdc1.");
    Require(UnixStatLayouts.LinuxVolumeSerial(swapped, UnixStatLayouts.LinuxDevice(8, 17), target => DeviceOf(plugged, target)) == "uuid-5f3e-1c2d", "The other drive on sdb1 has its own id.");
  }

  private static void ReadsAMacStatRecord()
  {
    var record = new MacStat
    {
      Device = 0x0100_0012,
      Mode = 0x81A4,
      LinkCount = 1,
      Inode = 0x0000_0000_00AB_CDEFUL,
      Uid = 501,
      Gid = 20,
      Access = new MacTimespec { Seconds = 1_790_000_000, Nanoseconds = 5 },
      Modification = new MacTimespec { Seconds = 1_759_140_000, Nanoseconds = 999_999_999 },
      Change = new MacTimespec { Seconds = 1_780_000_000, Nanoseconds = 6 },
      Birth = new MacTimespec { Seconds = 1_600_000_000, Nanoseconds = 100 },
      Size = 12_345_678,
      Blocks = 24_112,
      BlockSize = 4096,
      Flags = 0x4000_0000 | 0x0000_8000, // SF_DATALESS | UF_HIDDEN
      Generation = 7,
    };
    var status = UnixStatLayouts.ParseMacStat(Bytes(ref record));
    Require(status.Device == 0x0100_0012 && status.Inode == 0xAB_CDEF && status.Size == 12_345_678, "stat gives the device, the inode and the size.");
    Require(status.ModifiedTicks == DateTimeOffset.FromUnixTimeSeconds(1_759_140_000).AddTicks(9_999_999).UtcTicks, "stat gives the modification time to the tick.");
    Require(status.BirthTicks == DateTimeOffset.FromUnixTimeSeconds(1_600_000_000).AddTicks(1).UtcTicks, "stat gives the birth time.");
    Require(status.IsDataless && status.IsHidden && !status.IsDirectory, "stat gives the dataless and hidden flags.");

    record.Birth = new MacTimespec { Seconds = 0, Nanoseconds = 0 };
    record.Flags = 0;
    var plain = UnixStatLayouts.ParseMacStat(Bytes(ref record));
    Require(plain.BirthTicks is null && !plain.IsDataless && !plain.IsHidden, "A zero birth time is no birth time; no flags are no flags.");
  }

  private static void ReadsTheFileSystemIdsOfBothSystems()
  {
    var linux = new LinuxStatfs { Type = 0xEF53, BlockSize = 4096, Blocks = 1_000_000, FileSystemId0 = 0x1234_5678, FileSystemId1 = unchecked((int)0x9ABC_DEF0), NameLength = 255 };
    Require(UnixStatLayouts.LinuxVolumeId(Bytes(ref linux)) == "78563412f0debc9a", "The file system id of ext4, derived from its UUID, is the volume id.");
    foreach (var type in new[] { 0x9123683EL, 0x2FC12FC1L })
    {
      linux.Type = type;
      Require(UnixStatLayouts.LinuxVolumeId(Bytes(ref linux)) == "78563412f0debc9a", $"The file system id of type {type:x} is the volume id.");
    }

    foreach (var type in new[] { 0x58465342L, 0x4D44L, 0x2011BAB0L, 0x01021994L, 0x794C7630L })
    {
      linux.Type = type;
      Require(UnixStatLayouts.LinuxVolumeId(Bytes(ref linux)) is null, $"XFS, FAT, exFAT, tmpfs and overlay (type {type:x}) derive their id from the device number, so they have no volume id.");
    }

    linux.Type = 0xEF53;
    linux.FileSystemId0 = 0;
    linux.FileSystemId1 = 0;
    Require(UnixStatLayouts.LinuxVolumeId(Bytes(ref linux)) is null, "A zero file system id is no volume id.");

    var mac = new MacStatfs { BlockSize = 4096, FileSystemId0 = 0x0100_0012, FileSystemId1 = 0x1A, Type = 0x1A };
    Encode(mac.TypeName, "apfs");
    Encode(mac.MountPoint, "/Volumes/Photos Å");
    Encode(mac.MountedFrom, "/dev/disk4s1");
    var (fileSystemId, typeName, mountPoint) = UnixStatLayouts.ParseMacStatfs(Bytes(ref mac));
    Require(Convert.ToHexStringLower(fileSystemId) == "120000011a000000" && typeName == "apfs" && mountPoint == "/Volumes/Photos Å", "statfs gives the macOS file system id, type and mount point.");

    var reply = new byte[32];
    BitConverter.TryWriteBytes(reply, 20u);
    var uuid = Guid.NewGuid().ToByteArray();
    uuid.CopyTo(reply, 4);
    Require(UnixStatLayouts.MacVolumeUuid(reply)?.SequenceEqual(uuid) == true, "getattrlist gives the volume UUID after the returned length.");
    var noUuid = new byte[32];
    noUuid[0] = 20;
    Require(UnixStatLayouts.MacVolumeUuid(noUuid) is null, "A volume without a UUID gives none.");
  }

  private static void ConvertsUnixTimesAsDotNetReportsFileTimes()
  {
    foreach (var (seconds, nanoseconds) in new[] { (0L, 0L), (1L, 99L), (1_759_140_000L, 123_456_789L), (-86_400L, 500L), (253_402_300_799L, 999_999_999L) })
    {
      Require(UnixStatLayouts.ToTicks(seconds, nanoseconds) == DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanoseconds / 100).UtcTicks, $"Unix time {seconds}.{nanoseconds:D9} converts as .NET's file times do.");
    }

    Require(UnixStatLayouts.ToTicks(253_402_300_800L, 0) is null && UnixStatLayouts.ToTicks(-62_135_596_801L, 0) is null && UnixStatLayouts.ToTicks(0, 1_000_000_000) is null, "A time outside .NET's range is no time.");
  }

  private static void MakesEntriesOfUnixStatuses()
  {
    var file = new UnixFileStatus(Device: 42, Inode: 7, Mode: 0x81A4, Size: 1000, ModifiedTicks: 638_000_000_000_000_000, BirthTicks: null, Flags: 0);
    var entry = FileSystemListing.ToEntry("IMG_0001.HEIC", "/photos/IMG_0001.HEIC", file, folderDevice: 42);
    Require(entry.FileId == "0000000000000007" && entry.Size == 1000 && !entry.IsDirectory && !entry.IsLink && !entry.IsHidden && !entry.IsCloudPlaceholder, "A file on its folder's device has its inode as file id.");
    Require(FileSystemListing.ToEntry("IMG_0001.HEIC", "/photos/IMG_0001.HEIC", file, folderDevice: 43).FileId is null, "A file on another device than its folder has no file id on the folder's volume.");
    var dataless = FileSystemListing.ToEntry("IMG_0002.HEIC", "/photos/IMG_0002.HEIC", file with { Flags = 0x4000_0000 }, 42);
    Require(dataless.IsCloudPlaceholder && dataless.Size == 1000, "A dataless file is a cloud placeholder with its full size.");
    Require(FileSystemListing.ToEntry("IMG_0003.HEIC", "/photos/IMG_0003.HEIC", file with { Flags = 0x8000 }, 42).IsHidden && FileSystemListing.ToEntry(".IMG_0004.HEIC.icloud", "/photos/.IMG_0004.HEIC.icloud", file, 42).IsHidden, "The hidden flag and a leading dot hide a file.");
    var folder = FileSystemListing.ToEntry("2024", "/photos/2024", file with { Mode = 0x41ED, Size = 4096 }, 42);
    Require(folder.IsDirectory && folder.Size == 0 && !folder.IsLink, "A folder has no size.");
  }

  private static void ChoosesTheModelDeviceOfEachPlatform()
  {
    var adapters = new[] { new GraphicsAdapter(0, "Discrete graphics", 0x10DE, 0x2684, true) };
    var webGpu = new WebGpuStatus(true, "plugin", adapters, null);
    var noVulkan = new WebGpuStatus(false, "plugin", Array.Empty<GraphicsAdapter>(), "WebGPU found no graphics adapter.");
    Func<WebGpuStatus> notLoaded = () => throw new InvalidOperationException("The WebGPU plugin must not be loaded.");
    var withCoreML = new ModelRuntimeLibraryStatus(true, new[] { ModelRuntimeLibrary.CoreMLProvider, ModelRuntimeLibrary.CpuProvider }, null);
    var cpuOnly = new ModelRuntimeLibraryStatus(true, new[] { ModelRuntimeLibrary.CpuProvider }, null);
    var missing = new ModelRuntimeLibraryStatus(false, Array.Empty<string>(), "ONNX Runtime did not load.");
    string States(ModelDeviceChoice choice) => string.Join(",", choice.Providers.Select(provider => $"{provider.Name}={provider.State}"));

    foreach (var platform in new[] { ModelPlatform.Windows, ModelPlatform.MacOS, ModelPlatform.Linux })
    {
      var graphics = ModelDevices.Choose(platform, null, () => webGpu, () => platform == ModelPlatform.MacOS ? withCoreML : cpuOnly);
      var coreml = platform == ModelPlatform.MacOS ? "available" : "notOnThisPlatform";
      Require(graphics.Device.Kind == ModelDeviceKind.WebGpu && graphics.Device.IsGpu && States(graphics) == $"cpu=available,webgpu=batch,coreml={coreml}", $"{platform} runs batch work on the graphics adapter through WebGPU; got {States(graphics)}.");
      var cpu = ModelDevices.Choose(platform, "cpu", notLoaded, () => cpuOnly);
      Require(cpu.Device.Kind == ModelDeviceKind.Cpu && cpu.Providers[1] is { Name: "webgpu", State: "unavailable" }, $"The cpu setting leaves the WebGPU plugin unloaded on {platform}.");
    }

    Require(ModelDevices.Choose(ModelPlatform.MacOS, "coreml", notLoaded, () => withCoreML) is { Device.Kind: ModelDeviceKind.CoreML } macCoreML && States(macCoreML) == "cpu=available,webgpu=unavailable,coreml=batch", "The coreml setting picks Core ML on macOS without the WebGPU plugin.");
    var macCpu = ModelDevices.Choose(ModelPlatform.MacOS, "coreml", notLoaded, () => cpuOnly);
    Require(macCpu.Device.Kind == ModelDeviceKind.Cpu && macCpu.Providers.Single(provider => provider.Name == "coreml") is { State: "unavailable", Reason: { Length: > 0 } }, "Without the Core ML provider macOS runs on the CPU and says why.");
    var intelMac = ModelDevices.Choose(ModelPlatform.MacOS, null, notLoaded, () => missing);
    Require(intelMac.Device.Kind == ModelDeviceKind.Cpu && intelMac.Note == missing.Reason && States(intelMac) == "cpu=unavailable,webgpu=unavailable,coreml=unavailable", $"Without a library nothing runs, and each provider of the platform says so; got {States(intelMac)}.");

    var linux = ModelDevices.Choose(ModelPlatform.Linux, null, () => noVulkan, () => cpuOnly);
    Require(linux.Device.Kind == ModelDeviceKind.Cpu && States(linux) == "cpu=batch,webgpu=unavailable,coreml=notOnThisPlatform" && linux.Note == noVulkan.Reason, $"Linux without a WebGPU adapter runs on the CPU and says why; got {States(linux)}.");
    Require(ModelDevices.Choose(ModelPlatform.Linux, "coreml", notLoaded, () => cpuOnly).Note == "Core ML runs on macOS only.", "Core ML is refused off macOS with a note.");
    var linuxWithoutLibrary = ModelDevices.Choose(ModelPlatform.Linux, "cpu", notLoaded, () => missing);
    Require(linuxWithoutLibrary.Providers[0] is { Name: "cpu", State: "unavailable" }, "The cpu setting does not hide a missing library.");
    Require(ModelDevices.Choose(ModelPlatform.Windows, "coreml", notLoaded, () => cpuOnly).Note == "Core ML runs on macOS only.", "Windows refuses Core ML without loading the WebGPU plugin.");
    foreach (var platform in Enum.GetValues<ModelPlatform>())
    {
      RequireThrows<ArgumentException>(() => ModelDevices.Choose(platform, "gpu-please", () => webGpu, () => cpuOnly), $"An unknown device setting is rejected on {platform}.");
    }
  }

  /// <summary>
  /// On Linux and macOS: a folder lists with the device and inode of each file, a rename keeps the
  /// file id, a hard link shares it, a new file gets another, and the listing's volume id is the one
  /// the file id is read with.
  /// </summary>
  private static void ListsFoldersWithDeviceAndInodeOnUnix()
  {
    if (OperatingSystem.IsWindows())
    {
      Require(!UnixFileSystem.IsSupported, "The Unix stat calls are not used on Windows.");
      return;
    }

    Require(UnixFileSystem.IsSupported, "Linux with statx, and macOS, read device and inode numbers.");
    var root = Path.Combine(Path.GetTempPath(), "minnex-unix-listing-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(root, "sub"));
    try
    {
      var photo = Path.Combine(root, "a.jpg");
      File.WriteAllBytes(photo, new byte[1234]);
      File.WriteAllBytes(Path.Combine(root, ".hidden.jpg"), new byte[1]);
      File.CreateSymbolicLink(Path.Combine(root, "link.jpg"), photo);
      Directory.CreateSymbolicLink(Path.Combine(root, "sublink"), Path.Combine(root, "sub"));
      var listing = FileSystemListing.List(root);
      Require(listing.Complete && listing.FolderFileId is { Length: > 0 }, $"The folder lists completely with its own key; got {listing.Error}.");
      if (listing.VolumeId is null)
      {
        // A temporary folder on tmpfs or overlay: no lasting volume id, so no file ids either.
        Require(listing.Entries.All(entry => entry.FileId is null) && FileSystemListing.ReadFileId(photo) is (null, null), "Without a lasting volume id no entry has a file id.");
        Console.WriteLine($"Unix listing: {Path.GetTempPath()} has no lasting volume id ({FileSystemListing.ReadVolume(root).FileSystem}); file ids not checked.");
        return;
      }

      var entries = listing.Entries.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
      Require(entries.Keys.Order(StringComparer.Ordinal).SequenceEqual(new[] { ".hidden.jpg", "a.jpg", "link.jpg", "sub", "sublink" }), $"Every entry is listed; got {string.Join(", ", entries.Keys)}.");
      var file = entries["a.jpg"];
      Require(file.FileId is { Length: 16 } && file.Size == 1234 && file.ModifiedTicks == File.GetLastWriteTimeUtc(photo).Ticks, "A file has its inode, size and the modification time .NET reports.");
      Require(entries[".hidden.jpg"].IsHidden && entries["link.jpg"].IsLink && !entries["link.jpg"].IsDirectory && entries["sublink"].IsLink && entries["sublink"].IsDirectory && entries["sub"].IsDirectory && !entries["sub"].IsLink, "Hidden files, file links and folder links are told apart.");
      Require(FileSystemListing.ReadFileId(photo) is { } read && read.FileId == file.FileId && read.VolumeId == listing.VolumeId, "Reading one file gives the listing's file id and volume id.");
      Require(FileSystemListing.ReadVolume(root).VolumeId == listing.VolumeId, "The volume of the root is the listing's volume.");

      var renamed = Path.Combine(root, "sub", "renamed.jpg");
      File.Move(photo, renamed);
      var hardLink = Path.Combine(root, "hard.jpg");
      Require(HardLink(renamed, hardLink) == 0, "The test makes a hard link.");
      File.WriteAllBytes(Path.Combine(root, "new.jpg"), new byte[1234]);
      var moved = FileSystemListing.List(Path.Combine(root, "sub")).Entries.Single(entry => entry.Name == "renamed.jpg");
      var after = FileSystemListing.List(root).Entries.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
      Require(moved.FileId == file.FileId && after["hard.jpg"].FileId == file.FileId && after["new.jpg"].FileId != file.FileId, "A move keeps the file id, a hard link shares it, and a new file has another.");
      Require(FileSystemListing.ReadFileId(Path.Combine(root, "missing.jpg")) is null, "A missing file has no file id.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void ConfiguresMacOsTlsSwitch()
  {
    var recorded = new List<(string Name, bool Value)>();
    EngineHost.ConfigureMacOsTls(false, (name, value) => recorded.Add((name, value)));
    Require(recorded.Count == 0, "Non-macOS platforms must not set the Network.framework TLS switch.");

    EngineHost.ConfigureMacOsTls(true, (name, value) => recorded.Add((name, value)));
    Require(
        recorded.Count == 1 &&
        recorded[0].Name == "System.Net.Security.UseNetworkFramework" &&
        recorded[0].Value,
        "macOS must enable System.Net.Security.UseNetworkFramework for TLS 1.3 peer connections.");
  }

  private static ReadOnlySpan<byte> Bytes<T>(ref T value) where T : struct => MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1));

  private static void Encode(Span<byte> target, string text) => System.Text.Encoding.UTF8.GetBytes(text, target);

  [DllImport("libc", EntryPoint = "link", SetLastError = true)]
  private static extern int HardLink([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string created);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static void RequireThrows<T>(Action action, string message) where T : Exception
  {
    try
    {
      action();
    }
    catch (T)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  // Linux include/uapi/linux/stat.h
  [StructLayout(LayoutKind.Sequential)]
  private struct StatxTimestamp
  {
    public long Seconds;
    public uint Nanoseconds;
    public int Reserved;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct LinuxStatx
  {
    public uint Mask;
    public uint BlockSize;
    public ulong Attributes;
    public uint LinkCount;
    public uint Uid;
    public uint Gid;
    public ushort Mode;
    public ushort Spare0;
    public ulong Inode;
    public ulong Size;
    public ulong Blocks;
    public ulong AttributesMask;
    public StatxTimestamp Access;
    public StatxTimestamp Birth;
    public StatxTimestamp Change;
    public StatxTimestamp Modification;
    public uint RdevMajor;
    public uint RdevMinor;
    public uint DeviceMajor;
    public uint DeviceMinor;
    public ulong MountId;
    public uint DirectIoMemoryAlignment;
    public uint DirectIoOffsetAlignment;
    public ulong Subvolume;
    public uint AtomicWriteUnitMin;
    public uint AtomicWriteUnitMax;
    public uint AtomicWriteSegmentsMax;
    public uint DirectIoReadOffsetAlignment;
    public uint AtomicWriteUnitMaxOptimal;
    public uint Spare2;
    public Spare64 Spare3;
  }

  [InlineArray(8)]
  private struct Spare64
  {
    private ulong element;
  }

  // Linux include/uapi/asm-generic/statfs.h with a 64-bit __statfs_word.
  [StructLayout(LayoutKind.Sequential)]
  private struct LinuxStatfs
  {
    public long Type;
    public long BlockSize;
    public long Blocks;
    public long FreeBlocks;
    public long AvailableBlocks;
    public long Files;
    public long FreeFiles;
    public int FileSystemId0;
    public int FileSystemId1;
    public long NameLength;
    public long FragmentSize;
    public long Flags;
    public Spare4Words Spare;
  }

  [InlineArray(4)]
  private struct Spare4Words
  {
    private long element;
  }

  // macOS sys/stat.h __DARWIN_STRUCT_STAT64
  [StructLayout(LayoutKind.Sequential)]
  private struct MacTimespec
  {
    public long Seconds;
    public long Nanoseconds;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct MacStat
  {
    public int Device;
    public ushort Mode;
    public ushort LinkCount;
    public ulong Inode;
    public uint Uid;
    public uint Gid;
    public int RawDevice;
    public MacTimespec Access;
    public MacTimespec Modification;
    public MacTimespec Change;
    public MacTimespec Birth;
    public long Size;
    public long Blocks;
    public int BlockSize;
    public uint Flags;
    public uint Generation;
    public int LowSpare;
    public long HighSpare0;
    public long HighSpare1;
  }

  // macOS sys/mount.h __DARWIN_STRUCT_STATFS64
  [StructLayout(LayoutKind.Sequential)]
  private struct MacStatfs
  {
    public uint BlockSize;
    public int IoSize;
    public ulong Blocks;
    public ulong FreeBlocks;
    public ulong AvailableBlocks;
    public ulong Files;
    public ulong FreeFiles;
    public int FileSystemId0;
    public int FileSystemId1;
    public uint Owner;
    public uint Type;
    public uint Flags;
    public uint SubType;
    public TypeNameBytes TypeName;
    public PathBytes MountPoint;
    public PathBytes MountedFrom;
    public uint ExtendedFlags;
    public Reserved7 Reserved;
  }

  [InlineArray(16)]
  private struct TypeNameBytes
  {
    private byte element;
  }

  [InlineArray(1024)]
  private struct PathBytes
  {
    private byte element;
  }

  [InlineArray(7)]
  private struct Reserved7
  {
    private uint element;
  }
}
