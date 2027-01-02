using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <param name="ExternalToolConcurrencyLimit">
/// Slots of the shared external tool gate. Null means <see cref="DefaultExternalToolConcurrencyLimit"/>.
/// </param>
public sealed record PipelineResourceGovernorOptions(
    double MemoryPressureThreshold = 0.70,
    long DiskFreeSpaceThresholdBytes = 1_073_741_824,
    string? DiskMonitorPath = null,
    int? ExternalToolConcurrencyLimit = null,
    TimeSpan? ProviderBaseBackoff = null,
    TimeSpan? ProviderMaxBackoff = null,
    IReadOnlySet<StageId>? DiskConstrainedStageIds = null,
    IReadOnlyDictionary<StageId, StageId>? ProviderIdsByStage = null,
    double? MemoryExhaustionThreshold = null)
{
  /// <summary>Default hard memory limit where every profile stops starting or running work.</summary>
  public const double DefaultMemoryExhaustionThreshold = 0.95;

  /// <summary>Half the logical cores, and at least four.</summary>
  public static int DefaultExternalToolConcurrencyLimit => Math.Max(4, Environment.ProcessorCount / 2);

  /// <summary>
  /// The active hard memory limit. When not set explicitly, tracks the higher of
  /// <see cref="DefaultMemoryExhaustionThreshold"/> and <see cref="MemoryPressureThreshold"/>.
  /// </summary>
  public double EffectiveMemoryExhaustionThreshold =>
      MemoryExhaustionThreshold ?? Math.Max(DefaultMemoryExhaustionThreshold, MemoryPressureThreshold);

  public static PipelineResourceGovernorOptions CreateDefault() => new();

  public static PipelineResourceGovernorOptions FromEnvironment(Func<string, string?> getEnvironmentVariable)
  {
    ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
    var defaults = CreateDefault();
    return defaults with
    {
      MemoryPressureThreshold = ReadOptionalDouble(
            getEnvironmentVariable,
            "MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD",
            defaults.MemoryPressureThreshold),
      MemoryExhaustionThreshold = ReadOptionalNullableDouble(
            getEnvironmentVariable,
            "MINNEX_RESOURCE_MEMORY_EXHAUSTION_THRESHOLD",
            defaults.MemoryExhaustionThreshold),
      DiskFreeSpaceThresholdBytes = ReadOptionalLong(
            getEnvironmentVariable,
            "MINNEX_RESOURCE_DISK_FREE_SPACE_THRESHOLD_BYTES",
            defaults.DiskFreeSpaceThresholdBytes),
      DiskMonitorPath = ReadOptionalString(
            getEnvironmentVariable,
            "MINNEX_RESOURCE_DISK_MONITOR_PATH",
            defaults.DiskMonitorPath),
      ExternalToolConcurrencyLimit = ReadOptionalInt(
            getEnvironmentVariable,
            "MINNEX_RESOURCE_EXTERNAL_TOOL_CONCURRENCY_LIMIT",
            defaults.ExternalToolConcurrencyLimit),
    };
  }

  private static double? ReadOptionalNullableDouble(Func<string, string?> getEnvironmentVariable, string name, double? defaultValue)
  {
    var value = getEnvironmentVariable(name);
    if (string.IsNullOrWhiteSpace(value))
    {
      return defaultValue;
    }

    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
        || !double.IsFinite(parsed))
    {
      throw new ArgumentException($"{name} must be a finite number.");
    }

    return parsed;
  }

  private static double ReadOptionalDouble(Func<string, string?> getEnvironmentVariable, string name, double defaultValue)
  {
    var value = getEnvironmentVariable(name);
    if (string.IsNullOrWhiteSpace(value))
    {
      return defaultValue;
    }

    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
        || !double.IsFinite(parsed))
    {
      throw new ArgumentException($"{name} must be a finite number.");
    }

    return parsed;
  }

  private static long ReadOptionalLong(Func<string, string?> getEnvironmentVariable, string name, long defaultValue)
  {
    var value = getEnvironmentVariable(name);
    if (string.IsNullOrWhiteSpace(value))
    {
      return defaultValue;
    }

    if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
    {
      throw new ArgumentException($"{name} must be an integer.");
    }

    return parsed;
  }

  private static int? ReadOptionalInt(Func<string, string?> getEnvironmentVariable, string name, int? defaultValue)
  {
    var value = getEnvironmentVariable(name);
    if (string.IsNullOrWhiteSpace(value))
    {
      return defaultValue;
    }

    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
    {
      throw new ArgumentException($"{name} must be an integer.");
    }

    return parsed;
  }

  private static string? ReadOptionalString(Func<string, string?> getEnvironmentVariable, string name, string? defaultValue)
  {
    var value = getEnvironmentVariable(name);
    return string.IsNullOrWhiteSpace(value) ? defaultValue : value;
  }
}

