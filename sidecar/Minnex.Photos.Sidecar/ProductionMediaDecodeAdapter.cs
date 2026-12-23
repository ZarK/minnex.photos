using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The still, HEIF, RAW, long-tail and video decode cascade of the thumbnail stage, which takes
/// its tiers and the perceptual hash from the decoded still. Fixture substitution is a separate
/// test-host adapter.
/// </summary>
public sealed partial class ProductionMediaDecodeAdapter : IMediaDecodeAdapter
{
  internal const string WorkspacePrefix = "minnex-perceptual-";
  private readonly MediaDecodeToolOptions options;
  private readonly MediaFormatCatalog formatCatalog;
  private readonly MetadataToolLocator locator;
  private readonly IPerceptualToolProcessRunner processRunner;
  private readonly Func<CancellationToken, IDisposable>? acquireToolSlot;
  private readonly Func<string, bool> workspaceCleaner;

  // Each tool is probed once, on the first decode that needs it, so a missing or hanging tool
  // delays only the items that use it.
  private readonly Lazy<string?> imagePrep;
  private readonly Lazy<string?> dcrawEmu;
  private readonly Lazy<string?> exiftool;
  private readonly Lazy<string?> ffmpeg;
  private readonly Lazy<string?> ffprobe;

  /// <param name="acquireToolSlot">
  /// Optional gate around each external tool process (ImageMagick, ffmpeg and
  /// the exiftool preview capture). It is called with the
  /// decode's cancellation token just before a process starts, and the returned
  /// slot is disposed when that process has finished; a video keyframe decode
  /// holds one slot for its keyframe and first-frame runs. Slots never nest.
  /// </param>
  public ProductionMediaDecodeAdapter(
          MediaDecodeToolOptions? options = null,
          MediaFormatCatalog? formatCatalog = null,
          MetadataToolLocator? locator = null,
          Func<CancellationToken, IDisposable>? acquireToolSlot = null)
          : this(options, formatCatalog, locator, processRunner: null, acquireToolSlot: acquireToolSlot)
  {
  }

  internal ProductionMediaDecodeAdapter(
          MediaDecodeToolOptions? options,
          MediaFormatCatalog? formatCatalog,
          MetadataToolLocator? locator,
          IPerceptualToolProcessRunner? processRunner,
          Func<string, bool>? workspaceCleaner = null,
          Func<CancellationToken, IDisposable>? acquireToolSlot = null)
  {
    LibvipsRuntime.EnsureConfigured();
    this.options = (options ?? MediaDecodeToolOptions.FromEnvironment(Environment.GetEnvironmentVariable)).Validate();
    this.formatCatalog = formatCatalog ?? MediaFormatCatalog.CreateDefault();
    this.locator = locator ?? new MetadataToolLocator(new DefaultExternalProcessLauncher());
    this.processRunner = processRunner ?? new PerceptualToolProcessRunner(this.options.ProcessTimeoutMs);
    this.acquireToolSlot = acquireToolSlot;
    this.workspaceCleaner = workspaceCleaner ?? TryDeleteWorkspace;
    imagePrep = new Lazy<string?>(ResolveImagePrep);
    dcrawEmu = new Lazy<string?>(ResolveDcrawEmu);
    exiftool = new Lazy<string?>(() => Resolve("exiftool", this.options.ExiftoolPath, "-ver"));
    ffmpeg = new Lazy<string?>(() => Resolve("ffmpeg", this.options.FfmpegPath, "-version"));
    ffprobe = new Lazy<string?>(ResolveFfprobe);
  }

  public MediaDecodeResult Decode(MediaDecodeRequest request, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(request);
    cancellationToken.ThrowIfCancellationRequested();
    if (string.IsNullOrWhiteSpace(request.SourcePath))
    {
      return MediaDecodeResult.Failed("Media decode path must be non-empty.");
    }

    var settings = request.Settings ?? MediaDecodeSettings.CreateDefault();
    var classification = formatCatalog.Classify(request.FileFormat);
    if (classification is null || classification.Entry.Kind == MediaFormatKind.Sidecar)
    {
      return MediaDecodeResult.Failed(
              $"No visual decoder is registered for '{request.FileFormat}'.",
              "unsupported_visual_format");
    }

    if (!File.Exists(request.SourcePath))
    {
      return MediaDecodeResult.Failed(
              $"Source file '{request.SourcePath}' disappeared before decode.",
              "decode_failure");
    }

    return Guard(request, () => DecodeSource(request, classification, settings, cancellationToken));
  }

  /// <summary>
  /// Decodes and hands the result to <paramref name="consume"/>. When the
  /// consumer cannot read a HEIF still decoded by ffmpeg, an embedded RAW preview or a
  /// libvips still of a format the viewer does not show natively (a libvips or
  /// decode failure), the source is decoded again through the existing fallback
  /// and consumed once more; that result records the fallback decode path and a
  /// decode_fallback warning.
  /// </summary>
  public T Decode<T>(MediaDecodeRequest request, Func<MediaDecodeResult, T> consume, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(consume);
    Exception consumerFailure;
    FingerprintDecodePath primaryPath;
    using (var primary = Decode(request, cancellationToken))
    {
      primaryPath = primary.DecodePath;
      if (!primary.Success || !HasStillFallback(primaryPath))
      {
        return consume(primary);
      }

      try
      {
        return consume(primary);
      }
      catch (Exception ex) when (IsStillDecodeFailure(ex) && !IsHevcGridStill(primaryPath, request.SourcePath))
      {
        consumerFailure = ex;
      }
    }

    cancellationToken.ThrowIfCancellationRequested();
    var settings = request.Settings ?? MediaDecodeSettings.CreateDefault();
    using var fallback = Guard(request, () => primaryPath switch
    {
      FingerprintDecodePath.FfmpegHeif => WithWorkspace(tempRoot => DecodeHeifFallback(request.SourcePath, tempRoot, consumerFailure.Message, request, cancellationToken)),
      FingerprintDecodePath.RawPreview => WithWorkspace(tempRoot => DecodeRaw(request.SourcePath, tempRoot, settings, request, cancellationToken, previewUnusable: true)),
      _ => WithWorkspace(tempRoot => DecodeLongTail(request.SourcePath, tempRoot, request, cancellationToken, consumerFailure)),
    });
    return consume(fallback);
  }

  /// <summary>
  /// The primary stills that are decoded again when the consumer cannot read them. Some libvips
  /// loaders are partial (TIFF, HEIF and SVG features), and ImageMagick reads these formats too.
  /// When libvips reads the still, the fallback costs nothing.
  /// </summary>
  private static bool HasStillFallback(FingerprintDecodePath primaryPath) => primaryPath
          is FingerprintDecodePath.FfmpegHeif
          or FingerprintDecodePath.RawPreview
          or FingerprintDecodePath.LibvipsStill;

  /// <summary>
  /// A libvips or decode failure to open a still or to take its hash view. Only such a failure
  /// sends a primary still to its fallback decoder.
  /// </summary>
  internal static bool IsStillDecodeFailure(Exception exception) =>
          exception is VipsException or PerceptualDecodeException
          || exception.InnerException is VipsException or PerceptualDecodeException;

  /// <summary>
  /// An ffmpeg still of an HEVC tile grid. ImageMagick assembles such grids into scrambled
  /// mosaics, so an unreadable one fails instead of falling back to it.
  /// </summary>
  private static bool IsHevcGridStill(FingerprintDecodePath primaryPath, string sourcePath) =>
          primaryPath == FingerprintDecodePath.FfmpegHeif && HeifContainer.Read(sourcePath)?.PrimaryIsGrid == true;

