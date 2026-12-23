using System.Diagnostics;
using System.Runtime.InteropServices;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

public enum PipelineDiskKind
{
  Unknown,
  Hdd,
  Ssd,
}

public sealed record PipelineHardwareFacts(
    int CpuCores,
    long AvailableMemoryBytes,
    PipelineDiskKind DiskKind,
    bool HasGpu);

public interface IPipelineHardwareFactsProvider
{
  PipelineHardwareFacts Detect();
}

public sealed class DefaultPipelineHardwareFactsProvider : IPipelineHardwareFactsProvider
{
  public PipelineHardwareFacts Detect()
  {
    var cpuCores = Math.Max(1, Environment.ProcessorCount);
    var memoryInfo = GC.GetGCMemoryInfo();
    var availableMemory = memoryInfo.TotalAvailableMemoryBytes > 0
        ? memoryInfo.TotalAvailableMemoryBytes
        : 0;
    return new PipelineHardwareFacts(cpuCores, availableMemory, DetectDiskKind(), DetectGpuPresence());
  }

  private static PipelineDiskKind DetectDiskKind()
  {
    if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
    {
      var output = RunHardwareProbe("/usr/sbin/diskutil", "info /");
      if (output.Contains("Solid State:               Yes", StringComparison.OrdinalIgnoreCase)
          || output.Contains("SSD", StringComparison.OrdinalIgnoreCase))
      {
        return PipelineDiskKind.Ssd;
      }

      if (output.Contains("Solid State:               No", StringComparison.OrdinalIgnoreCase)
          || output.Contains("Rotational", StringComparison.OrdinalIgnoreCase))
      {
        return PipelineDiskKind.Hdd;
      }
    }

    if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
    {
      try
      {
        var rootDevice = ResolveLinuxRootRotationalDevice();
        if (rootDevice is not null)
        {
          var value = File.ReadAllText(Path.Combine("/sys/class/block", rootDevice, "queue", "rotational")).Trim();
          if (value == "0")
          {
            return PipelineDiskKind.Ssd;
          }

          if (value == "1")
          {
            return PipelineDiskKind.Hdd;
          }
        }
      }
      catch (IOException)
      {
        return PipelineDiskKind.Unknown;
      }
      catch (UnauthorizedAccessException)
      {
        return PipelineDiskKind.Unknown;
      }
    }

    return PipelineDiskKind.Unknown;
  }

  private static string? ResolveLinuxRootRotationalDevice()
  {
    var output = RunHardwareProbe("/bin/df", "--output=source /");
    var source = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).FirstOrDefault();
    if (source is null || !source.StartsWith("/dev/", StringComparison.Ordinal))
    {
      return null;
    }

    foreach (var candidate in LinuxRootDeviceCandidates(source))
    {
      if (IsSafeLinuxBlockDeviceName(candidate) && File.Exists(Path.Combine("/sys/class/block", candidate, "queue", "rotational")))
      {
        return candidate;
      }
    }

