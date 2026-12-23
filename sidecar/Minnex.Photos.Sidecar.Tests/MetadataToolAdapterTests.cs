using Minnex.Photos.Sidecar;

internal static class MetadataToolAdapterTests
{
  public static void Run()
  {
    ExiftoolBatchWritesStayOpenProtocolAndParsesReadyFramedJson();
    ExiftoolReportsPerFileFailuresFromStdErrWhenOutputIsMissing();
    ExiftoolMarksBatchTimedOutAndKillsTheProcess();
    ExiftoolReplacesCrashedProcessesOnTheNextBatch();
    ExiftoolShutsDownStayOpenProcessesCleanly();
    ExiftoolReleasesIdleProcessesForSlotContention();
    ExiftoolReportsMalformedJsonOutput();
    FfprobeBuildsProbeCommandAndParsesJson();
    FfprobeCapturesStdErrOnNonzeroExit();
    FfprobeTimesOutAndKillsTheProcess();
    LocatorRejectsMissingConfiguredPath();
    LocatorResolvesToolsFromPathProbe();
    LocatorEnforcesOverrideThenBundledThenPathPrecedence();
    DecodeOptionsHonorDocumentedOverrideEnvironmentVariables();
    FfmpegBuildGuardRejectsGplNonfreeAndEmptyConfigurations();
    DoctorReportsToolProvenanceAndVersions();
    AHangingToolIsProbedWithinOneDeadline();
    SlotSourceBlocksAtTheGateLimit();
  }

