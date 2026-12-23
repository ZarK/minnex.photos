using System.Globalization;
using System.Runtime.InteropServices;

namespace Minnex.Photos.Sidecar;

public sealed record MetadataExtractionToolOptions(
        string? ExiftoolPath = null,
        string? FfprobePath = null,
        int ProcessTimeoutMs = 30_000,
        int StayOpenBatchTimeoutMs = 60_000)
{
  public static MetadataExtractionToolOptions CreateDefault() => new();

  public static MetadataExtractionToolOptions FromEnvironment(Func<string, string?> getEnvironmentVariable)
  {
    ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
    var defaults = CreateDefault();
    return Normalize(defaults with
    {
      ExiftoolPath = ReadOptionalString(getEnvironmentVariable, "MINNEX_EXTRACTION_EXIFTOOL_PATH", defaults.ExiftoolPath),
      FfprobePath = ReadOptionalString(getEnvironmentVariable, "MINNEX_EXTRACTION_FFPROBE_PATH", defaults.FfprobePath),
      ProcessTimeoutMs = ReadOptionalInt(getEnvironmentVariable, "MINNEX_EXTRACTION_PROCESS_TIMEOUT_MS", defaults.ProcessTimeoutMs),
      StayOpenBatchTimeoutMs = ReadOptionalInt(getEnvironmentVariable, "MINNEX_EXTRACTION_STAY_OPEN_TIMEOUT_MS", defaults.StayOpenBatchTimeoutMs),
    });
  }

  public static MetadataExtractionToolOptions Normalize(MetadataExtractionToolOptions options)
  {
    ArgumentNullException.ThrowIfNull(options);
    if (options.ProcessTimeoutMs <= 0)
    {
      throw new ArgumentException("Extraction process timeout must be greater than zero.", nameof(options));
    }

    if (options.StayOpenBatchTimeoutMs <= 0)
    {
      throw new ArgumentException("Extraction stay-open batch timeout must be greater than zero.", nameof(options));
    }

    return options;
  }

  private static string? ReadOptionalString(Func<string, string?> getEnvironmentVariable, string name, string? defaultValue)
  {
    var value = getEnvironmentVariable(name);
    return string.IsNullOrWhiteSpace(value) ? defaultValue : value;
  }

  private static int ReadOptionalInt(Func<string, string?> getEnvironmentVariable, string name, int defaultValue)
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
}

public enum MetadataToolSource
{
  Unknown,
  Override,
  Bundled,
  SystemPath,
  PlatformDefault,
}

public sealed record MetadataToolAvailability(
        bool Available,
        string ToolName,
        string? ResolvedPath,
        string? Version,
        string? Error,
        MetadataToolSource Source = MetadataToolSource.Unknown);

public sealed class MetadataToolLocator
{
  private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(15);
  private readonly IExternalProcessLauncher launcher;
  private readonly Func<string, string?> getEnvironmentVariable;
  private readonly Func<string, bool> fileExists;
  private readonly bool isWindows;
  private readonly string bundledToolsRoot;

  /// <summary>
  /// The time one probe of a tool may take over all its candidate paths: reading the version line
  /// and waiting for the exit. A tool that hangs therefore delays its first user once, by this much.
  /// </summary>
  private readonly TimeSpan probeTimeout;

  public MetadataToolLocator(
          IExternalProcessLauncher launcher,
          Func<string, string?>? getEnvironmentVariable = null,
          Func<string, bool>? fileExists = null,
          bool? isWindows = null,
          string? bundledToolsRoot = null,
          TimeSpan? probeTimeout = null)
  {
    this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    this.getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    this.fileExists = fileExists ?? File.Exists;
    this.isWindows = isWindows ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    this.bundledToolsRoot = bundledToolsRoot ?? Path.Combine(AppContext.BaseDirectory, "tools");
    this.probeTimeout = probeTimeout ?? DefaultProbeTimeout;
  }

  /// <summary>True when tools are looked up by their Windows executable names.</summary>
  public bool IsWindows => isWindows;

  public MetadataToolAvailability Probe(
          string toolName,
          string? configuredPath,
          string? versionArgument,
          Func<int, string, bool>? acceptVersionExit = null)
  {
    if (string.IsNullOrWhiteSpace(toolName))
    {
      throw new ArgumentException("Tool name must be non-empty.", nameof(toolName));
    }

    if (!string.IsNullOrWhiteSpace(configuredPath))
    {
      if (!fileExists(configuredPath))
      {
        return Unavailable(toolName, $"Configured {toolName} path '{configuredPath}' does not exist.", MetadataToolSource.Override);
      }

      return ProbeExecutable(toolName, configuredPath, versionArgument, DateTimeOffset.UtcNow.Add(probeTimeout), MetadataToolSource.Override, acceptVersionExit);
    }

    var deadline = DateTimeOffset.UtcNow.Add(probeTimeout);
    MetadataToolAvailability? failed = null;
    foreach (var (candidate, source) in CandidatePaths(toolName))
    {
      if (!fileExists(candidate))
      {
        continue;
      }

      if (DateTimeOffset.UtcNow >= deadline)
      {
        return failed!;
      }

      var probe = ProbeExecutable(toolName, candidate, versionArgument, deadline, source, acceptVersionExit);
      if (probe.Available)
      {
        return probe;
      }

      failed = probe;
    }

    return failed ?? Unavailable(
            toolName,
            $"{toolName} was not found in '{bundledToolsRoot}' or on PATH. Reinstall Minnex Photos or set the explicit {toolName} override path.");
  }