    return null;
  }

  private static IEnumerable<string> LinuxRootDeviceCandidates(string source)
  {
    var deviceName = Path.GetFileName(source);
    if (!string.IsNullOrWhiteSpace(deviceName))
    {
      foreach (var candidate in LinuxBlockDeviceCandidates(deviceName))
      {
        yield return candidate;
        foreach (var slave in LinuxSlaveBlockDevices(candidate))
        {
          yield return slave;
        }
      }
    }

    if (source.StartsWith("/dev/mapper/", StringComparison.Ordinal) || source.StartsWith("/dev/dm-", StringComparison.Ordinal))
    {
      var resolved = RunHardwareProbe("/bin/readlink", $"-f {source}").Trim();
      var resolvedName = Path.GetFileName(resolved);
      if (!string.IsNullOrWhiteSpace(resolvedName))
      {
        foreach (var candidate in LinuxBlockDeviceCandidates(resolvedName))
        {
          yield return candidate;
          foreach (var slave in LinuxSlaveBlockDevices(candidate))
          {
            yield return slave;
          }
        }
      }
    }
  }

  private static IEnumerable<string> LinuxSlaveBlockDevices(string deviceName)
  {
    if (!IsSafeLinuxBlockDeviceName(deviceName))
    {
      yield break;
    }

    var slavesPath = Path.Combine("/sys/class/block", deviceName, "slaves");
    if (!Directory.Exists(slavesPath))
    {
      yield break;
    }

    foreach (var slavePath in Directory.EnumerateDirectories(slavesPath))
    {
      var slaveName = Path.GetFileName(slavePath);
      if (IsSafeLinuxBlockDeviceName(slaveName))
      {
        yield return slaveName;
      }
    }
  }

  private static IEnumerable<string> LinuxBlockDeviceCandidates(string deviceName)
  {
    yield return deviceName;
    if (deviceName.Contains('p', StringComparison.Ordinal) && char.IsDigit(deviceName[^1]))
    {
      var partitionMarker = deviceName.LastIndexOf('p');
      if (partitionMarker > 0)
      {
        yield return deviceName[..partitionMarker];
      }
    }

    var trimmed = deviceName.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
    if (!string.Equals(trimmed, deviceName, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(trimmed))
    {
      yield return trimmed;
    }
  }

  private static bool IsSafeLinuxBlockDeviceName(string? deviceName) =>
      !string.IsNullOrWhiteSpace(deviceName)
      && deviceName.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

  /// <summary>
  /// Whether the model runtime has a graphics device for batch work: the device it chooses for the
  /// configured setting (<see cref="ModelDevices.Choose(string?)"/>), which is a graphics adapter
  /// the WebGPU plugin can run on, or Core ML on macOS when asked for.
  /// </summary>
  private static bool DetectGpuPresence()
  {
    try
    {
      return ModelDevices.Choose(Environment.GetEnvironmentVariable(ModelDevices.EnvironmentName)).Device.IsGpu;
    }
    catch (ArgumentException)
    {
      // An unknown setting stops the engine at startup with its message; it has no graphics device.
      return false;
    }
  }

  private static string RunHardwareProbe(string fileName, string arguments)
  {
    if (!File.Exists(fileName))
    {
      return string.Empty;
    }

    try
    {
      using var process = new Process
      {
        StartInfo = new ProcessStartInfo(fileName, arguments)
        {
          RedirectStandardOutput = true,
          RedirectStandardError = false,
          UseShellExecute = false,
          CreateNoWindow = true,
        },
      };
      if (!process.Start())
      {
        return string.Empty;
      }

      var outputTask = process.StandardOutput.ReadToEndAsync();
      if (!process.WaitForExit(milliseconds: 750))
      {
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        return string.Empty;
      }

      return outputTask.GetAwaiter().GetResult();
    }
    catch (Exception)
    {
      return string.Empty;
    }
  }
}

public sealed record PipelineParallelismProfileDefinition(
    string Name,
    int SubtaskSlots,
    int StreamingItemWorkers,
    int ConvergenceBudget,
    IReadOnlyDictionary<PipelineExecutionClass, int> ItemWorkersByExecutionClass,
    PipelineHardwareFacts HardwareFacts);

public sealed class PipelineParallelismProfileResolver
{
  private readonly IPipelineHardwareFactsProvider hardwareFactsProvider;
  private PipelineHardwareFacts? cachedHardwareFacts;

  public PipelineParallelismProfileResolver(IPipelineHardwareFactsProvider? hardwareFactsProvider = null)
  {
    this.hardwareFactsProvider = hardwareFactsProvider ?? new DefaultPipelineHardwareFactsProvider();
  }

  public PipelineParallelismProfileDefinition ResolveProfile(string profile)
  {
    if (string.IsNullOrWhiteSpace(profile))
    {
      throw new ArgumentException("Parallelism profile must be non-empty.", nameof(profile));
    }

    var hardware = cachedHardwareFacts ??= hardwareFactsProvider.Detect();
    var cpuCores = Math.Max(1, hardware.CpuCores);
    var memoryWorkerLimit = MemoryWorkerLimit(hardware);
    return profile.Trim().ToLowerInvariant() switch
    {
      "safe" => CreateDefinition("safe", 2, 1, 1, hardware),
      "standard" => CreateDefinition("standard", Math.Min(Math.Max(1, cpuCores / 2), memoryWorkerLimit), Math.Min(Math.Max(2, cpuCores / 4), memoryWorkerLimit), SweepBudget(cpuCores), hardware),
      "full" => CreateDefinition("full", Math.Min(cpuCores, memoryWorkerLimit), Math.Min(Math.Max(1, cpuCores / 2), memoryWorkerLimit), Math.Max(2, SweepBudget(cpuCores)), hardware),
      "max" => CreateDefinition("max", Math.Min(cpuCores + 2, memoryWorkerLimit + 2), Math.Min(MaxStreamingWorkers(cpuCores, hardware), memoryWorkerLimit), Math.Max(3, SweepBudget(cpuCores)), hardware),
      _ => throw new ArgumentException($"Unknown parallelism profile '{profile}'.", nameof(profile)),
    };
  }

