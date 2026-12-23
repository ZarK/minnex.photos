using System.Collections.Concurrent;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

public sealed record DiscoveryScanRequest(
    IReadOnlyList<string> SourceFolders,
    string? ScanToken = null,
    DiscoveryWalkOptions? ScanOptions = null);

public sealed record DiscoveryScanResult(
    string ScanToken,
    string State,
    IReadOnlyList<DiscoveryScanFolderResult> Folders,
    IReadOnlyList<DiscoveryScanProgressEvent> Events);

public sealed record DiscoveryScanFolderResult(
    string SelectedPath,
    string NormalizedPath,
    string State,
    int MediaCount,
    int WarningCount,
    IReadOnlyList<DiscoveryScanWarning> Warnings,
    DiscoveryScanError? Error);

public sealed record DiscoveryScanWarning(
    string WarningType,
    string Path,
    string Message);

public sealed record DiscoveryScanError(
    string Code,
    string Message);

public sealed record DiscoveryScanProgressEvent(
    string Event,
    DiscoveryScanProgressPayload Payload,
    string TraceId,
    string? SpanId);

public sealed record DiscoveryScanProgressPayload(
    string ScanToken,
    string SelectedPath,
    string NormalizedPath,
    string State,
    int MediaCount,
    int WarningCount,
    string? ErrorCode = null,
    string? Message = null);

public sealed record DiscoveryScanCancelResult(
    string ScanToken,
    bool Cancelled,
    string State);

public sealed class DiscoveryScanPreviewService
{
  public const string ProgressEventName = "discovery.scanProgress";

  private const int MaxActiveScans = 16;
  private readonly DiscoveryFileWalker walker;
  private readonly SemaphoreSlim scanSlots;
  private readonly ConcurrentDictionary<string, CancellationTokenSource> activeScans = new(StringComparer.Ordinal);
  private int activeScanCount;

  public DiscoveryScanPreviewService(DiscoveryFileWalker? walker = null, int maxConcurrentScans = 2)
  {
    if (maxConcurrentScans < 1)
    {
      throw new ArgumentOutOfRangeException(nameof(maxConcurrentScans), "At least one scan slot is required.");
    }

    this.walker = walker ?? new DiscoveryFileWalker();
    scanSlots = new SemaphoreSlim(maxConcurrentScans, maxConcurrentScans);
  }

  public async Task<DiscoveryScanResult> ScanAsync(
      DiscoveryScanRequest request,
      string traceId,
      string? spanId,
      CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(request);
    ValidateTraceId(traceId);
    var sourceFolders = NormalizeSourceFolders(request.SourceFolders);
    var scanToken = NormalizeScanToken(request.ScanToken);
    if (Interlocked.Increment(ref activeScanCount) > MaxActiveScans)
    {
      Interlocked.Decrement(ref activeScanCount);
      throw new PipelineSchedulerException(PipelineErrorCode.Conflict, "too_many_discovery_scans", "Too many discovery scans are active.");
    }

    using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    if (!activeScans.TryAdd(scanToken, linkedCancellation))
    {
      Interlocked.Decrement(ref activeScanCount);
      throw new PipelineSchedulerException(PipelineErrorCode.Conflict, "scan_token_in_use", $"Discovery scan token '{scanToken}' is already active.");
    }

    var folders = new List<DiscoveryScanFolderResult>();
    var events = new List<DiscoveryScanProgressEvent>();
    var slotAcquired = false;
    try
    {
      await Task.Yield();
      await scanSlots.WaitAsync(linkedCancellation.Token);
      slotAcquired = true;

      for (var index = 0; index < sourceFolders.Count; index++)
      {
        if (linkedCancellation.IsCancellationRequested)
        {
          AddCancelledFolders(scanToken, sourceFolders, index, folders, events, traceId, spanId);
          break;
        }

        var folder = ScanFolder(scanToken, sourceFolders[index], request.ScanOptions ?? new DiscoveryWalkOptions(), events, traceId, spanId, linkedCancellation.Token);
        folders.Add(folder);
        if (folder.State == "cancelled")
        {
          AddCancelledFolders(scanToken, sourceFolders, index + 1, folders, events, traceId, spanId);
          break;
        }
      }

      return new DiscoveryScanResult(scanToken, ScanState(folders), folders, events);
    }
    catch (OperationCanceledException)
    {
      AddCancelledFolders(scanToken, sourceFolders, folders.Count, folders, events, traceId, spanId);
      return new DiscoveryScanResult(scanToken, "cancelled", folders, events);
    }
    finally
    {
      if (slotAcquired)
      {
        scanSlots.Release();
      }

      if (activeScans.TryRemove(scanToken, out _))
      {
        Interlocked.Decrement(ref activeScanCount);
      }
    }
  }