  private IEnumerable<(string Path, MetadataToolSource Source)> CandidatePaths(string toolName)
  {
    foreach (var fileName in ExecutableFileNames(toolName))
    {
      yield return (Path.Combine(bundledToolsRoot, fileName), MetadataToolSource.Bundled);
    }

    var pathValue = getEnvironmentVariable("PATH") ?? string.Empty;
    var pathSeparator = isWindows ? ';' : ':';
    foreach (var directory in pathValue.Split(pathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      foreach (var fileName in ExecutableFileNames(toolName))
      {
        yield return (Path.Combine(directory, fileName), MetadataToolSource.SystemPath);
      }
    }

    foreach (var directory in PlatformCommonDirectories())
    {
      foreach (var fileName in ExecutableFileNames(toolName))
      {
        yield return (Path.Combine(directory, fileName), MetadataToolSource.PlatformDefault);
      }
    }
  }

  private IEnumerable<string> ExecutableFileNames(string toolName)
  {
    if (isWindows)
    {
      yield return $"{toolName}.exe";
      yield return $"{toolName}.cmd";
      yield return $"{toolName}.bat";
    }
    else
    {
      yield return toolName;
    }
  }

  private IEnumerable<string> PlatformCommonDirectories()
  {
    if (isWindows)
    {
      var programFiles = getEnvironmentVariable("ProgramFiles");
      if (!string.IsNullOrWhiteSpace(programFiles))
      {
        yield return programFiles;
      }

      var programFilesX86 = getEnvironmentVariable("ProgramFiles(x86)");
      if (!string.IsNullOrWhiteSpace(programFilesX86))
      {
        yield return programFilesX86;
      }

      var userProfile = getEnvironmentVariable("USERPROFILE");
      if (!string.IsNullOrWhiteSpace(userProfile))
      {
        yield return Path.Combine(userProfile, "scoop", "shims");
        yield return Path.Combine(userProfile, ".cargo", "bin");
      }

      yield break;
    }

    yield return "/opt/homebrew/bin";
    yield return "/usr/local/bin";
    yield return "/usr/bin";
  }

  private MetadataToolAvailability ProbeExecutable(
          string toolName,
          string executablePath,
          string? versionArgument,
          DateTimeOffset deadline,
          MetadataToolSource source,
          Func<int, string, bool>? acceptVersionExit)
  {
    IExternalToolProcess process;
    var arguments = string.IsNullOrEmpty(versionArgument) ? Array.Empty<string>() : new[] { versionArgument };
    try
    {
      process = launcher.Launch(new ExternalToolProcessStartInfo(executablePath, arguments));
    }
    catch (ExternalToolProcessStartException ex)
    {
      return Unavailable(toolName, $"{toolName} at '{executablePath}' could not be started: {ex.Message}", source);
    }

    using (process)
    {
      var versionLine = ReadFirstOutputLine(process, deadline);
      var remaining = deadline - DateTimeOffset.UtcNow;
      if (!process.WaitForExit(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
      {
        process.Kill();
        return Unavailable(toolName, $"{toolName} at '{executablePath}' did not answer the version probe within {probeTimeout.TotalSeconds:0.#} seconds.", source);
      }

      var accepted = !string.IsNullOrWhiteSpace(versionLine)
          && (acceptVersionExit is not null
              ? acceptVersionExit(process.ExitCode, versionLine)
              : process.ExitCode == 0);
      if (!accepted)
      {
        var stderr = process.DrainStandardError().Trim();
        return Unavailable(toolName, $"{toolName} at '{executablePath}' failed the version probe{(stderr.Length > 0 ? $": {stderr}" : ".")}", source);
      }

      return new MetadataToolAvailability(true, toolName, executablePath, versionLine!.Trim(), null, source);
    }
  }

  private static string? ReadFirstOutputLine(IExternalToolProcess process, DateTimeOffset deadline)
  {
    while (DateTimeOffset.UtcNow < deadline)
    {
      var line = process.ReadOutputLine(TimeSpan.FromMilliseconds(250), out var endOfOutput);
      if (!string.IsNullOrWhiteSpace(line))
      {
        return line;
      }

      if (endOfOutput)
      {
        return null;
      }
    }

    return null;
  }

  private static MetadataToolAvailability Unavailable(string toolName, string error, MetadataToolSource source = MetadataToolSource.Unknown) =>
          new(false, toolName, null, null, error, source);
}
