using System.Text;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

public enum MetadataToolInvocationOutcome
{
  Success,
  ToolFailed,
  Timeout,
  ProcessCrashed,
  MalformedOutput,
}

public sealed record MetadataToolInvocationResult(
        string FilePath,
        MetadataToolInvocationOutcome Outcome,
        JsonElement? Output,
        string? StdErr,
        string? ErrorMessage)
{
  public static MetadataToolInvocationResult Success(string filePath, JsonElement output, string? stdErr = null) =>
          new(filePath, MetadataToolInvocationOutcome.Success, output, stdErr, null);

  public static MetadataToolInvocationResult Failure(string filePath, MetadataToolInvocationOutcome outcome, string errorMessage, string? stdErr = null) =>
          new(filePath, outcome, null, stdErr, errorMessage);
}

public interface IImageMetadataToolAdapter : IDisposable
{
  string AdapterName { get; }

  MetadataToolAvailability ProbeAvailability();

  IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken);

  /// <summary>
  /// Shuts down pooled tool processes that are idle between batches. The next
  /// batch starts a fresh process.
  /// </summary>
  void ReleaseIdleToolResources()
  {
  }
}

public interface IVideoMetadataToolAdapter : IDisposable
{
  string AdapterName { get; }

  MetadataToolAvailability ProbeAvailability();

  MetadataToolInvocationResult Probe(string filePath, CancellationToken cancellationToken);
}

public sealed record MetadataToolAdapterSet(
        IImageMetadataToolAdapter ImageAdapter,
        IVideoMetadataToolAdapter VideoAdapter) : IDisposable
{
  public void Dispose()
  {
    ImageAdapter.Dispose();
    VideoAdapter.Dispose();
  }
}

/// <summary>
/// Hands out external-tool slots. Every transient tool process (such as one ffprobe run) holds a
/// slot while it runs, so the shared external tool gate bounds concurrent tool processes across the
/// application, and fixture-backed adapters take the same slots without spawning anything.
/// </summary>
public sealed class ExternalToolSlotSource
{
  private readonly Func<CancellationToken, IDisposable> acquire;

  /// <summary>Slots that do not limit anything, for callers without a gate.</summary>
  public ExternalToolSlotSource()
          : this(_ => new NoOpSlot())
  {
  }

  /// <summary>Slots from a blocking gate such as <see cref="IPipelineResourceGovernor.AcquireExternalToolSlot"/>.</summary>
  public ExternalToolSlotSource(Func<CancellationToken, IDisposable> acquire)
  {
    this.acquire = acquire ?? throw new ArgumentNullException(nameof(acquire));
  }

  public IDisposable Acquire(CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    return acquire(cancellationToken);
  }

  private sealed class NoOpSlot : IDisposable
  {
    public void Dispose()
    {
    }
  }
}

/// <summary>
/// Runs exiftool in stay-open mode: one long-lived process serves every batch of this adapter.
/// The process takes no external tool slot, because the pipeline gives each extraction lane its
/// own adapter and bounds the lane count instead.
/// </summary>
public sealed class ExiftoolStayOpenAdapter : IImageMetadataToolAdapter
{
  private const string ReadyMarker = "{ready}";
  // Every tag with its precise group, as numbers (-n). With -json, exiftool leaves out a tag whose
  // group and name repeat unless the copy number is in the name (-G1:4 gives "IFD0:Copy1:Make"),
  // so every occurrence is kept (see ExiftoolKeys). The file-system times and permissions describe
  // this machine, not the photo; the extraction lane reads the created time itself. These arguments
  // decide the key names of stored evidence: a change is a new evidence schema version.
  private static readonly string[] BatchArguments =
  {
        "-json",
        "-a",
        "-G1:4",
        "-n",
        "--FileModifyDate",
        "--FileAccessDate",
        "--FileInodeChangeDate",
        "--FilePermissions",
        "--FileCreateDate",

        // IFD0:Orientation stays the orientation authority in the mapping.
  };

  // The file names of every batch reach exiftool as UTF-8 lines. exiftool reads them as UTF-8 and
  // opens the files through the wide Windows file functions only with this charset, so a name with
  // letters outside the system code page (a decomposed å, Greek, Japanese) is found on Windows too.
  internal static readonly string[] LaunchArguments = { "-stay_open", "True", "-@", "-", "-common_args", "-charset", "filename=utf8" };

  private readonly IExternalProcessLauncher launcher;
  private readonly MetadataToolLocator locator;
  private readonly MetadataExtractionToolOptions options;
  private readonly object processGate = new();
  private MetadataToolAvailability? cachedAvailability;
  private IExternalToolProcess? process;
  private bool disposed;