  public PipelineParallelismConfig ResolveForJob(string profile, PipelineParallelismConfig? overrides, IEnumerable<PipelineDagNode> dagNodes)
  {
    var definition = ResolveProfile(profile);
    var stageOverrides = dagNodes.ToDictionary(
        node => node.StageId,
        node => new PipelineStageParallelismOverride(ItemWorkersFor(definition, node)),
        StageIdComparer.Instance);

    if (overrides?.StageOverrides is not null)
    {
      foreach (var (stageId, stageOverride) in overrides.StageOverrides)
      {
        if (!stageOverrides.TryGetValue(stageId, out var profileOverride))
        {
          throw new ArgumentException($"Unknown stage override '{stageId.Value}'.", nameof(overrides));
        }

        if (stageOverride.ItemWorkers is null)
        {
          stageOverrides[stageId] = profileOverride;
          continue;
        }

        stageOverrides[stageId] = stageOverride;
      }
    }

    return new PipelineParallelismConfig(
        overrides?.SubtaskSlots ?? definition.SubtaskSlots,
        stageOverrides,
        overrides?.ConvergenceBudget ?? definition.ConvergenceBudget);
  }

  /// <summary>
  /// How many convergence sweeps run at once. A streaming sweep holds its slot for a whole import, so
  /// with one slot every later sweep waits for the import to end; a few slots let the sweeps of
  /// different features stream side by side while their passes stay short database work.
  /// </summary>
  internal static int SweepBudget(int cpuCores) => Math.Clamp(cpuCores / 8, 2, 4);

  private static PipelineParallelismProfileDefinition CreateDefinition(string name, int subtaskSlots, int streamingWorkers, int convergenceBudget, PipelineHardwareFacts hardware)
  {
    var itemWorkers = new Dictionary<PipelineExecutionClass, int>
    {
      [PipelineExecutionClass.StreamingItemWorker] = Math.Max(1, streamingWorkers),
      [PipelineExecutionClass.ConvergenceSweep] = 1,
      // A provider stage over local data (place naming) uses the streaming budget; a stage that
      // calls a rate-limited service keeps to its own lane profile's maximum.
      [PipelineExecutionClass.ProviderBound] = Math.Max(1, streamingWorkers),
      [PipelineExecutionClass.ModelBoundBatch] = hardware.HasGpu ? Math.Max(1, Math.Min(2, streamingWorkers)) : 1,
    };
    return new PipelineParallelismProfileDefinition(name, Math.Max(1, subtaskSlots), Math.Max(1, streamingWorkers), Math.Max(1, convergenceBudget), itemWorkers, hardware);
  }

  private static int MaxStreamingWorkers(int cpuCores, PipelineHardwareFacts hardware)
  {
    if (hardware.DiskKind == PipelineDiskKind.Hdd)
    {
      return Math.Max(1, Math.Min(2, cpuCores));
    }

    return cpuCores;
  }

  private static int MemoryWorkerLimit(PipelineHardwareFacts hardware)
  {
    if (hardware.AvailableMemoryBytes <= 0)
    {
      return int.MaxValue / 2;
    }

    const long bytesPerWorker = 512L * 1024 * 1024;
    return Math.Max(1, (int)Math.Min(int.MaxValue / 2L, hardware.AvailableMemoryBytes / bytesPerWorker));
  }

  private static int ItemWorkersFor(PipelineParallelismProfileDefinition definition, PipelineDagNode node) =>
      definition.ItemWorkersByExecutionClass.TryGetValue(node.ExecutionClass, out var itemWorkers)
          ? Math.Max(1, itemWorkers)
          : 1;

  private sealed class StageIdComparer : IEqualityComparer<StageId>
  {
    public static readonly StageIdComparer Instance = new();

    public bool Equals(StageId x, StageId y) => string.Equals(x.Value, y.Value, StringComparison.Ordinal);

    public int GetHashCode(StageId obj) => StringComparer.Ordinal.GetHashCode(obj.Value);
  }
}