  private static void ExiftoolBatchWritesStayOpenProtocolAndParsesReadyFramedJson()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeStayOpenProcess(files => new[]
    {
            "[",
            $"{{\"SourceFile\":\"{files[0]}\",\"File:MIMEType\":\"image/jpeg\"}},",
            $"{{\"SourceFile\":\"{files[1]}\",\"File:MIMEType\":\"image/png\"}}",
            "]",
    }));
    using var adapter = CreateExiftoolAdapter(launcher);

    var results = adapter.ExtractBatch(new[] { "C:/photos/a.jpg", "C:/photos/b.png" }, CancellationToken.None);

    var toolLaunches = launcher.ToolLaunches;
    Require(toolLaunches.Count == 1, "Stay-open extraction should launch one exiftool process per adapter.");
    Require(toolLaunches[0].StartInfo.Arguments.SequenceEqual(new[] { "-stay_open", "True", "-@", "-", "-common_args", "-charset", "filename=utf8" }), "Stay-open extraction should launch exiftool in stay-open argfile mode.");
    var process = (FakeStayOpenProcess)toolLaunches[0].Process;
    Require(
            process.InputLines.SequenceEqual(new[]
            {
              "-json", "-a", "-G1:4", "-n", "--FileModifyDate", "--FileAccessDate", "--FileInodeChangeDate", "--FilePermissions", "--FileCreateDate",
              "C:/photos/a.jpg", "C:/photos/b.png", "-execute",
            }),
            $"A batch should send exactly the evidence arguments, keeping every tag with its precise group and copy number, then the file paths and -execute; sent: {string.Join(" ", process.InputLines)}");
    Require(results.Count == 2 && results.All(result => result.Outcome == MetadataToolInvocationOutcome.Success), "Ready-framed JSON output should map to per-file successes.");
    Require(results[0].Output?.GetProperty("File:MIMEType").GetString() == "image/jpeg", "Per-file JSON payloads should map by SourceFile.");
  }

  private static void ExiftoolReportsPerFileFailuresFromStdErrWhenOutputIsMissing()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeStayOpenProcess(
            files => new[] { $"[{{\"SourceFile\":\"{files[0]}\"}}]" },
            stdErr: "Error: File format error - C:/photos/broken.png"));
    using var adapter = CreateExiftoolAdapter(launcher);

    var results = adapter.ExtractBatch(new[] { "C:/photos/ok.jpg", "C:/photos/broken.png" }, CancellationToken.None);

    Require(results[0].Outcome == MetadataToolInvocationOutcome.Success, "Files with JSON output should succeed even when siblings fail.");
    Require(results[0].StdErr is null, "Stderr lines about other files should not attach to healthy items.");
    Require(results[1].Outcome == MetadataToolInvocationOutcome.ToolFailed, "Files missing from the JSON payload should fail their item.");
    Require(results[1].ErrorMessage?.Contains("File format error", StringComparison.Ordinal) == true, "Per-file failures should carry the captured stderr detail.");
  }

  private static void ExiftoolMarksBatchTimedOutAndKillsTheProcess()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeStayOpenProcess(_ => Array.Empty<string>(), suppressReady: true));
    using var adapter = CreateExiftoolAdapter(launcher, stayOpenBatchTimeoutMs: 200);

    var results = adapter.ExtractBatch(new[] { "C:/photos/hang.jpg" }, CancellationToken.None);

    Require(results.Single().Outcome == MetadataToolInvocationOutcome.Timeout, "Batches that never emit {ready} should time out.");
    Require(((FakeStayOpenProcess)launcher.ToolLaunches.Single().Process).Disposed, "Timed-out exiftool processes should be torn down.");
  }

  private static void ExiftoolReplacesCrashedProcessesOnTheNextBatch()
  {
    var crashed = false;
    var launcher = FakeLauncher.ForTool(() =>
    {
      if (!crashed)
      {
        crashed = true;
        return new FakeStayOpenProcess(_ => Array.Empty<string>(), crashOnExecute: true, stdErr: "Segmentation fault");
      }

      return new FakeStayOpenProcess(files => new[] { $"[{{\"SourceFile\":\"{files[0]}\"}}]" });
    });
    using var adapter = CreateExiftoolAdapter(launcher);

    var crashedResults = adapter.ExtractBatch(new[] { "C:/photos/a.jpg" }, CancellationToken.None);
    var recoveredResults = adapter.ExtractBatch(new[] { "C:/photos/a.jpg" }, CancellationToken.None);

    Require(crashedResults.Single().Outcome == MetadataToolInvocationOutcome.ProcessCrashed, "A dead stay-open process should fail the in-flight batch as crashed.");
    Require(crashedResults.Single().StdErr?.Contains("Segmentation fault", StringComparison.Ordinal) == true, "Crash results should capture stderr.");
    Require(launcher.ToolLaunches.Count == 2, "The next batch after a crash should spawn a replacement process.");
    Require(recoveredResults.Single().Outcome == MetadataToolInvocationOutcome.Success, "Replacement processes should serve subsequent batches.");
  }

  private static void ExiftoolShutsDownStayOpenProcessesCleanly()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeStayOpenProcess(files => new[] { $"[{{\"SourceFile\":\"{files[0]}\"}}]" }));
    var adapter = CreateExiftoolAdapter(launcher);
    adapter.ExtractBatch(new[] { "C:/photos/a.jpg" }, CancellationToken.None);

    adapter.Dispose();

    var process = (FakeStayOpenProcess)launcher.ToolLaunches.Single().Process;
    var shutdownIndex = process.InputLines.IndexOf("-stay_open");
    Require(shutdownIndex >= 0 && process.InputLines.Skip(shutdownIndex).Take(3).SequenceEqual(new[] { "-stay_open", "False", "-execute" }), "Dispose should send the documented stay-open shutdown sequence.");
    Require(process.Disposed, "Dispose should release the stay-open process.");
  }

  private static void ExiftoolReleasesIdleProcessesForSlotContention()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeStayOpenProcess(files => new[] { $"[{{\"SourceFile\":\"{files[0]}\"}}]" }));
    using var adapter = CreateExiftoolAdapter(launcher);
    adapter.ExtractBatch(new[] { "C:/photos/a.jpg" }, CancellationToken.None);

    adapter.ReleaseIdleToolResources();

    Require(((FakeStayOpenProcess)launcher.ToolLaunches.Single().Process).Disposed, "Releasing idle tool resources should shut the stay-open process down and free its slot.");
    var recovered = adapter.ExtractBatch(new[] { "C:/photos/a.jpg" }, CancellationToken.None);
    Require(launcher.ToolLaunches.Count == 2, "Batches after an idle release should spawn a fresh stay-open process.");
    Require(recovered.Single().Outcome == MetadataToolInvocationOutcome.Success, "Idle release must not fail later batches.");
  }

  private static void ExiftoolReportsMalformedJsonOutput()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeStayOpenProcess(_ => new[] { "this is not json" }));
    using var adapter = CreateExiftoolAdapter(launcher);

    var results = adapter.ExtractBatch(new[] { "C:/photos/a.jpg" }, CancellationToken.None);

    Require(results.Single().Outcome == MetadataToolInvocationOutcome.MalformedOutput, "Non-JSON payloads should mark the batch items as malformed output.");
  }

  private static void FfprobeBuildsProbeCommandAndParsesJson()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeExitingProcess(
            exitCode: 0,
            stdout: "{\"format\":{\"format_name\":\"avi\",\"duration\":\"6.36\"},\"streams\":[]}"));
    using var adapter = CreateFfprobeAdapter(launcher);

    var result = adapter.Probe("C:/videos/clip.avi", CancellationToken.None);

    var startInfo = launcher.ToolLaunches.Single().StartInfo;
    Require(startInfo.Arguments.SequenceEqual(new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", "C:/videos/clip.avi" }), "Ffprobe should probe with the documented JSON argument set.");
    Require(result.Outcome == MetadataToolInvocationOutcome.Success, "Zero-exit ffprobe runs with JSON output should succeed.");
    Require(result.Output?.GetProperty("format").GetProperty("format_name").GetString() == "avi", "Ffprobe output should parse the JSON document.");
  }

  private static void FfprobeCapturesStdErrOnNonzeroExit()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeExitingProcess(exitCode: 1, stdout: string.Empty, stdErr: "moov atom not found"));
    using var adapter = CreateFfprobeAdapter(launcher);

    var result = adapter.Probe("C:/videos/corrupt.mp4", CancellationToken.None);

    Require(result.Outcome == MetadataToolInvocationOutcome.ToolFailed, "Nonzero ffprobe exits should fail the item.");
    Require(result.ErrorMessage?.Contains("moov atom not found", StringComparison.Ordinal) == true, "Ffprobe failures should capture stderr as the error message.");
  }

  private static void FfprobeTimesOutAndKillsTheProcess()
  {
    var launcher = FakeLauncher.ForTool(() => new FakeExitingProcess(exitCode: 0, stdout: string.Empty, neverExits: true));
    using var adapter = CreateFfprobeAdapter(launcher, processTimeoutMs: 150);

    var result = adapter.Probe("C:/videos/hang.mkv", CancellationToken.None);

    Require(result.Outcome == MetadataToolInvocationOutcome.Timeout, "Hanging ffprobe processes should time out.");
    Require(((FakeExitingProcess)launcher.ToolLaunches.Single().Process).Killed, "Timed-out ffprobe processes should be killed.");
  }

  private static void LocatorRejectsMissingConfiguredPath()
  {
    var launcher = FakeLauncher.ForTool(() => throw new InvalidOperationException("The locator must not probe missing configured paths."));
    var locator = new MetadataToolLocator(launcher, _ => null, fileExists: _ => false);

    var availability = locator.Probe("exiftool", "C:/missing/exiftool.exe", "-ver");

    Require(!availability.Available, "Missing configured tool paths should report unavailable.");
    Require(availability.Error?.Contains("C:/missing/exiftool.exe", StringComparison.Ordinal) == true, "Configured-path failures should name the configured path.");
  }

  private static void LocatorResolvesToolsFromPathProbe()
  {
    var toolDirectory = Path.Combine("C:", "tools-on-path");
    var toolPath = Path.Combine(toolDirectory, "exiftool.exe");
    var launcher = FakeLauncher.ForTool(() => throw new InvalidOperationException("Only the version probe should launch."));
    var locator = new MetadataToolLocator(
            launcher,
            name => name == "PATH" ? toolDirectory : null,
            fileExists: candidate => string.Equals(candidate, toolPath, StringComparison.OrdinalIgnoreCase),
            isWindows: true,
            bundledToolsRoot: Path.Combine("C:", "no-bundled-tools"));

    var availability = locator.Probe("exiftool", configuredPath: null, "-ver");

    Require(availability.Available, "PATH-resolved tools that answer the version probe should be available.");
    Require(availability.Version == "12.96", "Availability should capture the probed tool version.");
    Require(string.Equals(availability.ResolvedPath, toolPath, StringComparison.OrdinalIgnoreCase), "Availability should record the resolved executable path.");
    Require(availability.Source == MetadataToolSource.SystemPath, $"PATH-resolved tools should report SystemPath provenance; got {availability.Source}.");
  }

  private static void LocatorEnforcesOverrideThenBundledThenPathPrecedence()
  {
    var bundledRoot = Path.Combine("C:", "engine", "tools");
    var pathRoot = Path.Combine("C:", "system-path");
    var overridePath = Path.Combine("C:", "override", "exiftool.exe");
    var bundledPath = Path.Combine(bundledRoot, "exiftool.exe");
    var systemPath = Path.Combine(pathRoot, "exiftool.exe");

    var launcher = FakeLauncher.ForTool(() => throw new InvalidOperationException("Only version probes should launch."));
    var allPresent = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { overridePath, bundledPath, systemPath };
    var locator = new MetadataToolLocator(
        launcher,
        name => name == "PATH" ? pathRoot : null,
        fileExists: allPresent.Contains,
        isWindows: true,
        bundledToolsRoot: bundledRoot);

    var fromOverride = locator.Probe("exiftool", overridePath, "-ver");
    Require(fromOverride.Available && fromOverride.Source == MetadataToolSource.Override && string.Equals(fromOverride.ResolvedPath, overridePath, StringComparison.OrdinalIgnoreCase),
        $"Explicit override must take precedence over bundled tools and PATH; got {fromOverride}.");

    var fromBundled = locator.Probe("exiftool", configuredPath: null, "-ver");
    Require(fromBundled.Available && fromBundled.Source == MetadataToolSource.Bundled && string.Equals(fromBundled.ResolvedPath, bundledPath, StringComparison.OrdinalIgnoreCase),
        $"Bundled tools directory must take precedence over PATH; got {fromBundled}.");

    var missingOverride = locator.Probe("exiftool", Path.Combine("C:", "missing", "exiftool.exe"), "-ver");
    Require(!missingOverride.Available && missingOverride.Source == MetadataToolSource.Override && missingOverride.Error?.Contains("does not exist", StringComparison.Ordinal) == true,
        $"Missing explicit override must fail loudly instead of falling back to bundled or PATH; got {missingOverride}.");

    var onlyMissing = new MetadataToolLocator(launcher, _ => null, fileExists: _ => false, isWindows: true, bundledToolsRoot: bundledRoot);
    var unavailable = onlyMissing.Probe("ffprobe", configuredPath: null, "-version");
    Require(!unavailable.Available && unavailable.Error?.Contains(bundledRoot, StringComparison.OrdinalIgnoreCase) == true,
        $"Missing tool everywhere should produce an actionable error naming the bundled tools path; got {unavailable}.");
  }

  private static void DecodeOptionsHonorDocumentedOverrideEnvironmentVariables()
  {
    var values = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["MINNEX_EXTRACTION_EXIFTOOL_PATH"] = "/override/exiftool",
      ["MINNEX_FINGERPRINT_EXIFTOOL_PATH"] = "/legacy/exiftool",
      ["MINNEX_DECODE_FFMPEG_PATH"] = "/override/ffmpeg",
      ["MINNEX_FINGERPRINT_FFMPEG_PATH"] = "/legacy/ffmpeg",
      ["MINNEX_DECODE_MAGICK_PATH"] = "/override/magick",
      ["MINNEX_FINGERPRINT_MAGICK_PATH"] = "/legacy/magick",
    };
    var options = MediaDecodeToolOptions.FromEnvironment(key => values.GetValueOrDefault(key));
    Require(options.ExiftoolPath == "/override/exiftool", $"Expected MINNEX_EXTRACTION_EXIFTOOL_PATH; got {options.ExiftoolPath}.");
    Require(options.FfmpegPath == "/override/ffmpeg", $"Expected MINNEX_DECODE_FFMPEG_PATH; got {options.FfmpegPath}.");
    Require(options.MagickPath == "/override/magick", $"Expected MINNEX_DECODE_MAGICK_PATH; got {options.MagickPath}.");
  }

  private static void FfmpegBuildGuardRejectsGplNonfreeAndEmptyConfigurations()
  {
    const string lgplBuildConf = """
      ffmpeg version 7.1 Copyright (c) 2000-2025 the FFmpeg developers
      configuration:
        --enable-shared
        --disable-static
        --disable-gpl
        --disable-nonfree
        --enable-filter=scale
      """;
    const string lgplLicense = "ffmpeg is free software; you can redistribute it and/or modify it under the terms of the GNU Lesser General Public License (LGPL) version 2.1 or later.";

    var ok = FfmpegBuildGuard.ValidateBuildConfiguration(lgplBuildConf, lgplLicense);
    Require(ok.IsCompliant && ok.ForbiddenFlags.Count == 0, $"LGPL-only FFmpeg configuration must pass; got {ok.FailureReason}.");

    var gpl = FfmpegBuildGuard.ValidateBuildConfiguration("configuration:\n  --enable-gpl\n  --enable-shared", lgplLicense);
    Require(!gpl.IsCompliant && gpl.ForbiddenFlags.Contains("--enable-gpl"), "FFmpeg reporting --enable-gpl must be rejected.");

    var nonfree = FfmpegBuildGuard.ValidateBuildConfiguration("configuration:\n  --enable-nonfree\n  --enable-shared", lgplLicense);
    Require(!nonfree.IsCompliant && nonfree.ForbiddenFlags.Contains("--enable-nonfree"), "FFmpeg reporting --enable-nonfree must be rejected.");

    var gplBanner = FfmpegBuildGuard.ValidateBuildConfiguration(lgplBuildConf, "This version of ffmpeg is licensed under the GNU General Public License version 3.");
    Require(!gplBanner.IsCompliant, "FFmpeg reporting GPL-only license banner must be rejected.");

    var empty = FfmpegBuildGuard.ValidateBuildConfiguration(string.Empty);
    Require(!empty.IsCompliant, "Empty -buildconf output must never coerce into compliant.");

    var missingBlock = FfmpegBuildGuard.ValidateBuildConfiguration("ffmpeg version 7.1");
    Require(!missingBlock.IsCompliant, "Unparseable -buildconf output without configuration block must be rejected.");
  }

  private static void DoctorReportsToolProvenanceAndVersions()
  {
    var bundledRoot = Path.Combine("C:", "engine", "tools");
    var pathRoot = Path.Combine("C:", "system-path");
    var env = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["PATH"] = pathRoot,
      ["MINNEX_DECODE_FFMPEG_PATH"] = Path.Combine("C:", "custom", "ffmpeg.exe"),
    };
    var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
      Path.Combine(bundledRoot, "exiftool.exe"),
      Path.Combine(bundledRoot, "dcraw_emu.exe"),
      Path.Combine(pathRoot, "ffprobe.exe"),
      Path.Combine("C:", "custom", "ffmpeg.exe"),
    };
    var launcher = FakeLauncher.ForTool(() => throw new InvalidOperationException("Only version probes should launch."));
    var locator = new MetadataToolLocator(launcher, key => env.GetValueOrDefault(key), existing.Contains, isWindows: true, bundledToolsRoot: bundledRoot);
    var probed = PhotosCli.ProbeMediaTools(locator, key => env.GetValueOrDefault(key)).ToDictionary(item => item.ToolName, StringComparer.Ordinal);

    Require(probed["exiftool"].Available && PhotosCli.FormatToolSource(probed["exiftool"].Source) == "bundled", "Doctor should report bundled exiftool provenance.");
    Require(probed["dcraw_emu"].Available && PhotosCli.FormatToolSource(probed["dcraw_emu"].Source) == "bundled", "Doctor should report bundled dcraw_emu provenance.");
    Require(probed["ffprobe"].Available && PhotosCli.FormatToolSource(probed["ffprobe"].Source) == "system_path", "Doctor should report system_path ffprobe provenance.");
    Require(probed["ffmpeg"].Available && PhotosCli.FormatToolSource(probed["ffmpeg"].Source) == "override", "Doctor should report override ffmpeg provenance.");
    Require(!probed["magick"].Available && PhotosCli.FormatToolSource(probed["magick"].Source) == "missing", "Doctor should report missing magick provenance.");

    // Verify ProductionMediaDecodeAdapter resolves bundled tools with empty PATH and no external overrides.
    var bundledOnlyExisting = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
      Path.Combine(bundledRoot, "exiftool.exe"),
      Path.Combine(bundledRoot, "ffmpeg.exe"),
      Path.Combine(bundledRoot, "magick.exe"),
    };
    var decodeLauncher = FakeLauncher.ForTool(() => throw new InvalidOperationException("Version probes only."));
    var bundledOnlyLocator = new MetadataToolLocator(decodeLauncher, _ => null, bundledOnlyExisting.Contains, isWindows: true, bundledToolsRoot: bundledRoot);
    var bundledMagick = bundledOnlyLocator.Probe("magick", configuredPath: null, "-version");
    var bundledFfmpeg = bundledOnlyLocator.Probe("ffmpeg", configuredPath: null, "-version");
    Require(bundledMagick.Available && bundledMagick.Source == MetadataToolSource.Bundled, "Bundled magick resolves with empty PATH.");
    Require(bundledFfmpeg.Available && bundledFfmpeg.Source == MetadataToolSource.Bundled, "Bundled ffmpeg resolves with empty PATH.");
    var adapter = new ProductionMediaDecodeAdapter(MediaDecodeToolOptions.FromEnvironment(_ => null), locator: bundledOnlyLocator);
    var missingSource = adapter.Decode(new MediaDecodeRequest(Path.Combine(bundledRoot, "missing.jpg"), "jpg", MediaDecodeSettings.CreateDefault()), CancellationToken.None);
    Require(!missingSource.Success && missingSource.WarningType == "decode_failure", "ProductionMediaDecodeAdapter initializes cleanly with bundled-only locator and empty PATH.");
  }

  /// <summary>
  /// A tool that hangs on its version probe uses up one deadline for all its candidate paths, so a
  /// second copy of the same tool further down the PATH is not probed and waited for again.
  /// </summary>
  private static void AHangingToolIsProbedWithinOneDeadline()
  {
    var directories = new[] { Path.Combine("C:", "first"), Path.Combine("C:", "second") };
    var launcher = FakeLauncher.Hanging();
    var locator = new MetadataToolLocator(
            launcher,
            name => name == "PATH" ? string.Join(';', directories) : null,
            fileExists: candidate => directories.Any(directory => string.Equals(candidate, Path.Combine(directory, "magick.exe"), StringComparison.OrdinalIgnoreCase)),
            isWindows: true,
            bundledToolsRoot: Path.Combine("C:", "no-bundled-tools"),
            probeTimeout: TimeSpan.FromMilliseconds(300));

    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    var availability = locator.Probe("magick", configuredPath: null, "-version");
    elapsed.Stop();

    Require(!availability.Available && availability.Error?.Contains("did not answer", StringComparison.Ordinal) == true, $"A hanging tool must be unavailable; got {availability.Error}.");
    Require(launcher.Launches.Count == 1 && ((FakeExitingProcess)launcher.Launches[0].Process).Killed, $"Only the first candidate may be probed, and its process must be killed; launched {launcher.Launches.Count}.");
    Require(elapsed.Elapsed < TestWait.Limit, $"The probe must end at its one deadline; took {elapsed.ElapsedMilliseconds} ms.");
  }

  private static void SlotSourceBlocksAtTheGateLimit()
  {
    using var gate = new SemaphoreSlim(2, 2);
    var slotSource = new ExternalToolSlotSource(cancellationToken =>
    {
      gate.Wait(cancellationToken);
      return new ReleaseSlot(() => gate.Release());
    });

    var first = slotSource.Acquire(CancellationToken.None);
    var second = slotSource.Acquire(CancellationToken.None);
    using var blockedStarted = new ManualResetEventSlim();
    IDisposable? third = null;
    var blockedThread = new Thread(() =>
    {
      blockedStarted.Set();
      third = slotSource.Acquire(CancellationToken.None);
    });
    blockedThread.Start();
    Require(blockedStarted.Wait(TestWait.Limit), "The blocked thread should start.");
    Thread.Sleep(150);
    Require(third is null, "Slot acquisition beyond the gate limit should block until a slot frees.");

    first.Dispose();
    Require(blockedThread.Join(TestWait.Limit), "Releasing a slot should unblock waiting acquisitions.");
    Require(third is not null, "The blocked acquisition should complete after a release.");

    using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    try
    {
      slotSource.Acquire(cancellation.Token);
      Require(false, "Cancelled slot acquisition should throw instead of returning.");
    }
    catch (OperationCanceledException)
    {
    }

    second.Dispose();
    third?.Dispose();
    Require(gate.CurrentCount == 2, "Every acquired slot should be released back to the gate.");
  }

  private static ExiftoolStayOpenAdapter CreateExiftoolAdapter(FakeLauncher launcher, int stayOpenBatchTimeoutMs = 5000)
  {
    var configuredPath = Path.Combine("C:", "fake-tools", "exiftool.exe");
    return new ExiftoolStayOpenAdapter(
            launcher,
            new MetadataToolLocator(launcher, _ => null, fileExists: candidate => candidate == configuredPath),
            new MetadataExtractionToolOptions(ExiftoolPath: configuredPath, StayOpenBatchTimeoutMs: stayOpenBatchTimeoutMs));
  }

  private static FfprobeAdapter CreateFfprobeAdapter(FakeLauncher launcher, int processTimeoutMs = 5000)
  {
    var configuredPath = Path.Combine("C:", "fake-tools", "ffprobe.exe");
    return new FfprobeAdapter(
            launcher,
            new MetadataToolLocator(launcher, _ => null, fileExists: candidate => candidate == configuredPath),
            new MetadataExtractionToolOptions(FfprobePath: configuredPath, ProcessTimeoutMs: processTimeoutMs),
            new ExternalToolSlotSource());
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class ReleaseSlot : IDisposable
  {
    private readonly Action release;
    private int disposed;

    public ReleaseSlot(Action release) => this.release = release;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref disposed, 1) == 0)
      {
        release();
      }
    }
  }

  private sealed class FakeLauncher : IExternalProcessLauncher
  {
    private readonly Func<ExternalToolProcessStartInfo, IExternalToolProcess> factory;

    private FakeLauncher(Func<ExternalToolProcessStartInfo, IExternalToolProcess> factory) => this.factory = factory;

    public List<(ExternalToolProcessStartInfo StartInfo, IExternalToolProcess Process)> Launches { get; } = new();

    public List<(ExternalToolProcessStartInfo StartInfo, IExternalToolProcess Process)> ToolLaunches =>
            Launches.Where(launch => !IsVersionProbe(launch.StartInfo)).ToList();

    public static FakeLauncher ForTool(Func<IExternalToolProcess> toolProcessFactory) => new(startInfo =>
            IsVersionProbe(startInfo)
                    ? (startInfo.Arguments.Count == 0
                        ? new FakeExitingProcess(exitCode: 1, stdout: "dcraw_emu: almost complete dcraw emulator")
                        : new FakeExitingProcess(exitCode: 0, stdout: "12.96"))
                    : toolProcessFactory());

    /// <summary>Every process, the version probe too, runs without output and never exits.</summary>
    public static FakeLauncher Hanging() => new(_ => new FakeExitingProcess(exitCode: 0, stdout: string.Empty, neverExits: true));

    public IExternalToolProcess Launch(ExternalToolProcessStartInfo startInfo)
    {
      var process = factory(startInfo);
      Launches.Add((startInfo, process));
      return process;
    }

    private static bool IsVersionProbe(ExternalToolProcessStartInfo startInfo) =>
            startInfo.Arguments.Count == 0
            || (startInfo.Arguments.Count == 1 && startInfo.Arguments[0] is "-ver" or "-version");
  }

  private sealed class FakeStayOpenProcess : IExternalToolProcess
  {
    private readonly Func<IReadOnlyList<string>, IReadOnlyList<string>> executeScript;
    private readonly bool suppressReady;
    private readonly bool crashOnExecute;
    private string stdErr;
    private readonly Queue<string> outputQueue = new();
    private readonly List<string> pendingBatch = new();
    private bool shutdownRequested;
    private bool exited;

    public FakeStayOpenProcess(
            Func<IReadOnlyList<string>, IReadOnlyList<string>> executeScript,
            bool suppressReady = false,
            bool crashOnExecute = false,
            string stdErr = "")
    {
      this.executeScript = executeScript;
      this.suppressReady = suppressReady;
      this.crashOnExecute = crashOnExecute;
      this.stdErr = stdErr;
    }

    public List<string> InputLines { get; } = new();

    public bool Killed { get; private set; }

    public bool Disposed { get; private set; }

    public bool HasExited => exited;

    public int ExitCode => 0;

    public void WriteInputLine(string line)
    {
      if (exited)
      {
        throw new IOException("The stay-open process has exited.");
      }

      InputLines.Add(line);
      if (line == "-stay_open")
      {
        return;
      }

      if (line == "False" && InputLines.Count >= 2 && InputLines[^2] == "-stay_open")
      {
        shutdownRequested = true;
        return;
      }

      if (line != "-execute")
      {
        if (!line.StartsWith('-'))
        {
          pendingBatch.Add(line);
        }

        return;
      }

      if (shutdownRequested)
      {
        exited = true;
        return;
      }

      if (crashOnExecute)
      {
        exited = true;
        pendingBatch.Clear();
        return;
      }

      foreach (var outputLine in executeScript(pendingBatch.ToArray()))
      {
        outputQueue.Enqueue(outputLine);
      }

      if (!suppressReady)
      {
        outputQueue.Enqueue("{ready}");
      }

      pendingBatch.Clear();
    }

    public string? ReadOutputLine(TimeSpan timeout, out bool endOfOutput)
    {
      if (outputQueue.TryDequeue(out var line))
      {
        endOfOutput = false;
        return line;
      }

      endOfOutput = exited;
      if (!exited)
      {
        Thread.Sleep(Math.Min(20, Math.Max(1, (int)timeout.TotalMilliseconds)));
      }

      return null;
    }

    public bool WaitForExit(TimeSpan timeout) => exited;

    public void Kill()
    {
      Killed = true;
      exited = true;
    }

    public string DrainStandardError()
    {
      var drained = stdErr;
      stdErr = string.Empty;
      return drained;
    }

    public void Dispose()
    {
      Disposed = true;
      exited = true;
    }
  }

  private sealed class FakeExitingProcess : IExternalToolProcess
  {
    private readonly Queue<string> outputLines;
    private readonly string stdErr;
    private readonly bool neverExits;

    public FakeExitingProcess(int exitCode, string stdout, string stdErr = "", bool neverExits = false)
    {
      ExitCode = exitCode;
      this.stdErr = stdErr;
      this.neverExits = neverExits;
      outputLines = new Queue<string>(stdout.Length == 0
              ? Array.Empty<string>()
              : stdout.Split('\n', StringSplitOptions.TrimEntries));
    }

    public bool Killed { get; private set; }

    public bool HasExited => !neverExits || Killed;

    public int ExitCode { get; }

    public void WriteInputLine(string line) => throw new InvalidOperationException("Exiting fake processes take no input.");

    public string? ReadOutputLine(TimeSpan timeout, out bool endOfOutput)
    {
      if (outputLines.TryDequeue(out var line))
      {
        endOfOutput = false;
        return line;
      }

      endOfOutput = HasExited;
      return null;
    }

    public bool WaitForExit(TimeSpan timeout)
    {
      if (neverExits && !Killed)
      {
        Thread.Sleep(Math.Min(50, Math.Max(1, (int)timeout.TotalMilliseconds)));
        return false;
      }

      return true;
    }

    public void Kill() => Killed = true;

    public string DrainStandardError() => stdErr;

    public void Dispose()
    {
    }
  }
}