  public DiscoveryScanCancelResult Cancel(string? scanToken)
  {
    var normalizedToken = NormalizeScanToken(scanToken, allowGenerate: false);
    if (activeScans.TryGetValue(normalizedToken, out var cancellation))
    {
      cancellation.Cancel();
      return new DiscoveryScanCancelResult(normalizedToken, true, "cancelling");
    }

    return new DiscoveryScanCancelResult(normalizedToken, false, "not_found");
  }

  private DiscoveryScanFolderResult ScanFolder(
      string scanToken,
      NormalizedScanFolder sourceFolder,
      DiscoveryWalkOptions options,
      List<DiscoveryScanProgressEvent> events,
      string traceId,
      string? spanId,
      CancellationToken cancellationToken)
  {
    events.Add(Progress(scanToken, sourceFolder, "scanning", 0, 0, traceId, spanId));

    if (File.Exists(sourceFolder.NormalizedPath))
    {
      return ErrorFolder(scanToken, sourceFolder, "non_folder_path", $"Selected path '{sourceFolder.NormalizedPath}' is a file, not a folder.", events, traceId, spanId);
    }

    if (!Directory.Exists(sourceFolder.NormalizedPath))
    {
      return ErrorFolder(scanToken, sourceFolder, "missing_folder", $"Selected folder '{sourceFolder.NormalizedPath}' was not found.", events, traceId, spanId);
    }

    var mediaCount = 0;
    var warnings = new List<DiscoveryScanWarning>();
    try
    {
      foreach (var walkEvent in walker.Walk(sourceFolder.NormalizedPath, options, () => cancellationToken.IsCancellationRequested))
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (walkEvent.Warning is { } warning)
        {
          if (IsRootAccessFailure(sourceFolder.NormalizedPath, warning))
          {
            return ErrorFolder(scanToken, sourceFolder, "source_folder_unreadable", warning.Message, events, traceId, spanId);
          }

          warnings.Add(new DiscoveryScanWarning(warning.WarningType, warning.Path, warning.Message));
          continue;
        }

        if (walkEvent.File is not null)
        {
          mediaCount++;
        }
      }
    }
    catch (OperationCanceledException)
    {
      var cancelled = new DiscoveryScanFolderResult(
          sourceFolder.SelectedPath,
          sourceFolder.NormalizedPath,
          "cancelled",
          mediaCount,
          warnings.Count,
          warnings,
          new DiscoveryScanError("scan_cancelled", "Discovery scan was cancelled."));
      events.Add(Progress(scanToken, sourceFolder, "cancelled", mediaCount, warnings.Count, traceId, spanId, "scan_cancelled", "Discovery scan was cancelled."));
      return cancelled;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
    {
      return ErrorFolder(scanToken, sourceFolder, "source_folder_unreadable", ex.Message, events, traceId, spanId);
    }

    var counted = new DiscoveryScanFolderResult(
        sourceFolder.SelectedPath,
        sourceFolder.NormalizedPath,
        "counted",
        mediaCount,
        warnings.Count,
        warnings,
        Error: null);
    events.Add(Progress(scanToken, sourceFolder, "counted", mediaCount, warnings.Count, traceId, spanId));
    return counted;
  }

  private static DiscoveryScanFolderResult ErrorFolder(
      string scanToken,
      NormalizedScanFolder sourceFolder,
      string code,
      string message,
      List<DiscoveryScanProgressEvent> events,
      string traceId,
      string? spanId)
  {
    events.Add(Progress(scanToken, sourceFolder, "error", 0, 0, traceId, spanId, code, message));
    return new DiscoveryScanFolderResult(
        sourceFolder.SelectedPath,
        sourceFolder.NormalizedPath,
        "error",
        MediaCount: 0,
        WarningCount: 0,
        Warnings: Array.Empty<DiscoveryScanWarning>(),
        Error: new DiscoveryScanError(code, message));
  }