  public ExiftoolStayOpenAdapter(
          IExternalProcessLauncher launcher,
          MetadataToolLocator locator,
          MetadataExtractionToolOptions options)
  {
    this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    this.locator = locator ?? throw new ArgumentNullException(nameof(locator));
    this.options = MetadataExtractionToolOptions.Normalize(options ?? throw new ArgumentNullException(nameof(options)));
  }

  public string AdapterName => "exiftool";

  public MetadataToolAvailability ProbeAvailability() =>
          cachedAvailability ??= locator.Probe("exiftool", options.ExiftoolPath, "-ver");

  public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(filePaths);
    if (filePaths.Count == 0)
    {
      return Array.Empty<MetadataToolInvocationResult>();
    }

    lock (processGate)
    {
      ObjectDisposedException.ThrowIf(disposed, this);
      if (!EnsureProcess(out var startError))
      {
        return filePaths
                .Select(filePath => MetadataToolInvocationResult.Failure(filePath, MetadataToolInvocationOutcome.ProcessCrashed, startError))
                .ToArray();
      }

      try
      {
        return RunBatch(filePaths, cancellationToken);
      }
      catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
      {
        var stderr = TryReadStandardError();
        StopProcess();
        return filePaths
                .Select(filePath => MetadataToolInvocationResult.Failure(
                        filePath,
                        MetadataToolInvocationOutcome.ProcessCrashed,
                        $"exiftool stay-open process failed: {ex.Message}",
                        stderr))
                .ToArray();
      }
    }
  }

  public void ReleaseIdleToolResources()
  {
    lock (processGate)
    {
      if (!disposed)
      {
        ShutdownProcessCleanly();
      }
    }
  }

  public void Dispose()
  {
    lock (processGate)
    {
      if (disposed)
      {
        return;
      }

      disposed = true;
      ShutdownProcessCleanly();
    }
  }

  private IReadOnlyList<MetadataToolInvocationResult> RunBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken)
  {
    var activeProcess = process!;
    foreach (var argument in BatchArguments)
    {
      activeProcess.WriteInputLine(argument);
    }

    foreach (var filePath in filePaths)
    {
      activeProcess.WriteInputLine(filePath);
    }

    activeProcess.WriteInputLine("-execute");

    var payload = new StringBuilder();
    var deadline = DateTimeOffset.UtcNow.AddMilliseconds(options.StayOpenBatchTimeoutMs);
    while (true)
    {
      if (cancellationToken.IsCancellationRequested)
      {
        StopProcess();
        cancellationToken.ThrowIfCancellationRequested();
      }

      if (DateTimeOffset.UtcNow >= deadline)
      {
        var timeoutStderr = TryReadStandardError();
        StopProcess();
        return filePaths
                .Select(filePath => MetadataToolInvocationResult.Failure(
                        filePath,
                        MetadataToolInvocationOutcome.Timeout,
                        $"exiftool batch timed out after {options.StayOpenBatchTimeoutMs} ms.",
                        timeoutStderr))
                .ToArray();
      }

      var line = activeProcess.ReadOutputLine(TimeSpan.FromMilliseconds(100), out var endOfOutput);
      if (line is not null)
      {
        if (line.TrimEnd() == ReadyMarker)
        {
          break;
        }

        payload.AppendLine(line);
        continue;
      }

      if (endOfOutput)
      {
        var crashStderr = TryReadStandardError();
        StopProcess();
        return filePaths
                .Select(filePath => MetadataToolInvocationResult.Failure(
                        filePath,
                        MetadataToolInvocationOutcome.ProcessCrashed,
                        "exiftool stay-open process exited unexpectedly.",
                        crashStderr))
                .ToArray();
      }
    }

    return ParseBatchPayload(filePaths, payload.ToString(), TryReadStandardError());
  }

  private static IReadOnlyList<MetadataToolInvocationResult> ParseBatchPayload(IReadOnlyList<string> filePaths, string payload, string? stdErr)
  {
    JsonDocument document;
    var trimmedPayload = payload.Trim();
    if (trimmedPayload.Length == 0)
    {
      return filePaths
              .Select(filePath => MetadataToolInvocationResult.Failure(
                      filePath,
                      MetadataToolInvocationOutcome.ToolFailed,
                      FailureMessageFromStdErr(filePath, stdErr),
                      FilterStdErrForFile(filePath, stdErr)))
              .ToArray();
    }

    try
    {
      document = JsonDocument.Parse(trimmedPayload);
    }
    catch (JsonException ex)
    {
      return filePaths
              .Select(filePath => MetadataToolInvocationResult.Failure(
                      filePath,
                      MetadataToolInvocationOutcome.MalformedOutput,
                      $"exiftool emitted malformed JSON output: {ex.Message}",
                      stdErr))
              .ToArray();
    }

    using (document)
    {
      if (document.RootElement.ValueKind != JsonValueKind.Array)
      {
        return filePaths
                .Select(filePath => MetadataToolInvocationResult.Failure(
                        filePath,
                        MetadataToolInvocationOutcome.MalformedOutput,
                        "exiftool emitted a non-array JSON payload.",
                        stdErr))
                .ToArray();
      }

      var outputsBySourceFile = new Dictionary<string, JsonElement>(PathKeyComparer);
      foreach (var element in document.RootElement.EnumerateArray())
      {
        if (element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("SourceFile", out var sourceFile)
                && sourceFile.ValueKind == JsonValueKind.String
                && sourceFile.GetString() is { Length: > 0 } sourcePath)
        {
          outputsBySourceFile[NormalizePathKey(sourcePath)] = element.Clone();
        }
      }

      var results = new List<MetadataToolInvocationResult>(filePaths.Count);
      foreach (var filePath in filePaths)
      {
        if (outputsBySourceFile.TryGetValue(NormalizePathKey(filePath), out var output))
        {
          results.Add(MetadataToolInvocationResult.Success(filePath, output, MatchingStdErrLines(filePath, stdErr)));
          continue;
        }

        results.Add(MetadataToolInvocationResult.Failure(
                filePath,
                MetadataToolInvocationOutcome.ToolFailed,
                FailureMessageFromStdErr(filePath, stdErr),
                FilterStdErrForFile(filePath, stdErr)));
      }

      return results;
    }
  }

  private bool EnsureProcess(out string startError)
  {
    startError = string.Empty;
    if (process is not null && !process.HasExited)
    {
      return true;
    }

    StopProcess();
    var availability = ProbeAvailability();
    if (!availability.Available || availability.ResolvedPath is null)
    {
      startError = availability.Error ?? "exiftool is not available.";
      return false;
    }

    try
    {
      process = launcher.Launch(new ExternalToolProcessStartInfo(
              availability.ResolvedPath,
              LaunchArguments,
              RedirectStandardInput: true));
      return true;
    }
    catch (ExternalToolProcessStartException ex)
    {
      startError = ex.Message;
      return false;
    }
  }

  private void ShutdownProcessCleanly()
  {
    if (process is null)
    {
      return;
    }

    try
    {
      process.WriteInputLine("-stay_open");
      process.WriteInputLine("False");
      process.WriteInputLine("-execute");
      if (!process.WaitForExit(TimeSpan.FromSeconds(3)))
      {
        process.Kill();
      }
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
    {
      process.Kill();
    }
    finally
    {
      StopProcess();
    }
  }

  private void StopProcess()
  {
    process?.Dispose();
    process = null;
  }

  private string? TryReadStandardError()
  {
    try
    {
      var stderr = process?.DrainStandardError();
      return string.IsNullOrWhiteSpace(stderr) ? null : stderr.Trim();
    }
    catch (ObjectDisposedException)
    {
      return null;
    }
  }

  private static string FailureMessageFromStdErr(string filePath, string? stdErr)
  {
    var fileSpecific = FilterStdErrForFile(filePath, stdErr);
    return string.IsNullOrWhiteSpace(fileSpecific)
            ? $"exiftool produced no output for '{filePath}'."
            : $"exiftool failed for '{filePath}': {fileSpecific}";
  }

  private static string? FilterStdErrForFile(string filePath, string? stdErr)
  {
    if (string.IsNullOrWhiteSpace(stdErr))
    {
      return null;
    }

    return MatchingStdErrLines(filePath, stdErr) ?? stdErr.Trim();
  }

  private static string? MatchingStdErrLines(string filePath, string? stdErr)
  {
    if (string.IsNullOrWhiteSpace(stdErr))
    {
      return null;
    }

    var fileName = Path.GetFileName(filePath);
    var matchingLines = stdErr
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Contains(fileName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    return matchingLines.Length > 0 ? string.Join(Environment.NewLine, matchingLines) : null;
  }

  private static readonly StringComparer PathKeyComparer = OperatingSystem.IsWindows()
          ? StringComparer.OrdinalIgnoreCase
          : StringComparer.Ordinal;

  private static string NormalizePathKey(string path) => path.Replace('\\', '/').TrimEnd('/');
}

public sealed class FfprobeAdapter : IVideoMetadataToolAdapter
{
  // -v error keeps JSON stdout identical to the fixture-capture command while
  // still surfacing decode failures on stderr for item error messages.
  private static readonly string[] ProbeArguments =
  {
        "-v",
        "error",
        "-print_format",
        "json",
        "-show_format",
        "-show_streams",
    };

  private readonly IExternalProcessLauncher launcher;
  private readonly MetadataToolLocator locator;
  private readonly MetadataExtractionToolOptions options;
  private readonly ExternalToolSlotSource slotSource;
  private MetadataToolAvailability? cachedAvailability;

  public FfprobeAdapter(
          IExternalProcessLauncher launcher,
          MetadataToolLocator locator,
          MetadataExtractionToolOptions options,
          ExternalToolSlotSource slotSource)
  {
    this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    this.locator = locator ?? throw new ArgumentNullException(nameof(locator));
    this.options = MetadataExtractionToolOptions.Normalize(options ?? throw new ArgumentNullException(nameof(options)));
    this.slotSource = slotSource ?? throw new ArgumentNullException(nameof(slotSource));
  }

  public string AdapterName => "ffprobe";

  public MetadataToolAvailability ProbeAvailability() =>
          cachedAvailability ??= locator.Probe("ffprobe", options.FfprobePath, "-version");

  public MetadataToolInvocationResult Probe(string filePath, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(filePath))
    {
      throw new ArgumentException("File path must be non-empty.", nameof(filePath));
    }

    var availability = ProbeAvailability();
    if (!availability.Available || availability.ResolvedPath is null)
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.ProcessCrashed,
              availability.Error ?? "ffprobe is not available.");
    }

    using var slot = slotSource.Acquire(cancellationToken);
    IExternalToolProcess process;
    try
    {
      process = launcher.Launch(new ExternalToolProcessStartInfo(
              availability.ResolvedPath,
              ProbeArguments.Append(filePath).ToArray()));
    }
    catch (ExternalToolProcessStartException ex)
    {
      return MetadataToolInvocationResult.Failure(filePath, MetadataToolInvocationOutcome.ProcessCrashed, ex.Message);
    }

    using (process)
    {
      var deadline = DateTimeOffset.UtcNow.AddMilliseconds(options.ProcessTimeoutMs);
      while (!process.WaitForExit(TimeSpan.FromMilliseconds(100)))
      {
        if (cancellationToken.IsCancellationRequested)
        {
          process.Kill();
          cancellationToken.ThrowIfCancellationRequested();
        }

        if (DateTimeOffset.UtcNow >= deadline)
        {
          process.Kill();
          var timeoutStderr = process.DrainStandardError().Trim();
          return MetadataToolInvocationResult.Failure(
                  filePath,
                  MetadataToolInvocationOutcome.Timeout,
                  $"ffprobe timed out after {options.ProcessTimeoutMs} ms for '{filePath}'.",
                  timeoutStderr.Length > 0 ? timeoutStderr : null);
        }
      }

      cancellationToken.ThrowIfCancellationRequested();
      var stdout = ReadAllOutput(process);
      var stderr = process.DrainStandardError().Trim();
      if (process.ExitCode != 0)
      {
        return MetadataToolInvocationResult.Failure(
                filePath,
                MetadataToolInvocationOutcome.ToolFailed,
                stderr.Length > 0 ? $"ffprobe failed for '{filePath}': {stderr}" : $"ffprobe exited with code {process.ExitCode} for '{filePath}'.",
                stderr.Length > 0 ? stderr : null);
      }

      try
      {
        using var document = JsonDocument.Parse(stdout);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
          return MetadataToolInvocationResult.Failure(
                  filePath,
                  MetadataToolInvocationOutcome.MalformedOutput,
                  "ffprobe emitted a non-object JSON payload.",
                  stderr.Length > 0 ? stderr : null);
        }

        return MetadataToolInvocationResult.Success(filePath, document.RootElement.Clone(), stderr.Length > 0 ? stderr : null);
      }
      catch (JsonException ex)
      {
        return MetadataToolInvocationResult.Failure(
                filePath,
                MetadataToolInvocationOutcome.MalformedOutput,
                $"ffprobe emitted malformed JSON output: {ex.Message}",
                stderr.Length > 0 ? stderr : null);
      }
    }
  }

  public void Dispose()
  {
  }

  private static string ReadAllOutput(IExternalToolProcess process)
  {
    var output = new StringBuilder();
    while (true)
    {
      var line = process.ReadOutputLine(TimeSpan.FromMilliseconds(100), out var endOfOutput);
      if (line is not null)
      {
        output.AppendLine(line);
        continue;
      }

      if (endOfOutput)
      {
        return output.ToString();
      }
    }
  }
}