  private static MediaDecodeResult Guard(MediaDecodeRequest request, Func<MediaDecodeResult> decode)
  {
    try
    {
      return decode();
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (PerceptualDecodeException ex)
    {
      return MediaDecodeResult.Failed($"Decode failed for '{request.SourcePath}': {ex.Message}", ex.WarningType);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
    {
      return MediaDecodeResult.Failed(
              $"Decode failed for '{request.SourcePath}': {ex.Message}",
              ClassifyDecodeWarning(ex.Message));
    }
  }

  private MediaDecodeResult DecodeSource(
          MediaDecodeRequest request,
          MediaFormatClassification classification,
          MediaDecodeSettings settings,
          CancellationToken cancellationToken)
  {
    var format = MediaFormatCatalog.NormalizeExtension(request.FileFormat);
    if (classification.Entry.Kind == MediaFormatKind.Video)
    {
      return WithWorkspace(tempRoot => DecodeVideo(request.SourcePath, tempRoot, settings, request, cancellationToken));
    }

    if (format == "nar")
    {
      return WithWorkspace(tempRoot => DecodeNar(request.SourcePath, tempRoot, request, cancellationToken));
    }

    if (format == "ora")
    {
      return WithWorkspace(tempRoot => DecodeOra(request.SourcePath, tempRoot, request, cancellationToken));
    }

    if (format == "eip")
    {
      return WithWorkspace(tempRoot => DecodeEip(request.SourcePath, tempRoot, settings, request, cancellationToken));
    }

    if (format == "ari")
    {
      return WithWorkspace(tempRoot => DecodeAri(request.SourcePath, tempRoot, request, cancellationToken));
    }

    if (classification.Entry.Family == "images_raw")
    {
      return WithWorkspace(tempRoot => DecodeRaw(request.SourcePath, tempRoot, settings, request, cancellationToken));
    }

    // The brands of a HEIF-family file name its codec, whatever its extension says. ffmpeg decodes
    // HEVC stills (HEIC); libvips reads AV1 stills (AVIF) through libheif; ImageMagick reads the
    // other codecs and layouts. Each applies the container's rotation and mirror transforms.
    if (MediaDecodeFamilies.IsHeif(format))
    {
      var container = HeifContainer.Read(request.SourcePath);
      var codec = container?.Codec ?? (format == "avif" ? HeifCodec.Av1 : HeifCodec.Hevc);
      return codec switch
      {
        HeifCodec.Av1 => Still(
                request.SourcePath,
                FingerprintDecodePath.LibvipsStill,
                PerceptualInputArtifactClass.SourceDecode,
                request,
                orientationApplied: true),
        HeifCodec.Hevc => WithWorkspace(tempRoot => DecodeHeif(request.SourcePath, tempRoot, container, request, cancellationToken)),
        _ => WithWorkspace(tempRoot => DecodeLongTail(request.SourcePath, tempRoot, request, cancellationToken)),
      };
    }

    if (MediaDecodeFamilies.IsFfmpegStill(format))
    {
      return WithWorkspace(tempRoot => DecodeFfmpegStill(request.SourcePath, format, tempRoot, request, cancellationToken));
    }

    if (MediaDecodeFamilies.IsFastStill(format))
    {
      return Still(
              request.SourcePath,
              FingerprintDecodePath.LibvipsStill,
              PerceptualInputArtifactClass.SourceDecode,
              request);
    }

    return WithWorkspace(tempRoot => DecodeLongTail(request.SourcePath, tempRoot, request, cancellationToken));
  }

  private MediaDecodeResult DecodeNar(
          string sourcePath,
          string tempRoot,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var extractedPath = Path.Combine(tempRoot, "primary.jpg");
    if (!NarArchive.TryExtractPrimaryStillToFile(sourcePath, extractedPath, out var error))
    {
      throw new PerceptualDecodeException(
              $"Could not open .nar archive '{sourcePath}': {error}",
              warningType: "decode_failure");
    }

    return Still(
            extractedPath,
            FingerprintDecodePath.LibvipsStill,
            PerceptualInputArtifactClass.SourceDecode,
            request,
            decoderTool: "ora-native");
  }

  private MediaDecodeResult DecodeOra(
          string sourcePath,
          string tempRoot,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var extractedPath = Path.Combine(tempRoot, "mergedimage.png");
    if (!OraArchive.TryExtractMergedPngToFile(sourcePath, extractedPath, out _, out var error))
    {
      throw new PerceptualDecodeException(
              $"Could not open .ora archive '{sourcePath}': {error}",
              warningType: "decode_failure");
    }

    return Still(
            extractedPath,
            FingerprintDecodePath.LibvipsStill,
            PerceptualInputArtifactClass.SourceDecode,
            request,
            decoderTool: "ora-native");
  }

  private MediaDecodeResult DecodeEip(
          string sourcePath,
          string tempRoot,
          MediaDecodeSettings settings,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var extractDir = Path.Combine(tempRoot, "eip-inner");
    if (!EipArchive.TryExtractPrimaryRawToDirectory(sourcePath, extractDir, out var innerRawPath, out var innerFormat, out var error)
        || innerRawPath is null
        || innerFormat is null)
    {
      throw new PerceptualDecodeException(
              $"Could not open .eip archive '{sourcePath}': {error}",
              warningType: "decode_failure");
    }

    var innerRequest = request with { SourcePath = innerRawPath, FileFormat = innerFormat };
    if (string.Equals(innerFormat, "ari", StringComparison.Ordinal))
    {
      return DecodeAri(innerRawPath, tempRoot, innerRequest, cancellationToken);
    }

    return DecodeRaw(innerRawPath, tempRoot, settings, innerRequest, cancellationToken);
  }

  private MediaDecodeResult DecodeAri(
          string sourcePath,
          string tempRoot,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var elapsed = Stopwatch.StartNew();
    var outputPath = Path.Combine(tempRoot, "ari-preview.png");
    if (!AriRawDecoder.TryDecodeToPngFile(sourcePath, outputPath, options.MaxProxyDimension, out _, out var error))
    {
      throw new PerceptualDecodeException(
              $"Could not decode .ari RAW '{sourcePath}': {error}",
              warningType: "decode_failure");
    }

    elapsed.Stop();
    return MediaDecodeResult.Succeeded(
            FingerprintDecodePath.RawFull,
            PerceptualInputArtifactClass.RenderedProxy,
            outputPath,
            durationMilliseconds: elapsed.ElapsedMilliseconds,
            readDimensions: () => ReadDimensions(outputPath, request),
            orientationApplied: true,
            decoderTool: "ari-native");
  }

  private MediaDecodeResult DecodeFfmpegStill(
          string sourcePath,
          string format,
          string tempRoot,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (ffmpeg.Value is { } ffmpegPath)
    {
      var elapsed = Stopwatch.StartNew();
      var proxy = Path.Combine(tempRoot, "ffmpeg-still.png");
      var bound = options.MaxProxyDimension;
      var scale = $"scale='min({bound},iw)':'min({bound},ih)':force_original_aspect_ratio=decrease";
      var filter = string.Equals(format, "exr", StringComparison.Ordinal)
              // OpenEXR stores scene-linear RGB; apply the sRGB transfer curve via colorspace so previews
              // render identically across FFmpeg 7.1 and 8+/9+ without relying on removed -apply_trc.
              ? $"format=gbrpf32le,colorspace=iall=bt709:itrc=linear:all=bt709:trc=srgb,format=rgb24,{scale}"
              : scale;
      var arguments = new List<string>
      {
        "-hide_banner", "-loglevel", "error", "-threads", "1", "-max_alloc", "536870912",
        "-i", sourcePath,
        "-frames:v", "1",
        "-vf", filter,
        "-update", "1",
        "-compression_level", "0",
        "-y", proxy,
      };

      (bool Success, string? Error) result;
      using (AcquireToolSlot(cancellationToken))
      {
        result = processRunner.Run(ffmpegPath, arguments, cancellationToken);
      }

      if (result.Success && File.Exists(proxy) && new FileInfo(proxy).Length > 0)
      {
        elapsed.Stop();
        return MediaDecodeResult.Succeeded(
                FingerprintDecodePath.ImagePrep,
                PerceptualInputArtifactClass.RenderedProxy,
                proxy,
                durationMilliseconds: elapsed.ElapsedMilliseconds,
                readDimensions: () => ReadDimensions(proxy, request),
                orientationApplied: true,
                decoderTool: "ffmpeg");
      }

      if (ClassifyDecodeWarning(result.Error) == "decode_timeout")
      {
        throw new PerceptualDecodeException(result.Error!, warningType: "decode_timeout");
      }

      if (imagePrep.Value is null)
      {
        throw new PerceptualDecodeException(
                result.Error ?? $"ffmpeg could not decode .{format} still.",
                warningType: ClassifyDecodeWarning(result.Error));
      }
    }

    return DecodeLongTail(sourcePath, tempRoot, request, cancellationToken);
  }

  private MediaDecodeResult DecodeRaw(
          string sourcePath,
          string tempRoot,
          MediaDecodeSettings settings,
          MediaDecodeRequest request,
          CancellationToken cancellationToken,
          bool previewUnusable = false)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (!previewUnusable && settings.RawPreferEmbeddedPreview && exiftool.Value is { } exiftoolPath)
    {
      return DecodeRawEmbedded(exiftoolPath, sourcePath, tempRoot, settings.RawPreviewMinimumLongEdge, request, cancellationToken);
    }

    return DecodeRawFull(
            sourcePath,
            tempRoot,
            request,
            previewUnusable
                    ? "The embedded RAW preview was unusable; a bounded full RAW decode was used."
                    : "No embedded RAW preview was available; a bounded full RAW decode was used.",
            cancellationToken);
  }

  /// <summary>
  /// The bounded full RAW decode: uses bundled LibRaw (<c>dcraw_emu</c>) as the primary cross-OS
  /// RAW decoder and falls back to ImageMagick when <c>dcraw_emu</c> is unavailable or cannot
  /// process a file. Its proxy feeds the tiers and perceptual hash, or the display rendition.
  /// </summary>
  private MediaDecodeResult DecodeRawFull(
          string sourcePath,
          string tempRoot,
          MediaDecodeRequest request,
          string message,
          CancellationToken cancellationToken)
  {
    if (formatCatalog.DecodeGap(request.FileFormat) is { } gap)
    {
      throw new PerceptualDecodeException(gap, warningType: "unsupported_visual_format");
    }

    string? librawError = null;
    if (dcrawEmu.Value is { } dcrawPath)
    {
      if (TryRenderLibrawProxy(dcrawPath, sourcePath, tempRoot, request, cancellationToken, out var librawProxy, out var elapsedMs, out librawError)
          && librawProxy is not null)
      {
        return MediaDecodeResult.Succeeded(
                FingerprintDecodePath.RawFull,
                PerceptualInputArtifactClass.RenderedProxy,
                librawProxy,
                warningType: "decode_fallback",
                message: message,
                durationMilliseconds: elapsedMs,
                readDimensions: () => ReadDimensions(librawProxy, request),
                orientationApplied: true,
                decoderTool: "dcraw_emu");
      }

      if (ClassifyDecodeWarning(librawError) == "decode_timeout")
      {
        throw new PerceptualDecodeException(librawError!, warningType: "decode_timeout");
      }
    }

    if (imagePrep.Value is not { } magick)
    {
      throw new PerceptualDecodeException(
              librawError ?? "Required visual decode tool 'dcraw_emu' or 'ImageMagick' is unavailable.",
              warningType: librawError is null ? "decode_unavailable" : ClassifyDecodeWarning(librawError));
    }

    var elapsed = Stopwatch.StartNew();
    var proxy = Path.Combine(tempRoot, "raw-full.png");
    RenderBoundedProxy(magick, sourcePath, proxy, cancellationToken);
    elapsed.Stop();
    return MediaDecodeResult.Succeeded(
            FingerprintDecodePath.RawFull,
            PerceptualInputArtifactClass.RenderedProxy,
            proxy,
            warningType: "decode_fallback",
            message: message,
            durationMilliseconds: elapsed.ElapsedMilliseconds,
            readDimensions: () => ReadDimensions(proxy, request),
            orientationApplied: true,
            decoderTool: "imagemagick");
  }

  private bool TryRenderLibrawProxy(
          string dcrawPath,
          string sourcePath,
          string tempRoot,
          MediaDecodeRequest request,
          CancellationToken cancellationToken,
          out string? outputPath,
          out long elapsedMilliseconds,
          out string? error)
  {
    outputPath = null;
    elapsedMilliseconds = 0;
    error = null;

    var effectiveSource = sourcePath;
    if (OperatingSystem.IsWindows() && sourcePath.Any(ch => ch > 127))
    {
      var ext = MediaFormatCatalog.NormalizeExtension(request.FileFormat);
      var stagedInput = Path.Combine(tempRoot, string.IsNullOrEmpty(ext) ? "raw-input.raw" : $"raw-input.{ext}");
      File.Copy(sourcePath, stagedInput, overwrite: true);
      effectiveSource = stagedInput;
    }

    // dcraw_emu -T (without -4/-6) writes 8-bit sRGB TIFF. When metadata shows a large sensor
    // (> 2x MaxProxyDimension), pass -h (half-size Bayer quad output) to cut temp disk I/O and
    // CPU demosaic cost by 4x while still keeping > MaxProxyDimension for sharp libvips resizing.
    var knownLongEdge = Math.Max(request.FallbackWidth ?? 0, request.FallbackHeight ?? 0);
    var preferHalfSize = knownLongEdge > options.MaxProxyDimension * 2;
    var rawTiff = Path.Combine(tempRoot, "libraw-raw.tiff");
    var elapsed = Stopwatch.StartNew();
    (bool Success, string? Error) runResult;
    using (AcquireToolSlot(cancellationToken))
    {
      string[] primaryArgs = preferHalfSize
          ? ["-h", "-w", "-T", "-Z", rawTiff, effectiveSource]
          : ["-w", "-T", "-Z", rawTiff, effectiveSource];
      runResult = processRunner.Run(dcrawPath, primaryArgs, cancellationToken);
      if ((!runResult.Success || !File.Exists(rawTiff) || new FileInfo(rawTiff).Length == 0)
          && ClassifyDecodeWarning(runResult.Error) != "decode_timeout")
      {
        TryDeleteFileQuietly(rawTiff);
        // Retry without camera white-balance (-w) and without half-size (-h) so sensors
        // lacking WB metadata or Bayer half-size support still decode cleanly.
        runResult = processRunner.Run(dcrawPath, ["-T", "-Z", rawTiff, effectiveSource], cancellationToken);
      }
    }

    if (!runResult.Success || !File.Exists(rawTiff) || new FileInfo(rawTiff).Length == 0)
    {
      TryDeleteFileQuietly(rawTiff);
      error = runResult.Error ?? "LibRaw dcraw_emu did not produce output.";
      return false;
    }

    var keepRawTiff = false;
    try
    {
      using var header = LibvipsRuntime.Open(rawTiff, Enums.Access.Sequential);
      var longEdge = Math.Max(header.Width, header.Height);
      if (longEdge <= 0)
      {
        error = "LibRaw dcraw_emu produced an empty image.";
        return false;
      }

      if (longEdge > options.MaxProxyDimension)
      {
        var boundedPath = Path.Combine(tempRoot, "raw-full.png");
        using var resized = Image.Thumbnail(rawTiff, options.MaxProxyDimension, height: options.MaxProxyDimension, size: Enums.Size.Down);
        resized.Pngsave(boundedPath, compression: 0);
        outputPath = boundedPath;
      }
      else
      {
        keepRawTiff = true;
        outputPath = rawTiff;
      }

      elapsed.Stop();
      elapsedMilliseconds = elapsed.ElapsedMilliseconds;
      return true;
    }
    catch (Exception ex) when (ex is VipsException or IOException or UnauthorizedAccessException)
    {
      error = $"Could not read LibRaw dcraw_emu output: {ex.Message}";
      return false;
    }
    finally
    {
      if (!keepRawTiff)
      {
        TryDeleteFileQuietly(rawTiff);
      }
    }
  }

  private static void TryDeleteFileQuietly(string path)
  {
    try
    {
      if (File.Exists(path))
      {
        File.Delete(path);
      }
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
  }

  /// <summary>
  /// The long edge that an embedded JPEG of a RAW file needs for the tiers: the largest tier's.
  /// </summary>
  private static readonly int RawTierLongEdge = ThumbnailTiers.MaxDimension(ThumbnailTiers.Large);

  /// <summary>
  /// The decode of a RAW file from its embedded JPEGs. It wants a still of the largest tier's long
  /// edge, or of <paramref name="displayLongEdge"/> for a display rendition, and at most of the
  /// sensor's long edge. Cameras often mark a small or letterboxed JPEG as the preview and store a
  /// full-size one as JpgFromRaw or OtherImage, and some store no preview at all, so the largest
  /// embedded JPEG replaces a preview below the wanted size. The tiers and the hash use the largest
  /// embedded JPEG even when it is below that size, and decode the RAW in full only when it holds
  /// no JPEG. A display rendition decodes the RAW in full when no embedded JPEG reaches the wanted
  /// size, and uses the largest embedded JPEG when that decode fails. An Apple ProRAW DNG always
  /// shows an embedded JPEG, because its raw data decodes too dark without Apple's tone map.
  /// </summary>
  private MediaDecodeResult DecodeRawEmbedded(
          string exiftoolPath,
          string sourcePath,
          string tempRoot,
          int? displayLongEdge,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    var preview = Path.Combine(tempRoot, "raw-preview.bin");
    bool captured;
    using (AcquireToolSlot(cancellationToken))
    {
      captured = processRunner.CaptureBinary(exiftoolPath, ExiftoolArguments("-b", "-PreviewImage"), preview, options.MaxEmbeddedPreviewBytes, cancellationToken, ExiftoolSource(sourcePath));
    }

    var sourceLongEdge = Math.Max(request.FallbackWidth ?? 0, request.FallbackHeight ?? 0);
    var minimumLongEdge = displayLongEdge ?? RawTierLongEdge;
    var wanted = sourceLongEdge > 0 ? Math.Min(minimumLongEdge, sourceLongEdge) : minimumLongEdge;
    var best = captured && new FileInfo(preview).Length > 0 ? preview : null;
    var bestLongEdge = best is null ? 0 : LongEdge(best);

    // A preview that the consumer cannot read is decoded again as a full RAW.
    if (best is not null && bestLongEdge >= wanted)
    {
      return Still(best, FingerprintDecodePath.RawPreview, PerceptualInputArtifactClass.EmbeddedPreview, request);
    }

    var embedded = ListEmbeddedJpegs(exiftoolPath, sourcePath, tempRoot, cancellationToken);
    if (embedded.LargestTag is { } tag && !(tag == "PreviewImage" && best is not null))
    {
      var extracted = Path.Combine(tempRoot, "raw-embedded.jpg");
      using (AcquireToolSlot(cancellationToken))
      {
        captured = processRunner.CaptureBinary(exiftoolPath, ExiftoolArguments("-b", $"-{tag}"), extracted, options.MaxEmbeddedPreviewBytes, cancellationToken, ExiftoolSource(sourcePath));
      }

      var extractedLongEdge = captured ? LongEdge(extracted) : 0;
      if (extractedLongEdge > bestLongEdge)
      {
        best = extracted;
        bestLongEdge = extractedLongEdge;
      }
    }

    var appleProRaw = embedded.Make == "Apple" && MediaFormatCatalog.NormalizeExtension(request.FileFormat) == "dng";
    if (best is not null && (displayLongEdge is null || bestLongEdge >= wanted || appleProRaw))
    {
      return Still(best, FingerprintDecodePath.RawPreview, PerceptualInputArtifactClass.EmbeddedPreview, request);
    }

    try
    {
      return DecodeRawFull(
              sourcePath,
              tempRoot,
              request,
              best is null
                      ? "No embedded RAW preview was available; a bounded full RAW decode was used."
                      : "The embedded JPEGs are below the display size; a bounded full RAW decode was used.",
              cancellationToken);
    }
    catch (PerceptualDecodeException ex) when (best is not null)
    {
      return Still(
              best,
              FingerprintDecodePath.RawPreview,
              PerceptualInputArtifactClass.EmbeddedPreview,
              request,
              "decode_fallback",
              $"The full RAW decode failed; the largest embedded JPEG was used. {ex.Message}");
    }
  }

  /// <summary>The largest embedded JPEG of a RAW file by its byte length, and the camera make.</summary>
  private (string? LargestTag, string? Make) ListEmbeddedJpegs(
          string exiftool,
          string sourcePath,
          string tempRoot,
          CancellationToken cancellationToken)
  {
    var listing = Path.Combine(tempRoot, "raw-embedded-images.txt");
    using (AcquireToolSlot(cancellationToken))
    {
      if (!processRunner.CaptureBinary(exiftool, ExiftoolArguments(["-S", "-Make", .. EmbeddedJpegTags.Select(tag => $"-{tag}")]), listing, 64 * 1024, cancellationToken, ExiftoolSource(sourcePath)))
      {
        return (null, null);
      }
    }

    var lines = File.ReadAllLines(listing);
    var largest = lines
            .Select(line => EmbeddedJpegSize().Match(line))
            .Where(match => match.Success)
            .Select(match => (Tag: match.Groups[1].Value, Bytes: long.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)))
            .OrderByDescending(image => image.Bytes)
            .FirstOrDefault();
    var make = lines.FirstOrDefault(line => line.StartsWith("Make: ", StringComparison.Ordinal))?["Make: ".Length..].Trim();
    return (largest.Tag, make);
  }

  private static readonly string[] EmbeddedJpegTags = { "JpgFromRaw", "OtherImage", "PreviewImage" };

  /// <summary>
  /// The arguments of one exiftool run that reads the source path from its standard input as UTF-8.
  /// On Windows a command line reaches exiftool in the system code page, which loses the letters of
  /// a name outside it (a decomposed å, Greek, Japanese); a UTF-8 argument file keeps every name.
  /// </summary>
  internal static string[] ExiftoolArguments(params string[] tagArguments) => ["-charset", "filename=utf8", .. tagArguments, "-@", "-"];

  internal static string ExiftoolSource(string sourcePath) => sourcePath + "\n";

  [System.Text.RegularExpressions.GeneratedRegex(@"^(JpgFromRaw|OtherImage|PreviewImage): \(Binary data (\d+) bytes")]
  private static partial System.Text.RegularExpressions.Regex EmbeddedJpegSize();

  /// <summary>The long edge of a still's header, or 0 when libvips cannot read it.</summary>
  private static int LongEdge(string path)
  {
    try
    {
      using var header = LibvipsRuntime.Open(path, Enums.Access.Sequential);
      return Math.Max(header.Width, header.Height);
    }
    catch (Exception ex) when (ex is VipsException or IOException or UnauthorizedAccessException)
    {
      return 0;
    }
  }

  private MediaDecodeResult DecodeVideo(
          string sourcePath,
          string tempRoot,
          MediaDecodeSettings settings,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var ffmpegPath = RequireTool(ffmpeg.Value, "ffmpeg");
    var proxy = Path.Combine(tempRoot, "video-keyframe.png");
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    try
    {
      bool primary;

      // Waiting for a shared tool slot is not decode time, so the item deadline starts once the
      // slot is held. The slot covers the configured keyframe and the first-frame retry.
      using (AcquireToolSlot(cancellationToken))
      {
        deadline.CancelAfter(options.ProcessTimeoutMs);
        var seekSeconds = FormatKeyframeSeek(settings.VideoKeyframeTimeSeconds);
        primary = ExtractVideoFrame(ffmpegPath, sourcePath, proxy, seekSeconds, deadline.Token);
        deadline.Token.ThrowIfCancellationRequested();
        // A damaged video often decodes further in, where its stream is whole again: later points are tried before
        // the video counts as unreadable.
        if (!primary && !FallbackSeconds.Any(seconds => ExtractVideoFrame(ffmpegPath, sourcePath, proxy, seconds, deadline.Token)))
        {
          throw new PerceptualDecodeException(
                  "ffmpeg could not extract a deterministic keyframe.",
                  warningType: "keyframe_extraction_failure");
        }
      }

      // ffmpeg rotates frames to the stream's display orientation.
      return Still(
              proxy,
              FingerprintDecodePath.FfmpegKeyframe,
              PerceptualInputArtifactClass.VideoKeyframe,
              request,
              primary ? null : "keyframe_fallback",
              primary ? null : "The configured video keyframe was unavailable; the first frame that decoded was used.",
              orientationApplied: true);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
      throw new PerceptualDecodeException(
              $"Video decoding exceeded the {options.ProcessTimeoutMs} ms item deadline.",
              warningType: "decode_timeout");
    }
  }

  /// <summary>
  /// Describes the explicit ffmpeg mapping or tile-grid filtergraph for decoding the primary RGB
  /// image of a HEIF container, plus the output expectations used by the post-decode guardrail.
  /// </summary>
  internal sealed record HeifDecodePlan(
          string? FilterComplex,
          string MapSpecifier,
          bool ExpectsColor,
          int? ExpectedWidth,
          int? ExpectedHeight);

  private const long MaximumFfprobeJsonBytes = 2 * 1024 * 1024;

  /// <summary>
  /// The ffmpeg arguments that decode a HEIF still at full size into an uncompressed PNG. ffmpeg
  /// assembles a tile grid and applies the container's rotation and mirror transforms (irot, imir);
  /// a video filter cannot be added, because the grid is already assembled in a filter graph. The
  /// PNG feeds the same libvips resize as every other still. A 48 MP still needs single buffers of
  /// up to about 300 MB (16-bit RGB), so the allocation bound is higher than for video frames.
  /// </summary>
  internal static IReadOnlyList<string> HeifDecodeArguments(string sourcePath, string outputPath) =>
          HeifDecodeArguments(sourcePath, outputPath, plan: null);

  /// <summary>
  /// The ffmpeg arguments that decode a HEIF still using an explicit primary stream map or
  /// tile-grid filtergraph when <paramref name="plan"/> is supplied. Explicit mapping prevents
  /// FFmpeg 7.1 from picking a larger untiled auxiliary grayscale depth/matte stream instead of
  /// the primary RGB tile grid.
  /// </summary>
  internal static IReadOnlyList<string> HeifDecodeArguments(string sourcePath, string outputPath, HeifDecodePlan? plan)
  {
    var arguments = new List<string>
    {
      "-hide_banner", "-loglevel", "error", "-threads", "1", "-max_alloc", "536870912",
      "-i", sourcePath,
    };

    if (plan is not null)
    {
      if (!string.IsNullOrEmpty(plan.FilterComplex))
      {
        arguments.Add("-filter_complex");
        arguments.Add(plan.FilterComplex);
      }

      arguments.Add("-map");
      arguments.Add(plan.MapSpecifier);
    }

    arguments.AddRange(["-frames:v", "1", "-update", "1", "-compression_level", "0", "-y", outputPath]);
    return arguments;
  }

  /// <summary>
  /// Parses <c>ffprobe -v error -show_stream_groups -show_streams -of json</c> output into an
  /// explicit primary-image decode plan. For tiled HEIC primary images, builds an explicit
  /// <c>xstack</c> + <c>crop</c> (+ <c>irot</c>/<c>imir</c>) filtergraph over the
  /// <c>default=1</c> non-grayscale Tile Grid stream group so FFmpeg 7.1 and 8.x produce the same
  /// full-color RGB canvas. For non-tiled HEIC images, explicitly maps the primary non-auxiliary
  /// non-grayscale video stream.
  /// </summary>
  internal static HeifDecodePlan? ParseHeifDecodePlan(
          string ffprobeJson,
          bool primaryIsGrid,
          int? rotationAngle = null,
          int? mirrorAxis = null)
  {
    using var document = JsonDocument.Parse(ffprobeJson);
    var root = document.RootElement;

    if (primaryIsGrid && root.TryGetProperty("stream_groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
    {
      var gridPlan = BuildTileGridPlan(groups, rotationAngle, mirrorAxis);
      if (gridPlan is not null)
      {
        return gridPlan;
      }
    }

    if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
    {
      return BuildSingleStreamPlan(streams);
    }

    return null;
  }

  private static HeifDecodePlan? BuildTileGridPlan(JsonElement groups, int? rotationAngle, int? mirrorAxis)
  {
    JsonElement? selected = null;
    foreach (var group in groups.EnumerateArray())
    {
      if (!group.TryGetProperty("type", out var typeProp) || !string.Equals(typeProp.GetString(), "Tile Grid", StringComparison.Ordinal))
      {
        continue;
      }

      var isDefault = group.TryGetProperty("disposition", out var disp)
              && disp.ValueKind == JsonValueKind.Object
              && disp.TryGetProperty("default", out var defProp)
              && defProp.TryGetInt32(out var defVal)
              && defVal == 1;
      if (isDefault)
      {
        selected = group;
        break;
      }

      if (selected is null && !GroupIsGrayscale(group))
      {
        selected = group;
      }
    }

    if (selected is not { } grid
            || !grid.TryGetProperty("streams", out var groupStreams)
            || groupStreams.ValueKind != JsonValueKind.Array
            || !grid.TryGetProperty("components", out var components)
            || components.ValueKind != JsonValueKind.Array
            || components.GetArrayLength() == 0)
    {
      return null;
    }

    var globalStreamIndices = new List<int>();
    var expectsColor = true;
    foreach (var stream in groupStreams.EnumerateArray())
    {
      if (!stream.TryGetProperty("index", out var idxProp) || !idxProp.TryGetInt32(out var globalIndex))
      {
        return null;
      }

      globalStreamIndices.Add(globalIndex);
      if (globalStreamIndices.Count == 1 && IsGrayPixFmt(ReadString(stream, "pix_fmt")))
      {
        expectsColor = false;
      }
    }

    if (globalStreamIndices.Count == 0)
    {
      return null;
    }

    var component = components[0];
    var width = ReadInt32(component, "width");
    var height = ReadInt32(component, "height");
    var hOffset = ReadInt32(component, "horizontal_offset") ?? 0;
    var vOffset = ReadInt32(component, "vertical_offset") ?? 0;
    if (width is not > 0 || height is not > 0
            || !component.TryGetProperty("subcomponents", out var subcomponents)
            || subcomponents.ValueKind != JsonValueKind.Array)
    {
      return null;
    }

    var inputs = new StringBuilder();
    var layout = new StringBuilder();
    var tileCount = 0;
    foreach (var sub in subcomponents.EnumerateArray())
    {
      var streamIndex = ReadInt32(sub, "stream_index");
      var tileX = ReadInt32(sub, "tile_horizontal_offset");
      var tileY = ReadInt32(sub, "tile_vertical_offset");
      if (streamIndex is not >= 0 || streamIndex.Value >= globalStreamIndices.Count || tileX is null || tileY is null)
      {
        return null;
      }

      if (tileCount > 0)
      {
        layout.Append('|');
      }

      inputs.Append("[0:").Append(globalStreamIndices[streamIndex.Value].ToString(CultureInfo.InvariantCulture)).Append(']');
      layout.Append(tileX.Value.ToString(CultureInfo.InvariantCulture)).Append('_').Append(tileY.Value.ToString(CultureInfo.InvariantCulture));
      tileCount++;
    }

    if (tileCount == 0)
    {
      return null;
    }

    var filter = new StringBuilder();
    if (tileCount == 1)
    {
      filter.Append(inputs).Append("crop=")
              .Append(width.Value.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(height.Value.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(hOffset.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(vOffset.ToString(CultureInfo.InvariantCulture));
    }
    else
    {
      filter.Append(inputs)
              .Append("xstack=inputs=").Append(tileCount.ToString(CultureInfo.InvariantCulture))
              .Append(":layout=").Append(layout)
              .Append("[grid];[grid]crop=")
              .Append(width.Value.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(height.Value.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(hOffset.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(vOffset.ToString(CultureInfo.InvariantCulture));
    }

    // ISO/IEC 23008-12: irot is applied before imir.
    var expectedWidth = width.Value;
    var expectedHeight = height.Value;
    switch (rotationAngle)
    {
      case 1:
        filter.Append(",transpose=2");
        (expectedWidth, expectedHeight) = (expectedHeight, expectedWidth);
        break;
      case 2:
        filter.Append(",hflip,vflip");
        break;
      case 3:
        filter.Append(",transpose=1");
        (expectedWidth, expectedHeight) = (expectedHeight, expectedWidth);
        break;
    }

    if (mirrorAxis == 0)
    {
      filter.Append(",vflip");
    }
    else if (mirrorAxis == 1)
    {
      filter.Append(",hflip");
    }

    filter.Append("[out]");
    return new HeifDecodePlan(filter.ToString(), "[out]", expectsColor, expectedWidth, expectedHeight);
  }

  private static HeifDecodePlan? BuildSingleStreamPlan(JsonElement streams)
  {
    (int Index, bool ExpectsColor, int? Width, int? Height)? fallback = null;
    foreach (var stream in streams.EnumerateArray())
    {
      if (!string.Equals(ReadString(stream, "codec_type"), "video", StringComparison.Ordinal))
      {
        continue;
      }

      var index = ReadInt32(stream, "index");
      if (index is null)
      {
        continue;
      }

      var isGray = IsGrayPixFmt(ReadString(stream, "pix_fmt"));
      var isDependent = false;
      var isDefault = false;
      if (stream.TryGetProperty("disposition", out var disp) && disp.ValueKind == JsonValueKind.Object)
      {
        isDependent = ReadInt32(disp, "dependent") == 1;
        isDefault = ReadInt32(disp, "default") == 1;
      }

      if (isGray || isDependent)
      {
        continue;
      }

      var candidate = (index.Value, true, ReadInt32(stream, "width"), ReadInt32(stream, "height"));
      if (isDefault)
      {
        return new HeifDecodePlan(null, $"0:{candidate.Item1.ToString(CultureInfo.InvariantCulture)}", candidate.Item2, candidate.Item3, candidate.Item4);
      }

      fallback ??= candidate;
    }

    return fallback is { } chosen
            ? new HeifDecodePlan(null, $"0:{chosen.Index.ToString(CultureInfo.InvariantCulture)}", chosen.ExpectsColor, chosen.Width, chosen.Height)
            : null;
  }

  private static bool GroupIsGrayscale(JsonElement group) =>
          group.TryGetProperty("streams", out var streams)
          && streams.ValueKind == JsonValueKind.Array
          && streams.GetArrayLength() > 0
          && IsGrayPixFmt(ReadString(streams[0], "pix_fmt"));

  private static bool IsGrayPixFmt(string? pixFmt) =>
          pixFmt is not null && pixFmt.StartsWith("gray", StringComparison.OrdinalIgnoreCase);

  private static int? ReadInt32(JsonElement element, string property) =>
          element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed)
                  ? parsed
                  : null;

  private static string? ReadString(JsonElement element, string property) =>
          element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                  ? value.GetString()
                  : null;

  private HeifDecodePlan? ProbeHeifDecodePlan(string sourcePath, string tempRoot, HeifContainer? container, CancellationToken cancellationToken)
  {
    if (ffprobe.Value is not { } ffprobePath)
    {
      return null;
    }

    var probeOutput = Path.Combine(tempRoot, "heif-probe.json");
    bool captured;
    using (AcquireToolSlot(cancellationToken))
    {
      captured = processRunner.CaptureBinary(
              ffprobePath,
              ["-v", "error", "-show_stream_groups", "-show_streams", "-of", "json", sourcePath],
              probeOutput,
              MaximumFfprobeJsonBytes,
              cancellationToken);
    }

    if (!captured || !File.Exists(probeOutput))
    {
      return null;
    }

    try
    {
      var json = File.ReadAllText(probeOutput);
      return ParseHeifDecodePlan(json, container?.PrimaryIsGrid == true, container?.PrimaryRotationAngle, container?.PrimaryMirrorAxis);
    }
    catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  /// <summary>
  /// Rejects decoded HEIF outputs that are grayscale when color was expected, or whose dimensions
  /// do not match the container/grid primary image (ignoring rotation swap). This prevents a
  /// depth/matte auxiliary stream or a single tile from silently becoming a thumbnail or display rendition.
  /// </summary>
  internal static string? ValidateHeifOutput(string decodedPath, HeifContainer? container, HeifDecodePlan? plan)
  {
    try
    {
      using var header = LibvipsRuntime.Open(decodedPath, Enums.Access.Sequential);
      var expectsColor = plan?.ExpectsColor ?? (container?.PrimaryIccProfile is { Length: > 0 });
      var isGray = header.Bands == 1 || header.Interpretation is Enums.Interpretation.Bw or Enums.Interpretation.Grey16;
      if (expectsColor && isGray)
      {
        return $"HEIF decode produced grayscale output ({header.Width}x{header.Height}, bands={header.Bands}, interpretation={header.Interpretation}) when a color primary image was expected.";
      }

      var expectedWidth = plan?.ExpectedWidth ?? container?.PrimaryWidth;
      var expectedHeight = plan?.ExpectedHeight ?? container?.PrimaryHeight;
      if (expectedWidth is > 0 && expectedHeight is > 0)
      {
        static bool DimensionMatches(int decoded, int expected) =>
            decoded == expected || ((expected & 1) == 1 && decoded == expected - 1);

        var matchesStraight = DimensionMatches(header.Width, expectedWidth.Value) && DimensionMatches(header.Height, expectedHeight.Value);
        var matchesRotated = DimensionMatches(header.Width, expectedHeight.Value) && DimensionMatches(header.Height, expectedWidth.Value);
        if (!matchesStraight && !matchesRotated)
        {
          return $"HEIF decode produced {header.Width}x{header.Height}, which does not match primary image dimensions {expectedWidth.Value}x{expectedHeight.Value}.";
        }
      }

      return null;
    }
    catch (Exception ex) when (ex is VipsException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  /// <summary>
  /// Decodes an HEVC-coded HEIF still through ffmpeg, under the shared tool slot and with the same
  /// item deadline and cancellation as a video keyframe. ffmpeg drops the colour profile of a tile
  /// grid, so the ICC profile of the primary image is embedded in the PNG again. When ffmpeg is
  /// unavailable or cannot decode a single-image file, ImageMagick renders a proxy instead. A tile
  /// grid fails: ImageMagick assembles HEVC grids into scrambled mosaics, and a scrambled still
  /// must not become tiers or a hash.
  /// </summary>
  private MediaDecodeResult DecodeHeif(
          string sourcePath,
          string tempRoot,
          HeifContainer? container,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var grid = container?.PrimaryIsGrid == true;
    if (ffmpeg.Value is not { } ffmpegPath)
    {
      const string missing = "Required visual decode tool 'ffmpeg' is unavailable.";
      return grid
              ? throw new PerceptualDecodeException($"{missing} Only ffmpeg decodes HEVC tile grids correctly.", warningType: "decode_unavailable")
              : DecodeHeifFallback(sourcePath, tempRoot, missing, request, cancellationToken);
    }

    var plan = ProbeHeifDecodePlan(sourcePath, tempRoot, container, cancellationToken);
    var decoded = Path.Combine(tempRoot, "heif-decoded.png");
    var elapsed = Stopwatch.StartNew();
    (bool Success, string? Error) result;
    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
    {
      try
      {
        // Waiting for a shared tool slot is not decode time, so the item deadline starts once the
        // slot is held.
        using (AcquireToolSlot(cancellationToken))
        {
          deadline.CancelAfter(options.ProcessTimeoutMs);
          result = processRunner.Run(ffmpegPath, HeifDecodeArguments(sourcePath, decoded, plan), deadline.Token);
        }
      }
      catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
      {
        throw new PerceptualDecodeException(
                $"HEIF decoding exceeded the {options.ProcessTimeoutMs} ms item deadline.",
                warningType: "decode_timeout");
      }
    }

    if (!result.Success || !File.Exists(decoded) || new FileInfo(decoded).Length == 0)
    {
      if (ClassifyDecodeWarning(result.Error) == "decode_timeout")
      {
        throw new PerceptualDecodeException(result.Error!, warningType: "decode_timeout");
      }

      var failure = $"ffmpeg could not decode the HEIF still: {result.Error ?? "no output"}";
      return grid
              ? throw new PerceptualDecodeException($"{failure} Only ffmpeg decodes HEVC tile grids correctly.")
              : DecodeHeifFallback(sourcePath, tempRoot, failure, request, cancellationToken);
    }

    if (ValidateHeifOutput(decoded, container, plan) is { } mismatch)
    {
      File.Delete(decoded);
      return grid
              ? throw new PerceptualDecodeException($"{mismatch} Only ffmpeg decodes HEVC tile grids correctly.")
              : DecodeHeifFallback(sourcePath, tempRoot, mismatch, request, cancellationToken);
    }

    var still = decoded;
    if (container?.PrimaryIccProfile is { } profile)
    {
      var tagged = Path.Combine(tempRoot, "heif.png");
      if (PngIccChunk.TryEmbed(decoded, tagged, profile))
      {
        File.Delete(decoded);
        still = tagged;
      }
    }

    elapsed.Stop();
    return MediaDecodeResult.Succeeded(
            FingerprintDecodePath.FfmpegHeif,
            PerceptualInputArtifactClass.SourceDecode,
            still,
            durationMilliseconds: elapsed.ElapsedMilliseconds,
            readDimensions: () => ReadDimensions(still, request),
            orientationApplied: true);
  }

  /// <summary>The last HEIF decoder: an auto-oriented ImageMagick proxy.</summary>
  private MediaDecodeResult DecodeHeifFallback(
          string sourcePath,
          string tempRoot,
          string primaryFailure,
          MediaDecodeRequest request,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var magick = RequireTool(imagePrep.Value, "ImageMagick");
    var proxy = Path.Combine(tempRoot, "heif-fallback.png");
    RenderBoundedProxy(magick, sourcePath, proxy, cancellationToken, ["-define", "heic:depth-image=false", $"{ForImageMagick(sourcePath)}[0]"]);
    return Still(
            proxy,
            FingerprintDecodePath.ImagePrep,
            PerceptualInputArtifactClass.RenderedProxy,
            request,
            "decode_fallback",
            $"The HEIF decoder could not be used; the image-preparation backend was used. {primaryFailure}",
            orientationApplied: true);
  }

  /// <param name="primaryFailure">The failure of the libvips still this proxy replaces, if any.</param>
  private MediaDecodeResult DecodeLongTail(
          string sourcePath,
          string tempRoot,
          MediaDecodeRequest request,
          CancellationToken cancellationToken,
          Exception? primaryFailure = null)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var magick = RequireTool(imagePrep.Value, "ImageMagick");
    var proxy = Path.Combine(tempRoot, "image-prep.png");
    RenderBoundedProxy(magick, sourcePath, proxy, cancellationToken, LayeredInput(sourcePath, request));
    return Still(
            proxy,
            FingerprintDecodePath.ImagePrep,
            PerceptualInputArtifactClass.RenderedProxy,
            request,
            primaryFailure is null ? null : "decode_fallback",
            primaryFailure is null ? null : $"libvips could not read the still; the image-preparation backend was used. {primaryFailure.Message}",
            orientationApplied: true,
            decoderTool: "imagemagick");
  }

  /// <summary>A still at <paramref name="path"/> for the consumer to read; nothing is decoded here.</summary>
  private static MediaDecodeResult Still(
          string path,
          FingerprintDecodePath decodePath,
          PerceptualInputArtifactClass artifactClass,
          MediaDecodeRequest request,
          string? warningType = null,
          string? message = null,
          bool orientationApplied = false,
          string? decoderTool = null) =>
          MediaDecodeResult.Succeeded(
                  decodePath,
                  artifactClass,
                  path,
                  request.FallbackWidth,
                  request.FallbackHeight,
                  warningType,
                  message,
                  readDimensions: () => ReadDimensions(path, request),
                  orientationApplied: orientationApplied,
                  decoderTool: decoderTool);

  /// <summary>
  /// Reports the decoded still's own header dimensions. The request's metadata
  /// dimensions are used only when the header cannot be read.
  /// </summary>
  private static (int? Width, int? Height) ReadDimensions(string path, MediaDecodeRequest request)
  {
    try
    {
      using var header = LibvipsRuntime.Open(path, Enums.Access.Sequential);
      if (header.Width > 0 && header.Height > 0)
      {
        return (header.Width, header.Height);
      }
    }
    catch (Exception ex) when (ex is VipsException or IOException or UnauthorizedAccessException)
    {
    }

    return (request.FallbackWidth, request.FallbackHeight);
  }

  private MediaDecodeResult WithWorkspace(Func<string, MediaDecodeResult> action)
  {
    var tempRoot = Path.Combine(options.WorkspaceRoot ?? Path.GetTempPath(), $"{WorkspacePrefix}{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempRoot);
    MediaDecodeResult? result = null;
    Exception? failure = null;
    try
    {
      result = action(tempRoot);
    }
    catch (Exception ex)
    {
      failure = ex;
    }

    if (failure is not null)
    {
      if (!workspaceCleaner(tempRoot))
      {
        if (failure is OperationCanceledException cancellation)
        {
          cancellation.Data["minnex.workspace_cleanup_failure"] =
                  "A temporary decoded visual artifact could not be removed after cancellation.";
          System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancellation).Throw();
        }

        throw new PerceptualDecodeException(
                $"A temporary decoded visual artifact could not be removed after decode failed: {failure.Message}",
                failure);
      }

      System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    return result!.AndDispose(() =>
    {
      if (!workspaceCleaner(tempRoot))
      {
        throw new PerceptualDecodeException("A temporary decoded visual artifact could not be removed after decoding.");
      }
    });
  }

  /// <summary>
  /// The resource limits of one ImageMagick run. Its pixel cache stays in memory up to the memory
  /// limit, then moves to a memory-mapped temporary file up to the map limit, then to a plain
  /// temporary file up to the disk limit; a larger image fails. A 12 MP photo needs about 72 MB of
  /// pixel cache (three 16-bit channels), 24 MP about 144 MB and 48 MP about 290 MB, so photos stay
  /// in memory or in the mapped file and never spill to slow disk I/O. The limits do not cover the
  /// buffers of the coders themselves, so a run commits more than its pixel cache: measured peaks
  /// are about 180 MB for a 12 MP HEIC, 330 MB for a full decode of a 12 MP RAW and 850 MB for a
  /// full decode of a 40 MP RAW, and they grow with the pixel count (about 1.6 GB for 100 MP). The
  /// import tool gate (half the cores) plus the viewer's three renders therefore commit up to
  /// about 16 GB on a 32-core machine when every item is a large RAW without a usable preview.
  /// </summary>
  private static readonly string[] ProxyResourceLimits =
  {
    "-limit", "memory", "256MiB", "-limit", "map", "512MiB", "-limit", "disk", "1GiB", "-limit", "thread", "1",
  };

  /// <summary>
  /// The path ImageMagick opens. A long path gets the extended-length prefix on Windows: without it ImageMagick opens
  /// it only on some drives.
  /// </summary>
  private static string ForImageMagick(string path) => OperatingSystem.IsWindows() ? FileSystemListing.ExtendedLengthPath(path) : path;

  /// <summary>
  /// Renders an upright (auto-oriented) proxy still, so results built on it set orientationApplied.
  /// The proxy is read once and deleted, so it is stored without compression: deflating a 2048 px
  /// proxy costs more than decoding most sources. ImageMagick keeps the pixel cache files of a large
  /// image in the proxy's decode workspace, so the workspace cleanup removes them also after the
  /// process is killed on cancellation.
  /// </summary>
  /// <param name="input">
  /// The ImageMagick input arguments, when the picture is more than the first frame of
  /// <paramref name="inputPath"/>.
  /// </param>
  private void RenderBoundedProxy(string executable, string inputPath, string outputPath, CancellationToken cancellationToken, IReadOnlyList<string>? input = null)
  {
    var geometry = $"{options.MaxProxyDimension}x{options.MaxProxyDimension}>";
    (bool Success, string? Error) result;
    using (AcquireToolSlot(cancellationToken))
    {
      result = processRunner.Run(executable, [
        .. ProxyResourceLimits,
        "-define", $"registry:temporary-path={Path.GetDirectoryName(Path.GetFullPath(outputPath))}",
        .. input ?? [$"{ForImageMagick(inputPath)}[0]"], "-auto-orient", "-resize", geometry,
        "-define", "png:compression-level=0", "-define", "png:compression-filter=0", outputPath,
      ], cancellationToken);
    }

    if (!result.Success || !File.Exists(outputPath))
    {
      throw new PerceptualDecodeException(
              result.Error ?? "The image-preparation backend did not produce a proxy.",
              warningType: ClassifyDecodeWarning(result.Error));
    }
  }

  /// <summary>
  /// ImageMagick reads each layer of a GIMP image as its own frame at the layer's size, so the first
  /// frame is only the bottom layer. The layers are flattened with their blend modes onto the
  /// image's canvas.
  /// </summary>
  private static IReadOnlyList<string>? LayeredInput(string sourcePath, MediaDecodeRequest request)
  {
    var normalized = MediaFormatCatalog.NormalizeExtension(request.FileFormat);
    if (normalized == "dcm")
    {
      // Dual-preamble DICOM files (e.g. TIFF header in the 128-byte preamble + 'DICM' at offset 128)
      // are mis-sniffed as TIFF by ImageMagick builds with libtiff unless prefixed explicitly with dcm:.
      return [$"dcm:{ForImageMagick(sourcePath)}[0]"];
    }

    if (normalized != "xcf")
    {
      return null;
    }

    return GimpCanvas(sourcePath) is { } canvas
            ? [ForImageMagick(sourcePath), "-repage", $"{canvas.Width}x{canvas.Height}", "-background", "none", "-flatten"]
            : [ForImageMagick(sourcePath), "-background", "none", "-flatten"];
  }

  /// <summary>
  /// The canvas size from a GIMP image's header: "gimp xcf ", a four-character version and a NUL,
  /// then the width and height as big-endian 32-bit integers. ImageMagick does not report it.
  /// </summary>
  private static (int Width, int Height)? GimpCanvas(string path)
  {
    Span<byte> header = stackalloc byte[22];
    try
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      stream.ReadExactly(header);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }

    if (!header[..9].SequenceEqual("gimp xcf "u8) || header[13] != 0)
    {
      return null;
    }

    var width = BinaryPrimitives.ReadInt32BigEndian(header[14..]);
    var height = BinaryPrimitives.ReadInt32BigEndian(header[18..]);
    return width is > 0 and <= 262_144 && height is > 0 and <= 262_144 ? (width, height) : null;
  }

  /// <summary>
  /// Extracts one frame, turned upright and shrunk to the proxy bound. A smaller frame keeps its
  /// size: the expressions never enlarge it.
  /// </summary>
  /// <summary>Where a frame is looked for when the configured keyframe cannot be read: the start, then further in.</summary>
  private static readonly string[] FallbackSeconds = { "0", "2", "4", "8", "15", "30", "60" };

  private bool ExtractVideoFrame(string executable, string inputPath, string outputPath, string seconds, CancellationToken cancellationToken)
  {
    // What a failed try left behind is never taken for a frame of the next one.
    File.Delete(outputPath);
    var bound = options.MaxProxyDimension;
    var scale = $"scale='min({bound},iw)':'min({bound},ih)':force_original_aspect_ratio=decrease";
    var result = processRunner.Run(executable, new[]
    {
      "-hide_banner", "-loglevel", "error", "-threads", "1", "-max_alloc", "67108864",
      "-ss", seconds, "-i", inputPath, "-frames:v", "1", "-vf", scale, "-y", outputPath,
    }, cancellationToken);
    return result.Success && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
  }

  private IDisposable? AcquireToolSlot(CancellationToken cancellationToken) =>
          acquireToolSlot?.Invoke(cancellationToken);

  internal static bool IsValidDcrawEmuProbe(int exitCode, string firstOutputLine) =>
      (exitCode is 0 or 1)
      && firstOutputLine.StartsWith("dcraw_emu:", StringComparison.OrdinalIgnoreCase);

  private string? ResolveDcrawEmu()
  {
    var availability = locator.Probe("dcraw_emu", options.DcrawEmuPath, versionArgument: null, acceptVersionExit: IsValidDcrawEmuProbe);
    return availability.Available ? availability.ResolvedPath : null;
  }

  private string? ResolveImagePrep()
  {
    if (options.MagickPath is not null)
    {
      return Resolve("ImageMagick", options.MagickPath, "-version");
    }

    // On Windows, 'convert' is the file-system conversion tool, not ImageMagick 6.
    return Resolve("magick", configuredPath: null, "-version")
            ?? (locator.IsWindows ? null : Resolve("convert", configuredPath: null, "-version"));
  }

  private string? ResolveFfprobe()
  {
    if (ffmpeg.Value is { } ffmpegPath)
    {
      var directory = Path.GetDirectoryName(ffmpegPath);
      if (!string.IsNullOrEmpty(directory))
      {
        var siblingName = locator.IsWindows ? "ffprobe.exe" : "ffprobe";
        var siblingPath = Path.Combine(directory, siblingName);
        if (File.Exists(siblingPath))
        {
          return siblingPath;
        }
      }
    }

    return Resolve("ffprobe", configuredPath: null, "-version");
  }

  private string? Resolve(string toolName, string? configuredPath, string versionArgument)
  {
    var availability = locator.Probe(toolName, configuredPath, versionArgument);
    return availability.Available ? availability.ResolvedPath : null;
  }

  private static string FormatKeyframeSeek(double seconds)
  {
    var normalized = Math.Max(0, seconds);
    return normalized.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
  }

  internal static string ClassifyDecodeWarning(string? message)
  {
    if (string.IsNullOrWhiteSpace(message))
    {
      return "decode_failure";
    }

    if (message.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
    {
      return "decode_unavailable";
    }

    if (message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || message.Contains("deadline", StringComparison.OrdinalIgnoreCase)
            || message.Contains("exceeded", StringComparison.OrdinalIgnoreCase))
    {
      return "decode_timeout";
    }

    if (message.Contains("keyframe", StringComparison.OrdinalIgnoreCase))
    {
      return "keyframe_extraction_failure";
    }

    return "decode_failure";
  }

  private static string RequireTool(string? path, string name) =>
          path ?? throw new PerceptualDecodeException(
                  $"Required visual decode tool '{name}' is unavailable.",
                  warningType: "decode_unavailable");

  /// <summary>
  /// Deletes the decode workspaces under <paramref name="workspaceRoot"/> that were created before
  /// <paramref name="createdBeforeUtc"/>. A killed or crashed process leaves its workspaces behind.
  /// A workspace that cannot be deleted stays. Returns the number of deleted workspaces.
  /// </summary>
  public static int DeleteStaleWorkspaces(string workspaceRoot, DateTime createdBeforeUtc)
  {
    var deleted = 0;
    try
    {
      foreach (var directory in Directory.EnumerateDirectories(workspaceRoot, WorkspacePrefix + "*"))
      {
        try
        {
          if (Directory.GetCreationTimeUtc(directory) < createdBeforeUtc)
          {
            Directory.Delete(directory, recursive: true);
            deleted++;
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }

    return deleted;
  }

  private static bool TryDeleteWorkspace(string path)
  {
    for (var attempt = 0; attempt < 3; attempt++)
    {
      try
      {
        Directory.Delete(path, recursive: true);
        return true;
      }
      catch (DirectoryNotFoundException)
      {
        return true;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        if (attempt < 2)
        {
          Thread.Sleep(50);
        }
      }
    }

    return false;
  }
}
