using System.Diagnostics;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// The production decode cascade: format routing, the still fallbacks, tool deadlines, the shared
/// tool gate and the lifecycle of temporary decode workspaces and the tools' temporary files.
/// </summary>
internal static class MediaDecodeAdapterTests
{
  public static void Run(string repoRoot)
  {
    ALargePhotoRendersItsProxyWithinTheToolLimits();
    ImageMagickKeepsItsPixelCacheInTheDecodeWorkspace();
    ACancelledLargeRenderLeavesNoPixelCacheFiles();
    GimpLayersAreFlattenedOntoTheCanvas(repoRoot);
    UnreadableRawPreviewIsDecodedAgainAsFullRaw();
    DisplayDecodeOfARawTakesItsLargestEmbeddedJpeg(repoRoot);
    ImageMagickSixConvertPathIsSupported();
    ToolsAreProbedOnlyWhenADecodeNeedsThem();
    CommonStillScaleDoesNotLaunchProcesses();
    VideoFallbackSharesOneItemDeadline();
    WaitingForAToolSlotDoesNotUseTheVideoDeadline();
    RejectsUnboundedToolOptions();
    CancelledAndTimedOutToolsLeaveNoDecodedArtifacts();
    ToolSlotGateIsAcquiredOncePerProcessSpawn(repoRoot);
    CleanupFailureIsObservable();
    CancellationRemainsAuthoritativeWhenCleanupFails();
    RoutesFocusedFormatFamilies(repoRoot);
  }

  /// <summary>
  /// Each format family reaches its decoder, and the consumer reads the still the way the
  /// thumbnail stage does.
  /// </summary>
  private static void RoutesFocusedFormatFamilies(string repoRoot)
  {
    var adapter = new ProductionMediaDecodeAdapter();
    var cases = new (string Profile, string RelativePath, string Format, FingerprintDecodePath Path)[]
    {
      ("standard", "photos/wikimedia_commons/animated/loading_16px.gif", "gif", FingerprintDecodePath.LibvipsStill),
      ("extended-formats", "photos/wikimedia_commons/animated/animated_png_example_bouncing_beach_ball.apng", "apng", FingerprintDecodePath.LibvipsStill),
      ("extended-formats", "photos/libheif/examples/example.heic", "heic", FingerprintDecodePath.FfmpegHeif),
      ("extended-formats", "photos/libheif/examples/example.avif", "avif", FingerprintDecodePath.LibvipsStill),
      ("extended-formats", "photos/imagemagick/PerlMagick/t/png/input.mng", "mng", FingerprintDecodePath.ImagePrep),
      ("extended-formats", "photos/wikimedia_commons/webp/salemilese.webp", "webp", FingerprintDecodePath.LibvipsStill),
      ("extended-formats", "photos/raw_pixls_us/Canon/EOS 40D/_MG_0154.CR2", "cr2", FingerprintDecodePath.RawPreview),
      ("video", "videos/ucf101/CuttingInKitchen/v_CuttingInKitchen_g01_c01.avi", "avi", FingerprintDecodePath.FfmpegKeyframe),
    };

    foreach (var testCase in cases)
    {
      var path = CorpusPath(repoRoot, testCase.Profile, testCase.RelativePath);
      var (decodePath, warningType, hashed) = adapter.Decode(
              new MediaDecodeRequest(path, testCase.Format),
              decoded =>
              {
                Require(decoded.Success, $"{testCase.RelativePath} must decode: {decoded.Message}");
                return (decoded.DecodePath, decoded.WarningType, ReadHashView(decoded.StillImagePath!));
              },
              CancellationToken.None);
      Require(decodePath == testCase.Path && warningType is null, $"{testCase.RelativePath} must route to {testCase.Path} without warnings; got {decodePath} {warningType}.");
      Require(hashed, $"The decoded still of {testCase.RelativePath} must be readable.");
    }

    var truncatedVideo = CorpusPath(repoRoot, "video", "videos/ucf101/negative/v_ApplyEyeMakeup_g01_c01_truncated.avi");
    using (var video = adapter.Decode(new MediaDecodeRequest(truncatedVideo, "avi"), CancellationToken.None))
    {
      Require(!video.Success && video.WarningType == "keyframe_extraction_failure", $"A truncated video must fail as keyframe_extraction_failure; got {video.WarningType}.");
    }

    var plainText = CorpusPath(repoRoot, "negative", "photos/minnex_fixtures/negative/plain_text.jpg");
    var text = adapter.Decode(
            new MediaDecodeRequest(plainText, "jpg"),
            decoded => (decoded.DecodePath, WarningType: decoded.Success && ReadHashView(decoded.StillImagePath!) ? null : decoded.WarningType),
            CancellationToken.None);
    Require(text.WarningType == "decode_failure", $"A text file named .jpg must fail in libvips and in its image-preparation fallback; got {text.DecodePath} {text.WarningType}.");

    // The bundled libvips cannot load BMP, so a BMP goes straight to image preparation.
    var bmp = CorpusPath(repoRoot, "extended-formats", "photos/imagemagick/PerlMagick/t/input.bmp");
    var bitmap = adapter.Decode(
            new MediaDecodeRequest(bmp, "bmp"),
            decoded =>
            {
              Require(decoded.Success, $"The corpus BMP must decode: {decoded.Message}");
              Require(decoded.DecodePath == FingerprintDecodePath.ImagePrep && decoded.WarningType is null, $"The corpus BMP must go straight to image preparation; got {decoded.DecodePath} {decoded.WarningType}.");
              Require(ReadHashView(decoded.StillImagePath!), "The decoded still of the BMP must be readable.");
              return (decoded.Width, decoded.Height, CompareSmall(decoded.StillImagePath!, CorpusPath(repoRoot, "extended-formats", "photos/imagemagick/PerlMagick/t/tiff/input_truecolor.tif")).Difference);
            },
            CancellationToken.None);
    Require((bitmap.Width, bitmap.Height) == (70, 46) && bitmap.Difference < 4, $"The corpus BMP must show its 70x46 picture; got {bitmap.Width}x{bitmap.Height}, mean difference {bitmap.Difference:0.0}.");

    // A video frame smaller than the proxy bound keeps its size.
    var smallVideo = CorpusPath(repoRoot, "video", "videos/ucf101/CuttingInKitchen/v_CuttingInKitchen_g01_c01.avi");
    var frame = adapter.Decode(new MediaDecodeRequest(smallVideo, "avi"), decoded => (decoded.Width, decoded.Height), CancellationToken.None);
    Require(frame == (320, 240), $"The keyframe of a 320x240 video must not be enlarged; got {frame.Width}x{frame.Height}.");

    // GoPro RAW stores its image with VC-5. Without an embedded preview its decode fails as an
    // unsupported format that names the codec, and no full RAW decode is tried.
    var gpr = CorpusPath(repoRoot, "extended-formats", "photos/gopro_gpr/data/samples/Fusion/GPBK7066.GPR");
    foreach (var settings in new[] { MediaDecodeSettings.CreateDefault(), new MediaDecodeSettings(RawPreviewMinimumLongEdge: 2048) })
    {
      using var goPro = adapter.Decode(new MediaDecodeRequest(gpr, "gpr", settings), CancellationToken.None);
      Require(
              !goPro.Success && goPro.WarningType == "unsupported_visual_format" && goPro.Message?.Contains("VC-5", StringComparison.Ordinal) == true,
              $"A GoPro RAW must fail as a known unsupported codec; got {goPro.WarningType}: {goPro.Message}");
    }
  }