public sealed record PipelineResourceSnapshot(
    long? MemoryLoadBytes,
    long? TotalAvailableMemoryBytes,
    long? DiskAvailableFreeSpaceBytes);

public interface IPipelineResourceProbe
{
  PipelineResourceSnapshot Capture(string diskMonitorPath);
}

public interface IPipelineResourceGovernor
{
  PipelineResourceDecision EvaluateSubtask(PipelineResourceContext context);

  PipelineResourceDecision EvaluateItem(PipelineResourceContext context, int configuredItemWorkerCap);

  /// <summary>
  /// Blocks until a slot of the shared external tool gate is free. Transient tool processes
  /// (magick, ffmpeg, ffprobe, exiftool) hold one slot while they run; acquisitions never
  /// nest. Throws <see cref="OperationCanceledException"/> when the token is cancelled first.
  /// </summary>
  IDisposable AcquireExternalToolSlot(CancellationToken cancellationToken);

  void RecordIoSample(PipelineResourceContext context, long bytesRead, TimeSpan elapsed);

  void RecordProviderRateLimit(StageId stageId, StageId providerId, TimeSpan? retryAfter, DateTimeOffset now);

  IReadOnlyList<StageId> BackedOffProviderIds(DateTimeOffset now);
}

public sealed record PipelineResourceContext(
    string JobId,
    string? SubtaskId,
    StageId StageId,
    PipelineExecutionClass ExecutionClass,
    JsonElement JobParams,
    DateTimeOffset Now,
    string Profile = "standard");

public sealed record PipelineResourceDecision(
    bool CanProceed,
    int? ItemWorkerCap,
    IReadOnlyList<PipelineResourceWarning> Warnings)
{
  public static PipelineResourceDecision Proceed { get; } = new(true, null, Array.Empty<PipelineResourceWarning>());
}

public sealed record PipelineResourceWarning(
    string WarningType,
    string Message,
    EventPriority Priority,
    object? Details = null);

public sealed class PipelineExternalToolLease : IDisposable
{
  private readonly Action? release;
  private int disposed;

  public PipelineExternalToolLease(Action? release) => this.release = release;

  public void Dispose()
  {
    if (Interlocked.Exchange(ref disposed, 1) == 0)
    {
      release?.Invoke();
    }
  }
}

public sealed class DefaultPipelineResourceProbe : IPipelineResourceProbe
{
  private static string? NearestExistingFolder(string path)
  {
    for (var current = path; current is not null; current = Path.GetDirectoryName(current))
    {
      if (Directory.Exists(current))
      {
        return current;
      }
    }

    return null;
  }

