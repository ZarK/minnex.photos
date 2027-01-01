using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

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
  internal const string ExiftoolArchiveName = "exiftool_files.zip";
  internal const string ExiftoolArchiveDigestName = "exiftool_files.zip.sha256";
  private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(15);
  private static readonly object ArchiveExtractGate = new();
  private readonly IExternalProcessLauncher launcher;
  private readonly Func<string, string?> getEnvironmentVariable;
  private readonly Func<string, bool> fileExists;
  private readonly bool isWindows;
  private readonly string bundledToolsRoot;
  private readonly Func<string> cacheRootProvider;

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
          TimeSpan? probeTimeout = null,
          Func<string>? cacheRootProvider = null)
  {
    this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    this.getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    this.fileExists = fileExists ?? File.Exists;
    this.isWindows = isWindows ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    this.bundledToolsRoot = bundledToolsRoot ?? Path.Combine(AppContext.BaseDirectory, "tools");
    this.probeTimeout = probeTimeout ?? DefaultProbeTimeout;
    this.cacheRootProvider = cacheRootProvider ?? (() => LibraryLocation.CacheFolder);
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

      var executableToProbe = candidate;
      if (isWindows
          && source == MetadataToolSource.Bundled
          && string.Equals(toolName, "exiftool", StringComparison.OrdinalIgnoreCase)
          && candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
      {
        var (ok, preparedPath, prepareError) = PrepareBundledWindowsExiftool(candidate);
        if (!ok)
        {
          failed = Unavailable(toolName, prepareError ?? "Bundled Windows exiftool archive could not be unpacked.", source);
          continue;
        }

        executableToProbe = preparedPath!;
      }

      if (DateTimeOffset.UtcNow >= deadline)
      {
        return failed!;
      }

      var probe = ProbeExecutable(toolName, executableToProbe, versionArgument, deadline, source, acceptVersionExit);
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

  /// <summary>
  /// On Windows installers, <c>exiftool_files/</c> (~700 Perl runtime files) is packed into
  /// <c>exiftool_files.zip</c> + <c>exiftool_files.zip.sha256</c> beside <c>exiftool.exe</c> to cut NSIS
  /// install time. On first run, verifies SHA-256 and extracts safely into
  /// <c>&lt;cache&gt;/tools/exiftool-&lt;sha256[..16]&gt;/</c> with a matching <c>exiftool.exe</c>.
  /// </summary>
  internal (bool Ok, string? ExecutablePath, string? Error) PrepareBundledWindowsExiftool(string bundledExePath)
  {
    var toolsDir = Path.GetDirectoryName(bundledExePath);
    if (string.IsNullOrWhiteSpace(toolsDir))
    {
      return (true, bundledExePath, null);
    }

    var unpackedSiblingDir = Path.Combine(toolsDir, "exiftool_files");
    if (Directory.Exists(unpackedSiblingDir))
    {
      return (true, bundledExePath, null);
    }

    var archivePath = Path.Combine(toolsDir, ExiftoolArchiveName);
    if (!File.Exists(archivePath))
    {
      return (true, bundledExePath, null);
    }

    var digestPath = Path.Combine(toolsDir, ExiftoolArchiveDigestName);
    if (!File.Exists(digestPath))
    {
      return (false, null, $"Bundled '{ExiftoolArchiveDigestName}' is missing beside '{ExiftoolArchiveName}'.");
    }

    string expectedSha256;
    try
    {
      var raw = File.ReadAllText(digestPath, Encoding.UTF8).Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
      if (raw.Length != 64 || !raw.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
      {
        return (false, null, $"Bundled '{ExiftoolArchiveDigestName}' does not contain a valid SHA-256 hex digest.");
      }

      expectedSha256 = raw.ToLowerInvariant();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return (false, null, $"Could not read '{ExiftoolArchiveDigestName}': {ex.Message}");
    }

    string actualSha256;
    try
    {
      using var stream = File.OpenRead(archivePath);
      actualSha256 = Convert.ToHexStringLower(SHA256.HashData(stream));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return (false, null, $"Could not hash '{ExiftoolArchiveName}': {ex.Message}");
    }

    if (!CryptographicOperations.FixedTimeEquals(
        Encoding.ASCII.GetBytes(actualSha256),
        Encoding.ASCII.GetBytes(expectedSha256)))
    {
      return (false, null, $"Bundled '{ExiftoolArchiveName}' failed SHA-256 verification.");
    }

    var cacheRoot = cacheRootProvider();
    var targetDir = Path.Combine(cacheRoot, "tools", $"exiftool-{expectedSha256[..16]}");
    var targetExe = Path.Combine(targetDir, "exiftool.exe");
    var targetFilesDir = Path.Combine(targetDir, "exiftool_files");
    var sentinelPath = Path.Combine(targetDir, ".ready");

    lock (ArchiveExtractGate)
    {
      if (IsExtractedArchiveReady(sentinelPath, targetExe, targetFilesDir, expectedSha256))
      {
        return (true, targetExe, null);
      }

      var parentDir = Path.GetDirectoryName(targetDir)!;
      Directory.CreateDirectory(parentDir);
      var stagingDir = Path.Combine(parentDir, $".exiftool-{expectedSha256[..16]}-staging-{Guid.NewGuid():N}");
      try
      {
        var stagingFilesDir = Path.Combine(stagingDir, "exiftool_files");
        Directory.CreateDirectory(stagingFilesDir);
        ExtractZipSafely(archivePath, stagingFilesDir);
        File.Copy(bundledExePath, Path.Combine(stagingDir, "exiftool.exe"), overwrite: true);
        File.WriteAllText(Path.Combine(stagingDir, ".ready"), expectedSha256 + "\n", new UTF8Encoding(false));

        if (Directory.Exists(targetDir))
        {
          if (IsExtractedArchiveReady(sentinelPath, targetExe, targetFilesDir, expectedSha256))
          {
            TryDeleteDirectory(stagingDir);
            return (true, targetExe, null);
          }

          TryDeleteDirectory(targetDir);
        }

        Directory.Move(stagingDir, targetDir);
        return (true, targetExe, null);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
      {
        TryDeleteDirectory(stagingDir);
        if (IsExtractedArchiveReady(sentinelPath, targetExe, targetFilesDir, expectedSha256))
        {
          return (true, targetExe, null);
        }

        return (false, null, $"Could not unpack bundled '{ExiftoolArchiveName}': {ex.Message}");
      }
    }
  }

  private static bool IsExtractedArchiveReady(string sentinelPath, string targetExe, string targetFilesDir, string expectedSha256)
  {
    try
    {
      if (!File.Exists(sentinelPath) || !File.Exists(targetExe) || !Directory.Exists(targetFilesDir))
      {
        return false;
      }

      var recorded = File.ReadAllText(sentinelPath, Encoding.UTF8).Trim();
      return string.Equals(recorded, expectedSha256, StringComparison.Ordinal);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }

  private static void ExtractZipSafely(string archivePath, string destinationDir)
  {
    var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDir));
    var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
    using var archive = ZipFile.OpenRead(archivePath);
    foreach (var entry in archive.Entries)
    {
      var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
      if ((unixMode & 0xF000) == 0xA000)
      {
        throw new InvalidDataException($"Refusing symlink entry '{entry.FullName}' in '{ExiftoolArchiveName}'.");
      }

      var normalized = entry.FullName.Replace('\\', '/');
      if (string.IsNullOrEmpty(normalized)
          || normalized.StartsWith('/')
          || normalized.Contains('\0')
          || (normalized.Length >= 2 && normalized[1] == ':'))
      {
        throw new InvalidDataException($"Refusing unsafe archive entry path '{entry.FullName}'.");
      }

      var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
      if (segments.Any(s => s is "." or ".."))
      {
        throw new InvalidDataException($"Refusing path traversal entry '{entry.FullName}'.");
      }

      if (segments.Length == 0)
      {
        continue;
      }

      var targetPath = Path.GetFullPath(Path.Combine(new[] { fullRoot }.Concat(segments).ToArray()));
      if (!targetPath.StartsWith(rootPrefix, HostPaths.Comparison))
      {
        throw new InvalidDataException($"Archive entry '{entry.FullName}' escaped extraction directory.");
      }

      if (normalized.EndsWith('/'))
      {
        Directory.CreateDirectory(targetPath);
        continue;
      }

      var parent = Path.GetDirectoryName(targetPath);
      if (!string.IsNullOrEmpty(parent))
      {
        Directory.CreateDirectory(parent);
      }

      entry.ExtractToFile(targetPath, overwrite: true);
    }
  }

  private static void TryDeleteDirectory(string path)
  {
    try
    {
      if (Directory.Exists(path))
      {
        Directory.Delete(path, recursive: true);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }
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