  /// <summary>
  /// A 24 MP colour photo in a long-tail format needs a 144 MB pixel cache. ImageMagick keeps it
  /// within the proxy limits and renders the bounded proxy.
  /// </summary>
  private static void ALargePhotoRendersItsProxyWithinTheToolLimits()
  {
    var root = CreateTempRoot("minnex-large-proxy");
    try
    {
      var source = Path.Combine(root, "large.ppm");
      using (var photo = File.Create(source))
      {
        photo.Write("P6\n6000 4000\n255\n"u8);
        var row = new byte[6000 * 3];
        for (var y = 0; y < 4000; y++)
        {
          Array.Fill(row, (byte)(y % 256));
          photo.Write(row);
        }
      }

      var adapter = new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(WorkspaceRoot: root));
      var size = adapter.Decode(
              new MediaDecodeRequest(source, "ppm"),
              decoded =>
              {
                Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.ImagePrep, $"A 24 MP photo must render an image-preparation proxy: {decoded.Message}");
                return (decoded.Width, decoded.Height);
              },
              CancellationToken.None);
      Require(size == (2048, 1365), $"The proxy of a 6000x4000 photo must be bounded to 2048x1365; got {size.Width}x{size.Height}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>ImageMagick is told to write its temporary pixel cache files into the proxy's workspace.</summary>
  private static void ImageMagickKeepsItsPixelCacheInTheDecodeWorkspace()
  {
    var root = CreateTempRoot("minnex-magick-temporary-path");
    try
    {
      var source = Path.Combine(root, "layered.psd");
      File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
      var runner = new RecordingToolRunner(createRenderedOutput: true);
      using var decoded = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(MagickPath: "test-magick", WorkspaceRoot: root),
              formatCatalog: null,
              VersionLocator(path => path.EndsWith("test-magick", StringComparison.Ordinal)),
              runner).Decode(new MediaDecodeRequest(source, "psd"), CancellationToken.None);
      var arguments = runner.Calls.Single().Arguments;
      var workspace = Path.GetDirectoryName(arguments[^1])!;
      var define = arguments.ToList().IndexOf($"registry:temporary-path={workspace}");
      Require(
              Path.GetFileName(workspace).StartsWith(ProductionMediaDecodeAdapter.WorkspacePrefix, StringComparison.Ordinal) && define > 0 && arguments[define - 1] == "-define",
              $"ImageMagick must keep its temporary files in the decode workspace; arguments {string.Join(' ', arguments)}.");
      Require(define < arguments.ToList().FindIndex(argument => argument.EndsWith("[0]", StringComparison.Ordinal)), "The temporary path must be set before the source is read.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// A 48 MP picture's pixel cache exceeds ImageMagick's memory limit, so it goes to a temporary
  /// file. That file appears inside the decode workspace, and cancelling the render (which kills
  /// ImageMagick) leaves no file behind.
  /// </summary>
  private static void ACancelledLargeRenderLeavesNoPixelCacheFiles()
  {
    var root = CreateTempRoot("minnex-magick-cancel");
    var workspaceRoot = Directory.CreateDirectory(Path.Combine(root, "workspaces")).FullName;
    try
    {
      var source = Path.Combine(root, "large.ppm");
      using (var photo = File.Create(source))
      {
        photo.Write("P6\n8000 6000\n255\n"u8);
        var row = new byte[8000 * 3];
        for (var y = 0; y < 6000; y++)
        {
          Array.Fill(row, (byte)(y % 256));
          photo.Write(row);
        }
      }

      var adapter = new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(WorkspaceRoot: workspaceRoot));
      using var cancellation = new CancellationTokenSource();
      var render = Task.Run(() => adapter.Decode(new MediaDecodeRequest(source, "ppm"), cancellation.Token).Dispose());
      var elapsed = Stopwatch.StartNew();
      string? spill = null;
      while (spill is null && !render.IsCompleted && elapsed.Elapsed < TimeSpan.FromMinutes(2))
      {
        spill = Directory.EnumerateFiles(workspaceRoot, "magick-*", SearchOption.AllDirectories).FirstOrDefault();
        Thread.Sleep(10);
      }

      Require(spill is not null, "The 48 MP pixel cache must be written to a temporary file inside the decode workspace.");
      cancellation.Cancel();
      try
      {
        render.GetAwaiter().GetResult();
        throw new InvalidOperationException("A cancelled render must stop with a cancellation.");
      }
      catch (OperationCanceledException)
      {
      }

      Require(!Directory.EnumerateFileSystemEntries(workspaceRoot).Any(), "A cancelled render must leave neither its workspace nor ImageMagick's pixel cache file.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// ImageMagick reads a GIMP image as one frame per layer, at the layer's size. The proxy shows
  /// every layer on the 100x90 canvas, not only the 50x51 bottom layer.
  /// </summary>
  private static void GimpLayersAreFlattenedOntoTheCanvas(string repoRoot)
  {
    var path = CorpusPath(repoRoot, "extended-formats", "photos/gimp/app/tests/files/gimp-2-6-file.xcf");
    var size = new ProductionMediaDecodeAdapter().Decode(
            new MediaDecodeRequest(path, "xcf"),
            decoded =>
            {
              Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.ImagePrep, $"The GIMP image must render an image-preparation proxy: {decoded.Message}");
              return (decoded.Width, decoded.Height);
            },
            CancellationToken.None);
    Require(size == (100, 90), $"The GIMP layers must be flattened onto the 100x90 canvas; got {size.Width}x{size.Height}.");
  }

  private static void UnreadableRawPreviewIsDecodedAgainAsFullRaw()
  {
    var root = CreateTempRoot("minnex-raw-preview-fallback");
    try
    {
      var source = Path.Combine(root, "preview.cr2");
      File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
      var runner = new RecordingToolRunner(capturedBytes: new byte[] { 0, 1, 2, 3 }, createRenderedOutput: true);
      var adapter = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(ExiftoolPath: "test-exiftool"),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("test-exiftool", StringComparison.Ordinal) || path.EndsWith("magick", StringComparison.Ordinal)),
              runner);
      var attempts = new List<(FingerprintDecodePath Path, PerceptualInputArtifactClass Artifact, string? WarningType, string? Message)>();

      var final = adapter.Decode(
              new MediaDecodeRequest(source, "cr2"),
              decoded =>
              {
                attempts.Add((decoded.DecodePath, decoded.ArtifactClass, decoded.WarningType, decoded.Message));
                if (decoded.DecodePath == FingerprintDecodePath.RawPreview)
                {
                  throw new PerceptualDecodeException("Simulated unreadable embedded preview.");
                }

                return decoded.DecodePath;
              },
              CancellationToken.None);

      Require(attempts.Count == 2 && final == FingerprintDecodePath.RawFull, $"An unreadable preview must be consumed again as a full RAW; attempts {attempts.Count}, final {final}.");
      Require(attempts[1].Artifact == PerceptualInputArtifactClass.RenderedProxy, "A full RAW decode must record the rendered proxy as its input.");
      Require(
              attempts[1].WarningType == "decode_fallback" && attempts[1].Message?.Contains("unusable", StringComparison.Ordinal) == true,
              $"The full RAW fallback must say that the preview was unusable; got {attempts[1].WarningType}: {attempts[1].Message}");
      Require(runner.CaptureCount == 2 && runner.Calls.Count == 1, $"The decode must capture the preview and the list of embedded JPEGs once each and render one proxy; captures {runner.CaptureCount}, renders {runner.Calls.Count}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void ImageMagickSixConvertPathIsSupported()
  {
    var root = CreateTempRoot("minnex-im6-test");
    try
    {
      var source = Path.Combine(root, "legacy.mng");
      File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
      var runner = new RecordingToolRunner(createRenderedOutput: true);
      var locator = new MetadataToolLocator(
              new VersionProcessLauncher(),
              getEnvironmentVariable: _ => string.Empty,
              fileExists: path => string.Equals(Path.GetFileName(path), "convert", StringComparison.Ordinal),
              isWindows: false,
              bundledToolsRoot: "/minnex-tools");
      var adapter = new ProductionMediaDecodeAdapter(options: null, formatCatalog: null, locator, runner);

      using var decoded = adapter.Decode(new MediaDecodeRequest(source, "mng"), CancellationToken.None);

      Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.ImagePrep, "ImageMagick 6 convert must remain a supported image-preparation backend.");
      Require(runner.Calls.Count == 1 && Path.GetFileName(runner.Calls[0].Executable) == "convert", "Image preparation must fall back from missing magick to the ImageMagick 6 convert executable.");

      // On Windows, convert.exe is the file-system conversion tool, so it is never probed or run.
      var windowsLauncher = new VersionProcessLauncher();
      var windowsRunner = new RecordingToolRunner(createRenderedOutput: true);
      var windows = new ProductionMediaDecodeAdapter(
              options: null,
              formatCatalog: null,
              new MetadataToolLocator(
                      windowsLauncher,
                      getEnvironmentVariable: _ => string.Empty,
                      fileExists: path => string.Equals(Path.GetFileName(path), "convert.exe", StringComparison.Ordinal),
                      isWindows: true,
                      bundledToolsRoot: "/minnex-tools"),
              windowsRunner);
      using var unavailable = windows.Decode(new MediaDecodeRequest(source, "mng"), CancellationToken.None);
      Require(!unavailable.Success && unavailable.WarningType == "decode_unavailable", $"Without magick.exe, image preparation must be unavailable on Windows; got {unavailable.WarningType}.");
      Require(windowsLauncher.Launched.Count == 0 && windowsRunner.Calls.Count == 0, $"convert.exe must not be probed or run on Windows; probed {string.Join(", ", windowsLauncher.Launched)}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// Each tool is probed on the first decode that needs it, and once. A still libvips reads probes
  /// nothing, a RAW preview probes only exiftool and a video only ffmpeg, so a missing or hanging
  /// ImageMagick never delays them.
  /// </summary>
  private static void ToolsAreProbedOnlyWhenADecodeNeedsThem()
  {
    var root = CreateTempRoot("minnex-lazy-tools");
    try
    {
      var still = Path.Combine(root, "still.png");
      using (var image = Image.Black(40, 30, bands: 3))
      {
        image.Pngsave(still);
      }

      var raw = Path.Combine(root, "camera.cr2");
      File.WriteAllBytes(raw, new byte[] { 1, 2, 3, 4 });
      var video = Path.Combine(root, "clip.avi");
      File.WriteAllBytes(video, new byte[] { 1, 2, 3, 4 });
      var layered = Path.Combine(root, "layered.psd");
      File.WriteAllBytes(layered, new byte[] { 1, 2, 3, 4 });
      var launcher = new VersionProcessLauncher();
      var adapter = new ProductionMediaDecodeAdapter(
              options: null,
              formatCatalog: null,
              new MetadataToolLocator(
                      launcher,
                      getEnvironmentVariable: _ => string.Empty,
                      fileExists: path => Path.GetFileName(path) is "exiftool" or "ffmpeg" or "magick",
                      isWindows: false,
                      bundledToolsRoot: "/minnex-tools"),
              new EmbeddedJpegToolRunner(previewLongEdge: 1600, fullLongEdge: 0));
      string[] Probed() => launcher.Launched.Select(Path.GetFileName).ToArray()!;

      adapter.Decode(new MediaDecodeRequest(still, "png"), CancellationToken.None).Dispose();
      Require(Probed().Length == 0, $"A libvips still must probe no tool; probed {string.Join(", ", Probed())}.");
      adapter.Decode(new MediaDecodeRequest(raw, "cr2"), CancellationToken.None).Dispose();
      adapter.Decode(new MediaDecodeRequest(raw, "cr2"), CancellationToken.None).Dispose();
      Require(Probed().SequenceEqual(new[] { "exiftool" }), $"RAW previews must probe exiftool once and nothing else; probed {string.Join(", ", Probed())}.");
      adapter.Decode(new MediaDecodeRequest(video, "avi"), CancellationToken.None).Dispose();
      Require(Probed().SequenceEqual(new[] { "exiftool", "ffmpeg" }), $"A video must probe only ffmpeg; probed {string.Join(", ", Probed())}.");
      adapter.Decode(new MediaDecodeRequest(layered, "psd"), CancellationToken.None).Dispose();
      adapter.Decode(new MediaDecodeRequest(layered, "psd"), CancellationToken.None).Dispose();
      Require(Probed().SequenceEqual(new[] { "exiftool", "ffmpeg", "magick" }), $"Image preparation must probe ImageMagick once; probed {string.Join(", ", Probed())}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void CommonStillScaleDoesNotLaunchProcesses()
  {
    var root = CreateTempRoot("minnex-decode-scale");
    try
    {
      var source = Path.Combine(root, "scale.jpg");
      File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
      var runner = new RecordingToolRunner();
      var adapter = new ProductionMediaDecodeAdapter(null, null, null, runner);
      var elapsed = Stopwatch.StartNew();
      for (var index = 0; index < 10_000; index++)
      {
        using var decoded = adapter.Decode(new MediaDecodeRequest(source, "jpg"), CancellationToken.None);
        Require(decoded.Success && decoded.StillImagePath == source, "A common still must be read from the source file itself.");
      }

      Require(runner.Calls.Count == 0 && runner.CaptureCount == 0, "Ten thousand common-still decodes must not launch external processes.");
      Require(elapsed.Elapsed < TimeSpan.FromSeconds(15), $"Ten thousand common-still routes exceeded the 15 second test budget: {elapsed.Elapsed}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void VideoFallbackSharesOneItemDeadline()
  {
    var root = CreateTempRoot("minnex-video-deadline");
    try
    {
      var source = Path.Combine(root, "deadline.avi");
      File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
      var runner = new HangingToolRunner();
      var adapter = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(ProcessTimeoutMs: 200),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("ffmpeg", StringComparison.Ordinal)),
              processRunner: runner);
      var elapsed = Stopwatch.StartNew();
      using var decoded = adapter.Decode(new MediaDecodeRequest(source, "avi"), CancellationToken.None);

      Require(!decoded.Success && decoded.WarningType == "decode_timeout", "An item-wide video deadline must fail a hanging decoder with a timeout warning.");
      Require(runner.RunCount == 1, "The zero-second video retry must not start after the shared item deadline expires.");
      Require(elapsed.Elapsed < TestWait.Limit, $"The video item exceeded the hang guard: {elapsed.Elapsed}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void WaitingForAToolSlotDoesNotUseTheVideoDeadline()
  {
    var root = CreateTempRoot("minnex-video-slot-wait");
    try
    {
      var source = Path.Combine(root, "queued.avi");
      File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
      var gate = new CountingToolGate();

      // Every slot stays busy for longer than the whole item deadline; the gate honours its
      // token like the shared gate does.
      IDisposable SlowGate(CancellationToken token)
      {
        token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(600));
        token.ThrowIfCancellationRequested();
        return gate.Acquire(token);
      }

      var adapter = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(ProcessTimeoutMs: 200),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("ffmpeg", StringComparison.Ordinal)),
              new RecordingToolRunner(createRenderedOutput: true),
              acquireToolSlot: SlowGate);

      using var decoded = adapter.Decode(new MediaDecodeRequest(source, "avi"), CancellationToken.None);

      Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.FfmpegKeyframe, $"Time spent waiting for a tool slot must not count toward the video item deadline: {decoded.WarningType} {decoded.Message}");
      Require(gate.Acquisitions == 1 && gate.Releases == 1, $"A keyframe decode must hold one tool slot; acquired {gate.Acquisitions}, released {gate.Releases}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void RejectsUnboundedToolOptions()
  {
    RequireThrows<ArgumentException>(
            () => new MediaDecodeToolOptions(ProcessTimeoutMs: MediaDecodeToolOptions.MaximumProcessTimeoutMs + 1).Validate(),
            "Visual tool timeouts above the product limit must be rejected.");
    RequireThrows<ArgumentException>(
            () => new MediaDecodeToolOptions(MaxEmbeddedPreviewBytes: MediaDecodeToolOptions.MaximumEmbeddedPreviewBytes + 1).Validate(),
            "Embedded RAW preview limits above the product bound must be rejected.");
  }

  private static void CleanupFailureIsObservable()
  {
    var root = CreateTempRoot("minnex-cleanup-observable");
    var source = Path.Combine(root, "legacy.mng");
    File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
    var workspaceRoot = Directory.CreateDirectory(Path.Combine(root, "workspaces")).FullName;
    try
    {
      var adapter = new ProductionMediaDecodeAdapter(
              options: new MediaDecodeToolOptions(WorkspaceRoot: workspaceRoot),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("magick", StringComparison.Ordinal)),
              processRunner: new RecordingToolRunner(createRenderedOutput: true),
              workspaceCleaner: _ => false);

      var failure = RequireThrows<PerceptualDecodeException>(
              () => adapter.Decode(new MediaDecodeRequest(source, "mng"), decoded => decoded.Success, CancellationToken.None),
              "A cleanup failure must fail the decode after the consumer ran.");
      Require(failure.Message.Contains("could not be removed", StringComparison.Ordinal), "A stranded decoded artifact must be reported explicitly.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void CancellationRemainsAuthoritativeWhenCleanupFails()
  {
    var root = CreateTempRoot("minnex-cancel-cleanup");
    var source = Path.Combine(root, "cancelled.mng");
    File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
    var workspaceRoot = Directory.CreateDirectory(Path.Combine(root, "workspaces")).FullName;
    try
    {
      var adapter = new ProductionMediaDecodeAdapter(
              options: new MediaDecodeToolOptions(WorkspaceRoot: workspaceRoot),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("magick", StringComparison.Ordinal)),
              processRunner: new CancelledToolRunner(),
              workspaceCleaner: _ => false);

      var cancellation = RequireThrows<OperationCanceledException>(
              () => adapter.Decode(new MediaDecodeRequest(source, "mng"), CancellationToken.None).Dispose(),
              "A workspace cleanup failure must not replace an active cancellation.");
      Require(cancellation.Data.Contains("minnex.workspace_cleanup_failure"), "Cancellation must retain explicit secondary cleanup-failure evidence.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void CancelledAndTimedOutToolsLeaveNoDecodedArtifacts()
  {
    var helperPath = TestHelperPath();
    Require(File.Exists(helperPath), $"Visual tool lifecycle helper must exist at '{helperPath}'.");
    var root = CreateTempRoot("minnex-tool-lifecycle");
    var workspaceRoot = Directory.CreateDirectory(Path.Combine(root, "workspaces")).FullName;
    var source = Path.Combine(root, "lifecycle.avi");
    File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
    try
    {
      var cancellationAdapter = new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(FfmpegPath: helperPath, ProcessTimeoutMs: 10_000, WorkspaceRoot: workspaceRoot));
      using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
      var elapsed = Stopwatch.StartNew();
      RequireThrows<OperationCanceledException>(
              () => cancellationAdapter.Decode(new MediaDecodeRequest(source, "avi"), cancellation.Token).Dispose(),
              "Cancellation must terminate an active visual tool process.");
      Require(elapsed.Elapsed < TestWait.Limit, "Cancellation must not wait for the normal external-tool timeout.");
      RequireNoWorkspaces(workspaceRoot, "Cancelled visual tools must not strand decoded media in temporary storage.");

      var timeoutAdapter = new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(FfmpegPath: helperPath, ProcessTimeoutMs: 200, WorkspaceRoot: workspaceRoot));
      using (var timedOut = timeoutAdapter.Decode(new MediaDecodeRequest(source, "avi"), CancellationToken.None))
      {
        Require(!timedOut.Success && timedOut.WarningType == "decode_timeout", "A timed-out video decoder must fail with a timeout warning.");
      }

      RequireNoWorkspaces(workspaceRoot, "Timed-out visual tools must not strand decoded media in temporary storage.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void ToolSlotGateIsAcquiredOncePerProcessSpawn(string repoRoot)
  {
    var video = Path.Combine(Path.GetTempPath(), $"minnex-tool-gate-{Guid.NewGuid():N}.avi");
    var capture = Path.Combine(Path.GetTempPath(), $"minnex-tool-gate-{Guid.NewGuid():N}.cr2");
    File.WriteAllBytes(video, new byte[] { 1, 2, 3, 4 });
    var gate = new CountingToolGate();
    using var cancellation = new CancellationTokenSource();
    try
    {
      // One ffmpeg keyframe spawn: the helper hangs until the decode is cancelled.
      using (var videoCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
      {
        var videoAdapter = new ProductionMediaDecodeAdapter(
                new MediaDecodeToolOptions(FfmpegPath: TestHelperPath(), ProcessTimeoutMs: 10_000),
                acquireToolSlot: gate.Acquire);
        RequireThrows<OperationCanceledException>(
                () => videoAdapter.Decode(new MediaDecodeRequest(video, "avi"), videoCancellation.Token),
                "Cancelling a keyframe extraction must stop the decode.");
      }

      Require(gate.Acquisitions == 1, $"A keyframe extraction must acquire one tool slot; got {gate.Acquisitions}.");

      // One exiftool preview capture spawn and, for a preview below the tier size, one listing of the embedded JPEGs.
      File.WriteAllBytes(capture, new byte[] { 1, 2, 3, 4 });
      using (var preview = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(ExiftoolPath: "test-exiftool"),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("test-exiftool", StringComparison.Ordinal)),
              new RecordingToolRunner(capturedBytes: new byte[] { 1, 2, 3, 4 }),
              acquireToolSlot: gate.Acquire)
              .Decode(new MediaDecodeRequest(capture, "cr2"), cancellation.Token))
      {
        Require(preview.Success && preview.DecodePath == FingerprintDecodePath.RawPreview, $"The embedded preview must decode: {preview.Message}");
      }

      Require(gate.Acquisitions == 3, $"The preview capture and the listing must each acquire one tool slot; got {gate.Acquisitions}.");

      // One ImageMagick proxy spawn for a full RAW decode.
      var raw = CorpusPath(repoRoot, "extended-formats", "photos/raw_pixls_us/Canon/EOS 40D/_MG_0154.CR2");
      using (var developed = new ProductionMediaDecodeAdapter(acquireToolSlot: gate.Acquire)
              .Decode(new MediaDecodeRequest(raw, "cr2", new MediaDecodeSettings(RawPreferEmbeddedPreview: false)), cancellation.Token))
      {
        Require(developed.Success && developed.DecodePath == FingerprintDecodePath.RawFull, $"A full RAW decode must render its proxy: {developed.Message}");
      }

      Require(gate.Acquisitions == 4, $"A full RAW decode must acquire one tool slot for its ImageMagick proxy; got {gate.Acquisitions}.");
      Require(gate.Releases == gate.Acquisitions && gate.MaximumHeld == 1, $"Every tool slot must be released before the next spawn; released {gate.Releases}, most held {gate.MaximumHeld}.");
      Require(gate.Tokens.All(token => token.CanBeCanceled), "Each tool slot must be acquired with the decode's cancellation token.");
    }
    finally
    {
      File.Delete(video);
      File.Delete(capture);
    }
  }

  /// <summary>Reads the still the way the thumbnail stage takes its hash view.</summary>
  private static bool ReadHashView(string stillPath)
  {
    using var still = LibvipsRuntime.Open(stillPath, access: Enums.Access.Random, failOn: Enums.FailOn.Error, revalidate: true);
    var pixels = PerceptualPixels.From(still, CancellationToken.None);
    return pixels.DhashPixels.Length == PerceptualHash.DhashWidth * PerceptualHash.DhashHeight
            && pixels.PhashPixels.Length == PerceptualHash.PhashSize * PerceptualHash.PhashSize;
  }

  private static string CorpusPath(string repoRoot, string profile, string relativePath)
  {
    TestResources.RequireCorpus(repoRoot, profile);
    var path = Path.Combine(repoRoot, "testdata", "corpora", profile, relativePath.Replace('/', Path.DirectorySeparatorChar));
    Require(File.Exists(path), $"Decode fixture must be materialized: {relativePath}.");
    return path;
  }

  private static string TestHelperPath() =>
          Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Minnex.Photos.Sidecar.Tests.exe" : "Minnex.Photos.Sidecar.Tests");

  private static string CreateTempRoot(string prefix) =>
          Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}")).FullName;

  private static MetadataToolLocator VersionLocator(Func<string, bool> fileExists) =>
          new(
                  new VersionProcessLauncher(),
                  getEnvironmentVariable: _ => string.Empty,
                  fileExists,
                  isWindows: false,
                  bundledToolsRoot: "/minnex-tools");

  /// <summary>The adapter under test writes its workspaces into its own root, so other decoders on the machine do not count.</summary>
  private static void RequireNoWorkspaces(string workspaceRoot, string message)
  {
    var remaining = Directory.EnumerateFileSystemEntries(workspaceRoot).ToArray();
    Require(remaining.Length == 0, $"{message} Remaining: {string.Join(", ", remaining)}");
  }

  private static TException RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class CountingToolGate
  {
    private int held;

    public int Acquisitions { get; private set; }

    public int Releases { get; private set; }

    public int MaximumHeld { get; private set; }

    public List<CancellationToken> Tokens { get; } = new();

    public IDisposable Acquire(CancellationToken cancellationToken)
    {
      Acquisitions++;
      Tokens.Add(cancellationToken);
      MaximumHeld = Math.Max(MaximumHeld, ++held);
      return new Slot(this);
    }

    private sealed class Slot(CountingToolGate gate) : IDisposable
    {
      private bool released;

      public void Dispose()
      {
        if (!released)
        {
          released = true;
          gate.held--;
          gate.Releases++;
        }
      }
    }
  }

  /// <summary>
  /// A camera can mark a small or letterboxed JPEG as the RAW preview and keep a full-size one as
  /// JpgFromRaw. The tier and hash decode takes the largest embedded JPEG when the preview is below
  /// the largest tier, and decodes the RAW in full only when it holds no JPEG. A display decode
  /// takes the largest embedded JPEG when the preview is below the display size, and decodes the
  /// full RAW when no embedded JPEG reaches it, with the JPEG as its fallback. An Apple ProRAW DNG
  /// keeps its embedded JPEG.
  /// </summary>
  private static void DisplayDecodeOfARawTakesItsLargestEmbeddedJpeg(string repoRoot)
  {
    var root = CreateTempRoot("minnex-raw-display");
    try
    {
      var source = Path.Combine(root, "camera.nef");
      File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
      var runner = new EmbeddedJpegToolRunner(previewLongEdge: 640, fullLongEdge: 3000);
      var adapter = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(ExiftoolPath: "test-exiftool"),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("test-exiftool", StringComparison.Ordinal)),
              runner);
      (FingerprintDecodePath Path, int? Width) DecodeWith(MediaDecodeSettings settings) => adapter.Decode(
              new MediaDecodeRequest(source, "nef", settings, FallbackWidth: 3008, FallbackHeight: 2000),
              decoded => (decoded.DecodePath, decoded.Width),
              CancellationToken.None);

      Require(DecodeWith(MediaDecodeSettings.CreateDefault()) == (FingerprintDecodePath.RawPreview, 3000) && runner.Listings == 1, "The tier and hash decode must take the full-size embedded JPEG over a 640 px preview.");
      var display = new MediaDecodeSettings(RawPreviewMinimumLongEdge: 2048);
      Require(DecodeWith(display) == (FingerprintDecodePath.RawPreview, 3000) && runner.Listings == 2, "A display decode must take the full-size embedded JPEG over a 640 px preview.");

      runner.PreviewLongEdge = 2400;
      Require(DecodeWith(display) == (FingerprintDecodePath.RawPreview, 2400) && runner.Listings == 2, "A preview at the display size must be used without listing the embedded images.");
      Require(DecodeWith(MediaDecodeSettings.CreateDefault()) == (FingerprintDecodePath.RawPreview, 2400) && runner.Listings == 2, "A preview at the tier size must be used without listing the embedded images.");

      // Without a preview, a small embedded JPEG gives way to the full RAW decode, which reaches the display size.
      var withoutPreview = new EmbeddedJpegToolRunner(previewLongEdge: 0, fullLongEdge: 640);
      var rawFull = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(ExiftoolPath: "test-exiftool", MagickPath: "test-magick"),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("test-exiftool", StringComparison.Ordinal) || path.EndsWith("test-magick", StringComparison.Ordinal)),
              withoutPreview);
      var fallback = rawFull.Decode(
              new MediaDecodeRequest(source, "nef", display, FallbackWidth: 3008, FallbackHeight: 2000),
              decoded => decoded.DecodePath,
              CancellationToken.None);
      Require(fallback == FingerprintDecodePath.RawFull && withoutPreview.Listings == 1 && withoutPreview.Renders == 1, $"A RAW without a preview whose embedded JPEG is below the display size must be decoded in full; got {fallback}.");
      var tiersWithoutPreview = rawFull.Decode(
              new MediaDecodeRequest(source, "nef", FallbackWidth: 3008, FallbackHeight: 2000),
              decoded => (decoded.DecodePath, decoded.Width),
              CancellationToken.None);
      Require(tiersWithoutPreview == (FingerprintDecodePath.RawPreview, 640) && withoutPreview.Renders == 1, $"The tiers of a RAW without a preview must come from its embedded JPEG, not from a full RAW decode; got {tiersWithoutPreview}.");

      // A preview and a JpgFromRaw that are both below the display size give way to the full RAW decode.
      var smallJpegs = new EmbeddedJpegToolRunner(previewLongEdge: 570, fullLongEdge: 1000);
      var smallAdapter = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(ExiftoolPath: "test-exiftool", MagickPath: "test-magick"),
              formatCatalog: null,
              locator: VersionLocator(path => path.EndsWith("test-exiftool", StringComparison.Ordinal) || path.EndsWith("test-magick", StringComparison.Ordinal)),
              smallJpegs);
      (FingerprintDecodePath Path, int? Width, string? WarningType) DecodeSmall(string file, MediaDecodeSettings settings) => smallAdapter.Decode(
              new MediaDecodeRequest(Path.Combine(root, file), MediaFormatCatalog.NormalizeExtension(file), settings, FallbackWidth: 2496, FallbackHeight: 1648),
              decoded => (decoded.DecodePath, decoded.Width, decoded.WarningType),
              CancellationToken.None);
      File.WriteAllBytes(Path.Combine(root, "d2h.nef"), new byte[] { 1, 2, 3, 4 });
      File.WriteAllBytes(Path.Combine(root, "iphone.dng"), new byte[] { 1, 2, 3, 4 });
      Require(DecodeSmall("d2h.nef", MediaDecodeSettings.CreateDefault()) == (FingerprintDecodePath.RawPreview, 1000, null) && smallJpegs.Renders == 0, "The tier and hash decode must take the largest embedded JPEG and not decode the RAW in full.");
      var developed = DecodeSmall("d2h.nef", display);
      Require(developed == (FingerprintDecodePath.RawFull, 2048, "decode_fallback") && smallJpegs.Renders == 1, $"A display decode must decode the RAW in full when every embedded JPEG is small; got {developed}.");

      smallJpegs.RenderFails = true;
      var kept = DecodeSmall("d2h.nef", display);
      Require(kept == (FingerprintDecodePath.RawPreview, 1000, "decode_fallback") && smallJpegs.Renders == 2, $"A failed full RAW decode must fall back to the largest embedded JPEG; got {kept}.");

      smallJpegs.RenderFails = false;
      smallJpegs.Make = "Apple";
      var proRaw = DecodeSmall("iphone.dng", display);
      Require(proRaw == (FingerprintDecodePath.RawPreview, 1000, null) && smallJpegs.Renders == 2, $"An Apple ProRAW DNG must show its embedded JPEG, never its raw data; got {proRaw}.");

      var pef = CorpusPath(repoRoot, "extended-formats", "photos/raw_pixls_us/Pentax/K10D/_IGP7284.PEF");
      var production = new ProductionMediaDecodeAdapter();
      var corpus = production.Decode(
              new MediaDecodeRequest(pef, "pef", display),
              decoded => Math.Max(decoded.Width ?? 0, decoded.Height ?? 0),
              CancellationToken.None);
      Require(corpus > 2048, $"The display decode of the corpus PEF must use its full-size embedded JPEG, not the 640 px preview; got {corpus} px.");

      // The corpus PEF's preview is 640x480 with black bars above and below a 3:2 picture. Its
      // tiers come from the 3:2 JpgFromRaw, whose top rows show the picture.
      production.Decode(new MediaDecodeRequest(pef, "pef", FallbackWidth: 3936, FallbackHeight: 2624), decoded =>
      {
        using var still = Image.NewFromFile(decoded.StillImagePath!, access: Enums.Access.Random);
        var aspect = still.Width / (double)still.Height;
        using var top = still.Crop(0, 0, still.Width, still.Height / 20);
        Require(decoded.DecodePath == FingerprintDecodePath.RawPreview && Math.Abs(aspect - 1.5) < 0.01 && top.Avg() > 20, $"The tier decode of the corpus PEF must be the 3:2 picture without black bars; got {decoded.DecodePath} {still.Width}x{still.Height}, top rows {top.Avg():0.0}.");
        return 0;
      }, CancellationToken.None);

      // The corpus RW2 has no preview, only a JpgFromRaw; its tiers come from that JPEG.
      var rw2 = CorpusPath(repoRoot, "extended-formats", "photos/raw_pixls_us/Panasonic/DMC-LX7/P1020372.RW2");
      var rw2Tier = production.Decode(new MediaDecodeRequest(rw2, "rw2"), decoded => (decoded.DecodePath, decoded.WarningType, LongEdge: Math.Max(decoded.Width ?? 0, decoded.Height ?? 0)), CancellationToken.None);
      Require(rw2Tier.DecodePath == FingerprintDecodePath.RawPreview && rw2Tier.WarningType is null && rw2Tier.LongEdge >= 1024, $"The tier decode of the corpus RW2 must use its JpgFromRaw; got {rw2Tier}.");

      // The corpus D2H NEF holds only a 570 px preview. Its display still is the full RAW at 2048 px,
      // and it shows the same picture as the preview.
      var nef = CorpusPath(repoRoot, "extended-formats", "photos/raw_pixls_us/Nikon/D2H/D2H_3957.NEF");
      var previewStill = Path.Combine(root, "d2h-preview.jpg");
      production.Decode(new MediaDecodeRequest(nef, "nef", FallbackWidth: 2496, FallbackHeight: 1648), decoded =>
      {
        Require(decoded.DecodePath == FingerprintDecodePath.RawPreview, $"The tier decode of the D2H NEF must keep its preview; got {decoded.DecodePath}.");
        File.Copy(decoded.StillImagePath!, previewStill);
        return 0;
      }, CancellationToken.None);
      production.Decode(new MediaDecodeRequest(nef, "nef", display, FallbackWidth: 2496, FallbackHeight: 1648), decoded =>
      {
        Require(decoded.DecodePath == FingerprintDecodePath.RawFull && Math.Max(decoded.Width ?? 0, decoded.Height ?? 0) == 2048, $"The display decode of the D2H NEF must be the full RAW at 2048 px; got {decoded.DecodePath} {decoded.Width}x{decoded.Height}.");
        var (difference, brightness) = CompareSmall(decoded.StillImagePath!, previewStill);
        Console.WriteLine($"D2H full RAW against preview: mean difference {difference:0.0}, brightness ratio {brightness:0.00}.");
        Require(difference < 24 && brightness > 0.6, $"The full RAW must show the preview's picture; mean difference {difference:0.0}, brightness ratio {brightness:0.00}.");
        return 0;
      }, CancellationToken.None);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// The mean absolute difference of two stills scaled to 64x64 px, on a 0-255 scale, and the mean
  /// brightness of the first against the second.
  /// </summary>
  private static (double Difference, double Brightness) CompareSmall(string first, string second)
  {
    // Both averages read the pixels, so the sequentially loaded thumbnails are kept in memory.
    using var aThumbnail = Image.Thumbnail(first, 64, height: 64, size: Enums.Size.Force);
    using var bThumbnail = Image.Thumbnail(second, 64, height: 64, size: Enums.Size.Force);
    using var a = aThumbnail.CopyMemory();
    using var b = bThumbnail.CopyMemory();
    using var aPixels = a.Colourspace(Enums.Interpretation.Srgb).Cast(Enums.BandFormat.Float);
    using var bPixels = b.Colourspace(Enums.Interpretation.Srgb).Cast(Enums.BandFormat.Float);
    using var delta = aPixels - bPixels;
    using var absolute = delta.Abs();
    return (absolute.Avg(), aPixels.Avg() / Math.Max(1, bPixels.Avg()));
  }

  /// <summary>
  /// Stands in for exiftool on a RAW file with a preview (none when its long edge is 0) and a larger
  /// JpgFromRaw, and for ImageMagick's full RAW decode.
  /// </summary>
  private sealed class EmbeddedJpegToolRunner(int previewLongEdge, int fullLongEdge) : IPerceptualToolProcessRunner
  {
    public int PreviewLongEdge { get; set; } = previewLongEdge;

    public int Listings { get; private set; }

    public int Renders { get; private set; }

    public bool RenderFails { get; set; }

    public string Make { get; set; } = "NIKON CORPORATION";

    public (bool Success, string? Error) Run(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
      Renders++;
      if (RenderFails)
      {
        return (false, "Nonstandard tile length.");
      }

      using var proxy = Image.Black(2048, 1362, bands: 3);
      proxy.Pngsave(arguments[^1]);
      return (true, null);
    }

    public bool CaptureBinary(string executable, IReadOnlyList<string> arguments, string outputPath, long maximumBytes, CancellationToken cancellationToken, string? standardInput = null)
    {
      if (arguments.Contains("-S"))
      {
        Listings++;
        File.WriteAllLines(outputPath, new[]
        {
          $"Make: {Make}",
          "JpgFromRaw: (Binary data 3811203 bytes, use -b option to extract)",
          "PreviewImage: (Binary data 48210 bytes, use -b option to extract)",
        });
        return true;
      }

      var longEdge = arguments.Contains("-JpgFromRaw") ? fullLongEdge : PreviewLongEdge;
      if (longEdge == 0)
      {
        return false;
      }

      using var still = Image.Black(longEdge, longEdge * 2 / 3, bands: 3);
      still.Jpegsave(outputPath);
      return true;
    }
  }

  private sealed class HangingToolRunner : IPerceptualToolProcessRunner
  {
    public int RunCount { get; private set; }

    public (bool Success, string? Error) Run(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
      RunCount++;
      cancellationToken.WaitHandle.WaitOne();
      cancellationToken.ThrowIfCancellationRequested();
      return (false, "unreachable");
    }

    public bool CaptureBinary(string executable, IReadOnlyList<string> arguments, string outputPath, long maximumBytes, CancellationToken cancellationToken, string? standardInput = null) => false;
  }

  private sealed class CancelledToolRunner : IPerceptualToolProcessRunner
  {
    public (bool Success, string? Error) Run(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            throw new OperationCanceledException("Simulated active decode cancellation.", cancellationToken);

    public bool CaptureBinary(
            string executable,
            IReadOnlyList<string> arguments,
            string outputPath,
            long maximumBytes,
            CancellationToken cancellationToken, string? standardInput = null) => false;
  }

  private sealed class RecordingToolRunner : IPerceptualToolProcessRunner
  {
    private readonly byte[] capturedBytes;
    private readonly bool createRenderedOutput;

    public RecordingToolRunner(byte[]? capturedBytes = null, bool createRenderedOutput = false)
    {
      this.capturedBytes = capturedBytes ?? Array.Empty<byte>();
      this.createRenderedOutput = createRenderedOutput;
    }

    public List<(string Executable, IReadOnlyList<string> Arguments)> Calls { get; } = new();

    public int CaptureCount { get; private set; }

    public (bool Success, string? Error) Run(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      Calls.Add((executable, arguments.ToArray()));
      if (createRenderedOutput)
      {
        File.WriteAllBytes(arguments[^1], new byte[] { 137, 80, 78, 71 });
      }

      return (true, null);
    }

    public bool CaptureBinary(
            string executable,
            IReadOnlyList<string> arguments,
            string outputPath,
            long maximumBytes,
            CancellationToken cancellationToken, string? standardInput = null)
    {
      cancellationToken.ThrowIfCancellationRequested();
      CaptureCount++;
      File.WriteAllBytes(outputPath, capturedBytes);
      return capturedBytes.Length > 0;
    }
  }

  private sealed class VersionProcessLauncher : IExternalProcessLauncher
  {
    public List<string> Launched { get; } = new();

    public IExternalToolProcess Launch(ExternalToolProcessStartInfo startInfo)
    {
      Launched.Add(startInfo.ExecutablePath);
      return new VersionProcess();
    }
  }

  private sealed class VersionProcess : IExternalToolProcess
  {
    private bool outputRead;

    public bool HasExited => true;

    public int ExitCode => 0;

    public void WriteInputLine(string line)
    {
    }

    public string? ReadOutputLine(TimeSpan timeout, out bool endOfOutput)
    {
      endOfOutput = outputRead;
      if (outputRead)
      {
        return null;
      }

      outputRead = true;
      return "ImageMagick 6.9 test";
    }

    public bool WaitForExit(TimeSpan timeout) => true;

    public void Kill()
    {
    }

    public string DrainStandardError() => string.Empty;

    public void Dispose()
    {
    }
  }
}