  public PipelineResourceSnapshot Capture(string diskMonitorPath)
  {
    var memory = GC.GetGCMemoryInfo();
    long? diskFreeSpaceBytes = null;
    if (!string.IsNullOrWhiteSpace(diskMonitorPath))
    {
      try
      {
        // On Linux and macOS the drive of a path is the mount that holds it, so the nearest existing
        // folder of the path is given.
        var root = OperatingSystem.IsWindows() ? Path.GetPathRoot(Path.GetFullPath(diskMonitorPath)) : NearestExistingFolder(Path.GetFullPath(diskMonitorPath));
        if (!string.IsNullOrWhiteSpace(root))
        {
          var drive = new DriveInfo(root);
          if (drive.IsReady)
          {
            diskFreeSpaceBytes = drive.AvailableFreeSpace;
          }
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
      {
        diskFreeSpaceBytes = null;
      }
    }

    return new PipelineResourceSnapshot(
        memory.MemoryLoadBytes,
        memory.TotalAvailableMemoryBytes,
        diskFreeSpaceBytes);
  }
}

public sealed class PipelineResourceGovernor : IPipelineResourceGovernor
{
  private readonly object gate = new();
  private readonly PipelineResourceGovernorOptions options;
  private readonly IPipelineResourceProbe probe;
  private readonly IAiExecutionPolicy? aiExecutionPolicy;
  private readonly Func<bool>? hasActiveRemotePool;
  private readonly Dictionary<string, ProviderBackoffState> providerBackoffs = new(StringComparer.Ordinal);
  private readonly Dictionary<string, string> providerIdsByStage = new(StringComparer.Ordinal);
  private readonly Dictionary<string, PipelineAdaptiveIoThrottle> adaptiveIoByKey = new(StringComparer.Ordinal);
  private readonly HashSet<string> diskConstrainedStageIds;
  private readonly SemaphoreSlim externalToolSlots;

  public PipelineResourceGovernor(
      PipelineResourceGovernorOptions? options = null,
      IPipelineResourceProbe? probe = null,
      IAiExecutionPolicy? aiExecutionPolicy = null,
      Func<bool>? hasActiveRemotePool = null)
  {
    this.options = NormalizeOptions(options ?? PipelineResourceGovernorOptions.CreateDefault());
    this.probe = probe ?? new DefaultPipelineResourceProbe();
    this.aiExecutionPolicy = aiExecutionPolicy;
    this.hasActiveRemotePool = hasActiveRemotePool;
    diskConstrainedStageIds = new HashSet<string>((this.options.DiskConstrainedStageIds ?? Enumerable.Empty<StageId>()).Select(stageId => stageId.Value), StringComparer.Ordinal);
    var toolSlots = this.options.ExternalToolConcurrencyLimit ?? PipelineResourceGovernorOptions.DefaultExternalToolConcurrencyLimit;
    externalToolSlots = new SemaphoreSlim(toolSlots, toolSlots);
    if (this.options.ProviderIdsByStage is not null)
    {
      foreach (var (stageId, providerId) in this.options.ProviderIdsByStage)
      {
        providerIdsByStage[stageId.Value] = providerId.Value;
      }
    }
  }

  private static bool IsAiStage(PipelineResourceContext context) =>
      context.ExecutionClass == PipelineExecutionClass.ModelBoundBatch
      || context.StageId == AiStages.RecognizeMealStageId
      || context.StageId == AiStages.ReadImageStageId
      || context.StageId == AiStages.UpdateStatisticsStageId;

  private bool TryGetAiPolicyHold(PipelineResourceContext context, out PipelineResourceWarning warning)
  {
    if (!IsAiStage(context) || aiExecutionPolicy is null)
    {
      warning = null!;
      return false;
    }

    if (aiExecutionPolicy.IsLibraryAiPaused)
    {
      warning = new PipelineResourceWarning(
          "ai_library_paused",
          aiExecutionPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.",
          EventPriority.High,
          new { resource = "ai_policy", scope = "library_pause", stageId = context.StageId.Value });
      return true;
    }

    if (context.StageId != AiStages.RecognizeMealStageId
        && !aiExecutionPolicy.IsLocalWorkerEnabled
        && hasActiveRemotePool?.Invoke() != true)
    {
      warning = new PipelineResourceWarning(
          "local_ai_worker_disabled",
          "This computer is turned off for AI jobs.",
          EventPriority.High,
          new { resource = "ai_policy", scope = "local_worker_disabled", stageId = context.StageId.Value });
      return true;
    }

    warning = null!;
    return false;
  }

  public PipelineResourceDecision EvaluateSubtask(PipelineResourceContext context)
  {
    var warnings = new List<PipelineResourceWarning>();
    if (TryGetAiPolicyHold(context, out var aiHold))
    {
      warnings.Add(aiHold);
      return new PipelineResourceDecision(false, null, warnings);
    }

    var snapshot = probe.Capture(DiskMonitorPath());
    if (IsMemoryExhausted(snapshot))
    {
      warnings.Add(MemoryExhaustedWarning(snapshot));
      return new PipelineResourceDecision(false, null, warnings);
    }

    if (IsMemoryPressure(snapshot, context.Profile))
    {
      warnings.Add(MemoryWarning(snapshot));
      return new PipelineResourceDecision(false, null, warnings);
    }

    if (IsDiskPressure(snapshot) && IsDiskConstrained(context))
    {
      warnings.Add(DiskWarning(snapshot));
      return new PipelineResourceDecision(false, null, warnings);
    }

    if (TryGetProviderBackoff(context, out var providerWarning))
    {
      warnings.Add(providerWarning);
      return new PipelineResourceDecision(false, null, warnings);
    }

    return warnings.Count == 0 ? PipelineResourceDecision.Proceed : new PipelineResourceDecision(true, null, warnings);
  }

  public PipelineResourceDecision EvaluateItem(PipelineResourceContext context, int configuredItemWorkerCap)
  {
    var warnings = new List<PipelineResourceWarning>();
    if (TryGetAiPolicyHold(context, out var aiHold))
    {
      warnings.Add(aiHold);
      return new PipelineResourceDecision(false, 0, warnings);
    }

    var effectiveCap = Math.Max(1, configuredItemWorkerCap);
    var canProceed = true;
    var snapshot = probe.Capture(DiskMonitorPath());
    if (IsMemoryExhausted(snapshot))
    {
      canProceed = false;
      effectiveCap = 0;
      warnings.Add(MemoryExhaustedWarning(snapshot));
    }
    else if (IsMemoryPressure(snapshot, context.Profile))
    {
      effectiveCap = 1;
      warnings.Add(MemoryWarning(snapshot));
    }

    if (IsDiskPressure(snapshot) && IsDiskConstrained(context))
    {
      canProceed = false;
      effectiveCap = 0;
      warnings.Add(DiskWarning(snapshot));
    }

    if (TryGetProviderBackoff(context, out var providerWarning))
    {
      canProceed = false;
      warnings.Add(providerWarning);
    }

    var decision = new PipelineResourceDecision(canProceed, effectiveCap, warnings);
    if (!IsFingerprintStage(context) || !canProceed)
    {
      return decision;
    }

    lock (gate)
    {
      var throttle = AdaptiveIoFor(context);
      var settings = FingerprintStageSettings.FromJobParams(context.JobParams);
      return throttle.Apply(Math.Max(1, configuredItemWorkerCap), settings, decision);
    }
  }

  public void RecordIoSample(PipelineResourceContext context, long bytesRead, TimeSpan elapsed)
  {
    if (!IsFingerprintStage(context))
    {
      return;
    }

    lock (gate)
    {
      AdaptiveIoFor(context).RecordSample(bytesRead, elapsed);
    }
  }

  private int externalToolWaiters;

  /// <summary>Number of callers currently waiting for an external tool slot.</summary>
  internal int ExternalToolWaiters => Volatile.Read(ref externalToolWaiters);

  public IDisposable AcquireExternalToolSlot(CancellationToken cancellationToken)
  {
    if (!externalToolSlots.Wait(0, cancellationToken))
    {
      Interlocked.Increment(ref externalToolWaiters);
      try
      {
        externalToolSlots.Wait(cancellationToken);
      }
      finally
      {
        Interlocked.Decrement(ref externalToolWaiters);
      }
    }

    return new PipelineExternalToolLease(() => externalToolSlots.Release());
  }

  public void RecordProviderRateLimit(StageId stageId, StageId providerId, TimeSpan? retryAfter, DateTimeOffset now)
  {
    var baseBackoff = options.ProviderBaseBackoff ?? TimeSpan.FromSeconds(1);
    var maxBackoff = options.ProviderMaxBackoff ?? TimeSpan.FromMinutes(5);
    lock (gate)
    {
      providerIdsByStage[stageId.Value] = providerId.Value;
      providerBackoffs.TryGetValue(providerId.Value, out var existing);
      var attempt = retryAfter is null ? Math.Min(30, existing.Attempt + 1) : 0;
      var exponentialSeconds = Math.Pow(2, attempt) * baseBackoff.TotalSeconds;
      var computedBackoff = TimeSpan.FromSeconds(Math.Min(maxBackoff.TotalSeconds, exponentialSeconds));
      var effectiveBackoff = retryAfter is { } retryAfterValue && retryAfterValue > TimeSpan.Zero
          ? retryAfterValue
          : computedBackoff;
      if (effectiveBackoff > maxBackoff)
      {
        effectiveBackoff = maxBackoff;
      }

      providerBackoffs[providerId.Value] = new ProviderBackoffState(attempt, now.Add(effectiveBackoff));
    }
  }

  public IReadOnlyList<StageId> BackedOffProviderIds(DateTimeOffset now)
  {
    lock (gate)
    {
      PruneExpiredProviderBackoffs(now);
      return providerBackoffs.Keys.Select(key => new StageId(key)).ToArray();
    }
  }

  private bool TryGetProviderBackoff(PipelineResourceContext context, out PipelineResourceWarning warning)
  {
    lock (gate)
    {
      PruneExpiredProviderBackoffs(context.Now);
      var providerId = ProviderIdForStage(context.StageId);
      if (providerBackoffs.TryGetValue(providerId, out var backoff) && backoff.Until > context.Now)
      {
        warning = new PipelineResourceWarning(
            "provider_rate_limited",
            $"Provider '{providerId}' is rate limited until {FormatUtc(backoff.Until)}.",
            EventPriority.High,
            new
            {
              resource = "provider",
              providerId,
              stageId = context.StageId.Value,
              backoffUntil = FormatUtc(backoff.Until),
            });
        return true;
      }
    }

    warning = null!;
    return false;
  }

  private string ProviderIdForStage(StageId stageId) =>
      providerIdsByStage.TryGetValue(stageId.Value, out var providerId) ? providerId : stageId.Value;

  private void PruneExpiredProviderBackoffs(DateTimeOffset now)
  {
    foreach (var providerId in providerBackoffs.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToArray())
    {
      providerBackoffs.Remove(providerId);
    }
  }

  private PipelineAdaptiveIoThrottle AdaptiveIoFor(PipelineResourceContext context)
  {
    var key = $"{context.JobId}\u001f{context.StageId.Value}";
    if (!adaptiveIoByKey.TryGetValue(key, out var throttle))
    {
      throttle = new PipelineAdaptiveIoThrottle();
      adaptiveIoByKey[key] = throttle;
    }

    return throttle;
  }

  private static bool IsFingerprintStage(PipelineResourceContext context) =>
      context.StageId == PipelineReferenceStages.FingerprintStageId;

  private bool IsDiskConstrained(PipelineResourceContext context) =>
      diskConstrainedStageIds.Contains(context.StageId.Value)
      || context.StageId == PipelineReferenceStages.FingerprintStageId
      || JsonStageArrayContains(context.JobParams, "diskConstrainedStages", context.StageId)
      || context.ExecutionClass == PipelineExecutionClass.ModelBoundBatch;

  internal static bool SkipsMemoryPressure(string? profile) =>
      string.Equals(profile, "full", StringComparison.OrdinalIgnoreCase)
      || string.Equals(profile, "max", StringComparison.OrdinalIgnoreCase);

  private bool IsMemoryExhausted(PipelineResourceSnapshot snapshot) =>
      snapshot.MemoryLoadBytes is { } memoryLoad
      && snapshot.TotalAvailableMemoryBytes is { } totalAvailable
      && totalAvailable > 0
      && memoryLoad >= totalAvailable * options.EffectiveMemoryExhaustionThreshold;

  private bool IsMemoryPressure(PipelineResourceSnapshot snapshot, string? profile) =>
      !SkipsMemoryPressure(profile)
      && snapshot.MemoryLoadBytes is { } memoryLoad
      && snapshot.TotalAvailableMemoryBytes is { } totalAvailable
      && totalAvailable > 0
      && memoryLoad >= totalAvailable * options.MemoryPressureThreshold;

  private bool IsDiskPressure(PipelineResourceSnapshot snapshot) =>
      snapshot.DiskAvailableFreeSpaceBytes is { } available
      && available >= 0
      && available < options.DiskFreeSpaceThresholdBytes;

  private static int MemoryPercent(PipelineResourceSnapshot snapshot)
  {
    if (snapshot.MemoryLoadBytes is not { } memoryLoad
        || snapshot.TotalAvailableMemoryBytes is not { } totalAvailable
        || totalAvailable <= 0)
    {
      return 0;
    }

    return (int)Math.Clamp(Math.Round((double)memoryLoad * 100.0 / totalAvailable, MidpointRounding.AwayFromZero), 0, 100);
  }

  private PipelineResourceWarning MemoryWarning(PipelineResourceSnapshot snapshot)
  {
    var percent = MemoryPercent(snapshot);
    return new(
        "memory_pressure",
        $"Slowed down: memory {percent} % in use",
        EventPriority.High,
        new
        {
          resource = "memory",
          percent,
          memoryLoadBytes = snapshot.MemoryLoadBytes,
          totalAvailableMemoryBytes = snapshot.TotalAvailableMemoryBytes,
          threshold = options.MemoryPressureThreshold,
        });
  }

  private PipelineResourceWarning MemoryExhaustedWarning(PipelineResourceSnapshot snapshot)
  {
    var percent = MemoryPercent(snapshot);
    return new(
        "memory_exhausted",
        $"Paused for memory: {percent} % in use",
        EventPriority.Critical,
        new
        {
          resource = "memory",
          percent,
          memoryLoadBytes = snapshot.MemoryLoadBytes,
          totalAvailableMemoryBytes = snapshot.TotalAvailableMemoryBytes,
          threshold = options.EffectiveMemoryExhaustionThreshold,
        });
  }

  private PipelineResourceWarning DiskWarning(PipelineResourceSnapshot snapshot) => new(
      "disk_pressure",
      "Paused: low free space on the library drive",
      EventPriority.Critical,
      new
      {
        resource = "disk",
        availableFreeSpaceBytes = snapshot.DiskAvailableFreeSpaceBytes,
        thresholdBytes = options.DiskFreeSpaceThresholdBytes,
        path = DiskMonitorPath(),
      });

  private string DiskMonitorPath() => string.IsNullOrWhiteSpace(options.DiskMonitorPath) ? Path.GetTempPath() : options.DiskMonitorPath;

  private static bool JsonStageArrayContains(JsonElement jobParams, string propertyName, StageId stageId)
  {
    if (jobParams.ValueKind != JsonValueKind.Object || !jobParams.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array)
    {
      return false;
    }

    foreach (var element in array.EnumerateArray())
    {
      if (element.ValueKind == JsonValueKind.String && string.Equals(element.GetString(), stageId.Value, StringComparison.Ordinal))
      {
        return true;
      }
    }

    return false;
  }

  private static PipelineResourceGovernorOptions NormalizeOptions(PipelineResourceGovernorOptions options)
  {
    if (!double.IsFinite(options.MemoryPressureThreshold) || options.MemoryPressureThreshold <= 0.0 || options.MemoryPressureThreshold > 1.0)
    {
      throw new ArgumentException("MemoryPressureThreshold must be greater than 0 and less than or equal to 1.", nameof(options));
    }

    if (options.MemoryExhaustionThreshold is { } exhaustionThreshold)
    {
      if (!double.IsFinite(exhaustionThreshold) || exhaustionThreshold <= 0.0 || exhaustionThreshold > 1.0)
      {
        throw new ArgumentException("MemoryExhaustionThreshold must be greater than 0 and less than or equal to 1.", nameof(options));
      }

      if (exhaustionThreshold < options.MemoryPressureThreshold)
      {
        throw new ArgumentException("MemoryExhaustionThreshold must be greater than or equal to MemoryPressureThreshold.", nameof(options));
      }
    }

    if (options.DiskFreeSpaceThresholdBytes < 0)
    {
      throw new ArgumentException("DiskFreeSpaceThresholdBytes must be zero or greater.", nameof(options));
    }

    if (options.ExternalToolConcurrencyLimit is <= 0)
    {
      throw new ArgumentException("ExternalToolConcurrencyLimit must be greater than zero.", nameof(options));
    }

    if (options.ProviderBaseBackoff is { } baseBackoff && baseBackoff <= TimeSpan.Zero)
    {
      throw new ArgumentException("ProviderBaseBackoff must be greater than zero when provided.", nameof(options));
    }

    if (options.ProviderMaxBackoff is { } maxBackoff && maxBackoff <= TimeSpan.Zero)
    {
      throw new ArgumentException("ProviderMaxBackoff must be greater than zero when provided.", nameof(options));
    }

    return options;
  }

  private static string FormatUtc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  private readonly record struct ProviderBackoffState(int Attempt, DateTimeOffset Until);
}