  private static void AddCancelledFolders(
      string scanToken,
      IReadOnlyList<NormalizedScanFolder> sourceFolders,
      int startIndex,
      List<DiscoveryScanFolderResult> folders,
      List<DiscoveryScanProgressEvent> events,
      string traceId,
      string? spanId)
  {
    for (var index = startIndex; index < sourceFolders.Count; index++)
    {
      var sourceFolder = sourceFolders[index];
      folders.Add(new DiscoveryScanFolderResult(
          sourceFolder.SelectedPath,
          sourceFolder.NormalizedPath,
          "cancelled",
          MediaCount: 0,
          WarningCount: 0,
          Warnings: Array.Empty<DiscoveryScanWarning>(),
          Error: new DiscoveryScanError("scan_cancelled", "Discovery scan was cancelled.")));
      events.Add(Progress(scanToken, sourceFolder, "cancelled", 0, 0, traceId, spanId, "scan_cancelled", "Discovery scan was cancelled."));
    }
  }

  private static DiscoveryScanProgressEvent Progress(
      string scanToken,
      NormalizedScanFolder sourceFolder,
      string state,
      int mediaCount,
      int warningCount,
      string traceId,
      string? spanId,
      string? errorCode = null,
      string? message = null) =>
      new(
          ProgressEventName,
          new DiscoveryScanProgressPayload(scanToken, sourceFolder.SelectedPath, sourceFolder.NormalizedPath, state, mediaCount, warningCount, errorCode, message),
          traceId,
          spanId);

  private static string ScanState(IReadOnlyList<DiscoveryScanFolderResult> folders)
  {
    if (folders.Any(folder => folder.State == "cancelled"))
    {
      return "cancelled";
    }

    return folders.Any(folder => folder.State == "error") ? "completed_with_errors" : "completed";
  }

  private static bool IsRootAccessFailure(string normalizedRoot, DiscoveryWalkWarning warning) =>
      PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(warning.Path)), normalizedRoot)
      && warning.WarningType is "filesystem_access_failed" or "missing_source_folder";

  private static IReadOnlyList<NormalizedScanFolder> NormalizeSourceFolders(IReadOnlyList<string>? sourceFolders)
  {
    if (sourceFolders is null || sourceFolders.Count == 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "missing_source_folders", "Discovery scan requires at least one source folder.");
    }

    return sourceFolders.Select(NormalizeSourceFolder).ToArray();
  }

  private static NormalizedScanFolder NormalizeSourceFolder(string sourceFolder)
  {
    if (string.IsNullOrWhiteSpace(sourceFolder))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "missing_source_folders", "Discovery scan source folders must be non-empty strings.");
    }

    try
    {
      return new NormalizedScanFolder(sourceFolder, Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolder)));
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_source_folder", $"Discovery scan source folder '{sourceFolder}' is not a valid path.");
    }
  }

  private static string NormalizeScanToken(string? scanToken, bool allowGenerate = true)
  {
    if (string.IsNullOrWhiteSpace(scanToken))
    {
      if (allowGenerate)
      {
        return $"scan_{Guid.NewGuid():N}";
      }

      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_scan_token", "Discovery scan token must be a non-empty string.");
    }

    var normalized = scanToken.Trim();
    if (normalized.Length > 128 || normalized.Any(character => !IsScanTokenCharacter(character)))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_scan_token", "Discovery scan token may only contain letters, numbers, dots, dashes, and underscores.");
    }

    return normalized;
  }

  private static void ValidateTraceId(string traceId)
  {
    if (string.IsNullOrWhiteSpace(traceId))
    {
      throw new ArgumentException("Discovery scan traceId must be non-empty.", nameof(traceId));
    }
  }

  private static bool IsScanTokenCharacter(char character) =>
      char.IsLetterOrDigit(character)
      || character is '.' or '-' or '_';

  private static StringComparer PathComparer => OperatingSystem.IsWindows()
      ? StringComparer.OrdinalIgnoreCase
      : StringComparer.Ordinal;

  private sealed record NormalizedScanFolder(string SelectedPath, string NormalizedPath);
}
