using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using NetVips;

/// <summary>
/// HEIF-family decoding: the brands choose the decoder, ffmpeg decodes HEVC stills whole and
/// upright with their colour profile, and ImageMagick is the last fallback for single images. HEVC
/// tile grids never fall back to ImageMagick, which scrambles them.
/// </summary>
internal static class HeifDecodeTests
{
  /// <summary>The ffmpeg stream of that file's 320x240 thumbnail item, which ffmpeg turns upright as well.</summary>
  private const string IphoneThumbnailStream = "0:48";

  public static void Run(string repoRoot)
  {
    BrandsChooseTheDecoder(repoRoot);
    AFailedFfmpegDecodeFallsBackToImageMagickButATimeoutDoesNot();
    MultiStreamHeicSelectsPrimaryRgbTileGridNotGrayAuxiliary();
    ValidateHeifOutputRejectsGrayscaleAndMismatchedDimensions();
    ValidateHeifOutputAllowsOnePixelYuv420RoundingOnOddDimensions();
    if (LocalTestMedia.HeicGrid("HEIF decode of an iPhone tile grid") is { } grid)
    {
      ADecodedIphoneHeicIsWholeUprightAndKeepsItsColourProfile(grid);
      HeicTiersAreTurnedOnceAndRecorded(grid);
      AnHevcTileGridNeverFallsBackToImageMagick(repoRoot, grid);
    }
  }

  /// <summary>
  /// The brands of the file type box, not the extension, choose the decoder: HEVC goes to ffmpeg,
  /// AV1 to libvips, and uncompressed or low-overhead (mif3) files to ImageMagick.
  /// </summary>
  private static void BrandsChooseTheDecoder(string repoRoot)
  {
    var libheif = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "libheif");
    var codecs = new (string RelativePath, HeifCodec Codec)[]
    {
      ("examples/example.heic", HeifCodec.Hevc),
      ("examples/example.avif", HeifCodec.Av1),
      ("tests/data/simple_osm_tile_meta.avif", HeifCodec.Av1),
      ("tests/data/lightning_mini.heif", HeifCodec.Other),
      ("tests/data/uncompressed_comp_RGB.heif", HeifCodec.Other),
    };
    foreach (var (relativePath, codec) in codecs)
    {
      var container = HeifContainer.Read(Path.Combine(libheif, relativePath.Replace('/', Path.DirectorySeparatorChar)));
      Require(container?.Codec == codec, $"{relativePath} must be read as {codec}; got {container?.Codec.ToString() ?? "no container"}.");
    }

    var root = CreateTempRoot("minnex-heif-brands");
    try
    {
      var avifNamedHeic = Path.Combine(root, "av1.heic");
      File.Copy(Path.Combine(libheif, "examples", "example.avif"), avifNamedHeic);
      var hevcNamedAvif = Path.Combine(root, "hevc.avif");
      File.Copy(Path.Combine(libheif, "examples", "example.heic"), hevcNamedAvif);
      var adapter = new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(WorkspaceRoot: root));
      foreach (var (path, format, decodePath, size) in new[]
      {
        (Path.Combine(libheif, "examples", "example.heic"), "heic", FingerprintDecodePath.FfmpegHeif, (1280, 854)),
        (hevcNamedAvif, "avif", FingerprintDecodePath.FfmpegHeif, (1280, 854)),
        (Path.Combine(libheif, "examples", "example.avif"), "avif", FingerprintDecodePath.LibvipsStill, (800, 533)),
        (avifNamedHeic, "heic", FingerprintDecodePath.LibvipsStill, (800, 533)),
      })
      {
        using var decoded = adapter.Decode(new MediaDecodeRequest(path, format), CancellationToken.None);
        Require(decoded.Success && decoded.DecodePath == decodePath, $"{Path.GetFileName(path)} must decode through {decodePath}; got {decoded.DecodePath}: {decoded.Message}");
        Require(decoded.OrientationApplied, $"{Path.GetFileName(path)}: both HEIF decoders apply the container's rotation, so the EXIF orientation must not be applied again.");
        Require((decoded.Width, decoded.Height) == size, $"{Path.GetFileName(path)} must decode at {size}; got {decoded.Width}x{decoded.Height}.");
      }

      var runner = new ScriptedToolRunner();
      var scripted = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(FfmpegPath: "test-ffmpeg", MagickPath: "test-magick", WorkspaceRoot: root),
              formatCatalog: null,
              TestToolLocator(),
              runner);
      using (var uncompressed = scripted.Decode(new MediaDecodeRequest(Path.Combine(libheif, "tests", "data", "uncompressed_comp_RGB.heif"), "heif"), CancellationToken.None))
      {
        Require(uncompressed.Success && uncompressed.DecodePath == FingerprintDecodePath.ImagePrep && uncompressed.WarningType is null, $"An uncompressed HEIF must go straight to image preparation; got {uncompressed.DecodePath} {uncompressed.WarningType}.");
      }

      Require(runner.Executables.SequenceEqual(new[] { "test-magick" }), $"An uncompressed HEIF must not start ffmpeg; ran {string.Join(", ", runner.Executables)}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// ffmpeg assembles the whole tile grid, turns it upright and keeps the Display P3 profile. The
  /// still matches the file's own thumbnail; a scrambled grid or a wrong turn would not.
  /// </summary>
  private static void ADecodedIphoneHeicIsWholeUprightAndKeepsItsColourProfile(string source)
  {
    var root = CreateTempRoot("minnex-heif-iphone");
    try
    {
      var thumbnail = Path.Combine(root, "thumbnail.png");
      RunFfmpeg("-v", "error", "-i", source, "-map", IphoneThumbnailStream, "-frames:v", "1", "-update", "1", "-y", thumbnail);
      var container = HeifContainer.Read(source);
      Require(container?.PrimaryIccProfile is { Length: > 0 }, "The iPhone HEIC must carry an ICC profile for its primary image.");
      var adapter = new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(WorkspaceRoot: root));
      adapter.Decode(
              new MediaDecodeRequest(source, "heic", FallbackWidth: 4032, FallbackHeight: 3024),
              decoded =>
              {
                Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.FfmpegHeif, $"The iPhone HEIC must decode through ffmpeg: {decoded.Message}");
                Require(decoded.ArtifactClass == PerceptualInputArtifactClass.SourceDecode && decoded.WarningType is null, "An ffmpeg decode is a full source decode without warnings.");
                using var still = Image.NewFromFile(decoded.StillImagePath!, access: Enums.Access.Random);
                Require((still.Width, still.Height) == (3024, 4032), $"The decoded grid must be the upright 3024x4032 picture; got {still.Width}x{still.Height}.");
                Require(
                        still.Contains("icc-profile-data") && ((byte[])still.Get("icc-profile-data")).SequenceEqual(container!.PrimaryIccProfile!),
                        "The decoded still must carry the HEIC's own ICC profile.");
                var (matching, turned) = GrayDifferences(still, thumbnail);
                Require(matching < 6 && turned > 3 * matching, $"The decoded still must match the HEIC's thumbnail (difference {matching:0.0}, turned half way {turned:0.0}).");
                return true;
              },
              CancellationToken.None);
      Require(Directory.GetFileSystemEntries(root).Select(Path.GetFileName).SequenceEqual(new[] { "thumbnail.png" }), "The decode workspace must be removed after the still is consumed.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// The thumbnail stage records ffmpeg-heif and hash version 3, and its tiers of the upright iPhone
  /// still stay portrait although metadata says orientation 6: the rotation is applied once.
  /// </summary>
  private static void HeicTiersAreTurnedOnceAndRecorded(string grid)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var source = Path.Combine(database.Root, "photos", "iphone.heic");
    Directory.CreateDirectory(Path.GetDirectoryName(source)!);
    File.Copy(grid, source);
    ThumbnailTestSupport.SeedLibraryItem(database.Path, "media_iphone", source, 4032, 3024, orientation: 6, fileSize: new FileInfo(source).Length);


    var executor = ThumbnailTestSupport.CreateExecutor(database, decoder: new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(WorkspaceRoot: database.Root)), encoder: new ThumbnailArtifactFiles());
    var result = PipelineEngineTestSupport.RunLaneBatch(
            executor,
            database.Path,
            "job_thumbnails",
            "subtask_thumbs",
            PipelineReferenceStages.GenerateThumbnailsStageId,
            new[] { new PipelineWorkItem("item_iphone", 0, FilePath: null, DiscoveredFileId: null, "media_iphone") },
            JsonDocument.Parse("{}").RootElement.Clone()).Single().Result;

    Require(result.Success, $"The iPhone HEIC must encode every tier: {result.ErrorMessage}");
    Require(result.Warnings is null, "An ffmpeg decode must not report warnings.");
    Require(result.OutputFields![PipelineReferenceStages.DecodePathUsedField.Value] == ThumbnailDecodePaths.FfmpegHeif, "The item must be encoded from the ffmpeg decode.");
    var aspectRatio = double.Parse(result.OutputFields[PipelineReferenceStages.AspectRatioField.Value], CultureInfo.InvariantCulture);
    Require(Math.Abs(aspectRatio - 0.75) < 0.000001, $"The upright still must not be turned by the EXIF orientation again; aspect ratio {aspectRatio}.");
    Require(ThumbnailTestSupport.Scalar<long>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_iphone' AND decode_path = 'ffmpeg-heif';") == 3, "Every tier row must record ffmpeg-heif.");
    Require(ThumbnailTestSupport.Scalar<string>(database.Path, "SELECT decode_path || ' ' || hash_version FROM perceptual_hashes;") == $"ffmpeg-heif {PerceptualHashVersions.FfmpegHeif}", $"The perceptual hash must record ffmpeg-heif and hash version {PerceptualHashVersions.FfmpegHeif}.");

    var thumbnail = Path.Combine(database.Root, "thumbnail.png");
    RunFfmpeg("-v", "error", "-i", source, "-map", IphoneThumbnailStream, "-frames:v", "1", "-update", "1", "-y", thumbnail);
    using var small = Image.NewFromFile(ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_iphone", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat), access: Enums.Access.Random);
    Require((small.Width, small.Height) == (192, 256), $"The small tier must be upright portrait; got {small.Width}x{small.Height}.");
    var (matching, turned) = GrayDifferences(small, thumbnail);
    Require(matching < 8 && turned > 3 * matching, $"The small tier must show the HEIC's picture upright (difference {matching:0.0}, turned half way {turned:0.0}).");
  }

  /// <summary>
  /// When ffmpeg cannot decode a HEIC, ImageMagick renders the proxy and the result says so. A
  /// timed-out ffmpeg fails the item instead, and no second decoder starts.
  /// </summary>
  private static void AFailedFfmpegDecodeFallsBackToImageMagickButATimeoutDoesNot()
  {
    var root = CreateTempRoot("minnex-heif-fallback");
    try
    {
      var source = Path.Combine(root, "broken.heic");
      File.WriteAllText(source, "not an ISO base media file");
      var slots = 0;
      IDisposable Slot(CancellationToken token)
      {
        slots++;
        return new CancellationTokenSource();
      }

      var failing = new ScriptedToolRunner { FfmpegResult = (false, "Invalid data found when processing input") };
      var adapter = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(FfmpegPath: "test-ffmpeg", MagickPath: "test-magick", WorkspaceRoot: root),
              formatCatalog: null,
              TestToolLocator(),
              failing,
              acquireToolSlot: Slot);
      using (var decoded = adapter.Decode(new MediaDecodeRequest(source, "heic"), CancellationToken.None))
      {
        Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.ImagePrep && decoded.WarningType == "decode_fallback", $"A HEIC that ffmpeg cannot decode must fall back to image preparation; got {decoded.DecodePath} {decoded.WarningType}.");
        Require(decoded.Message?.Contains("Invalid data", StringComparison.Ordinal) == true && decoded.OrientationApplied, $"The fallback must name the ffmpeg failure; got {decoded.Message}");
      }

      Require(failing.Executables.SequenceEqual(new[] { "test-ffmpeg", "test-magick" }) && slots == 2, $"ffmpeg and then ImageMagick must each run once under a tool slot; ran {string.Join(", ", failing.Executables)} with {slots} slots.");
      Require(failing.FfmpegArguments!.SequenceEqual(ProductionMediaDecodeAdapter.HeifDecodeArguments(source, failing.FfmpegArguments![^1])), "ffmpeg must run with the HEIF decode arguments.");
      Require(
              failing.MagickArguments is not null
              && failing.MagickArguments.Contains("-define")
              && failing.MagickArguments.Contains("heic:depth-image=false")
              && failing.MagickArguments.Any(arg => arg.EndsWith("[0]", StringComparison.Ordinal)),
              "ImageMagick HEIF fallback must pass -define heic:depth-image=false and [0].");

      var timedOut = new ScriptedToolRunner { FfmpegResult = (false, "'test-ffmpeg' exceeded the 60000 ms decode timeout.") };
      using (var decoded = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(FfmpegPath: "test-ffmpeg", MagickPath: "test-magick", WorkspaceRoot: root),
              formatCatalog: null,
              TestToolLocator(),
              timedOut).Decode(new MediaDecodeRequest(source, "heic"), CancellationToken.None))
      {
        Require(!decoded.Success && decoded.WarningType == "decode_timeout", $"A timed-out HEIC decode must fail as decode_timeout; got {decoded.WarningType}.");
      }

      Require(timedOut.Executables.SequenceEqual(new[] { "test-ffmpeg" }), "A timed-out ffmpeg must not be followed by ImageMagick.");
      Require(Directory.GetFileSystemEntries(root).Select(Path.GetFileName).SequenceEqual(new[] { "broken.heic" }), "Failed decodes must leave no workspaces.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// ImageMagick assembles HEVC tile grids into scrambled mosaics. An iPhone grid therefore fails
  /// when ffmpeg is missing, when ffmpeg cannot decode it and when its ffmpeg still cannot be read,
  /// and no still, tier or hash is made from ImageMagick. A single-image HEIC still falls back.
  /// </summary>
  private static void AnHevcTileGridNeverFallsBackToImageMagick(string repoRoot, string grid)
  {
    var libheif = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "libheif");
    var single = Path.Combine(libheif, "examples", "example.heic");
    Require(HeifContainer.Read(grid)?.PrimaryIsGrid == true, "The iPhone HEIC's primary image must be read as a tile grid.");
    Require(HeifContainer.Read(single)?.PrimaryIsGrid == false, "The libheif example HEIC's primary image must be read as a single image.");
    var root = CreateTempRoot("minnex-heif-grid");
    try
    {
      ProductionMediaDecodeAdapter Adapter(ScriptedToolRunner runner, string? ffmpeg) => new(
              new MediaDecodeToolOptions(FfmpegPath: ffmpeg, MagickPath: "test-magick", WorkspaceRoot: root),
              formatCatalog: null,
              TestToolLocator(),
              runner);

      var failing = new ScriptedToolRunner { FfmpegResult = (false, "Invalid data found when processing input") };
      using (var decoded = Adapter(failing, "test-ffmpeg").Decode(new MediaDecodeRequest(grid, "heic"), CancellationToken.None))
      {
        Require(!decoded.Success && decoded.StillImagePath is null && decoded.WarningType == "decode_failure", $"A grid that ffmpeg cannot decode must fail; got {decoded.DecodePath} {decoded.WarningType}.");
        Require(decoded.Message?.Contains("Invalid data", StringComparison.Ordinal) == true, $"The failure must name the ffmpeg error; got {decoded.Message}");
      }

      Require(failing.Executables.SequenceEqual(new[] { "test-ffmpeg" }), $"ImageMagick must not run for a grid; ran {string.Join(", ", failing.Executables)}.");

      var missing = new ScriptedToolRunner();
      using (var decoded = Adapter(missing, ffmpeg: null).Decode(new MediaDecodeRequest(grid, "heic"), CancellationToken.None))
      {
        Require(!decoded.Success && decoded.StillImagePath is null && decoded.WarningType == "decode_unavailable", $"A grid without ffmpeg must fail as decode_unavailable; got {decoded.DecodePath} {decoded.WarningType}.");
      }

      Require(missing.Executables.Count == 0, $"No tool may run for a grid without ffmpeg; ran {string.Join(", ", missing.Executables)}.");

      var unreadable = new ScriptedToolRunner();
      var attempts = 0;
      var failure = RequireThrows<PerceptualDecodeException>(
              () => Adapter(unreadable, "test-ffmpeg").Decode<bool>(
                      new MediaDecodeRequest(grid, "heic"),
                      decoded =>
                      {
                        attempts++;
                        throw new PerceptualDecodeException("Simulated unreadable HEIF still.");
                      },
                      CancellationToken.None),
              "An unreadable ffmpeg still of a grid must fail the decode.");
      Require(attempts == 1 && unreadable.Executables.SequenceEqual(new[] { "test-ffmpeg" }), $"An unreadable grid still must not be decoded again by ImageMagick; attempts {attempts}, ran {string.Join(", ", unreadable.Executables)}: {failure.Message}");

      var singleImage = new ScriptedToolRunner { FfmpegResult = (false, "Invalid data found when processing input") };
      using (var decoded = Adapter(singleImage, "test-ffmpeg").Decode(new MediaDecodeRequest(single, "heic"), CancellationToken.None))
      {
        Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.ImagePrep && decoded.WarningType == "decode_fallback", $"A single-image HEIC must still fall back to image preparation; got {decoded.DecodePath} {decoded.WarningType}.");
      }

      Require(Directory.GetFileSystemEntries(root).Length == 0, "Failed grid decodes must leave no workspaces.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// Multi-stream HEIC regression test (issue #332): when a HEIC contains a default=1 RGB Tile Grid
  /// stream group (small individual tiles) plus a larger untiled grayscale auxiliary matte stream,
  /// the decode plan must assemble the primary RGB Tile Grid via explicit xstack+crop (and apply
  /// irot/imir transforms) rather than letting ffmpeg pick the larger gray stream. For non-tiled
  /// HEICs, the plan must explicitly map the primary non-auxiliary RGB stream.
  /// </summary>
  private static void MultiStreamHeicSelectsPrimaryRgbTileGridNotGrayAuxiliary()
  {
    const string tiledProbeJson = """
      {
        "stream_groups": [
          {
            "index": 0,
            "id": "0x31",
            "nb_streams": 4,
            "type": "Tile Grid",
            "disposition": { "default": 1 },
            "streams": [
              { "index": 0, "codec_name": "hevc", "width": 512, "height": 512, "pix_fmt": "yuvj420p" },
              { "index": 1, "codec_name": "hevc", "width": 512, "height": 512, "pix_fmt": "yuvj420p" },
              { "index": 2, "codec_name": "hevc", "width": 512, "height": 512, "pix_fmt": "yuvj420p" },
              { "index": 3, "codec_name": "hevc", "width": 512, "height": 512, "pix_fmt": "yuvj420p" }
            ],
            "components": [
              {
                "nb_tiles": 4,
                "coded_width": 1024,
                "coded_height": 1024,
                "horizontal_offset": 0,
                "vertical_offset": 0,
                "width": 1000,
                "height": 750,
                "subcomponents": [
                  { "stream_index": 0, "tile_horizontal_offset": 0, "tile_vertical_offset": 0 },
                  { "stream_index": 1, "tile_horizontal_offset": 512, "tile_vertical_offset": 0 },
                  { "stream_index": 2, "tile_horizontal_offset": 0, "tile_vertical_offset": 512 },
                  { "stream_index": 3, "tile_horizontal_offset": 512, "tile_vertical_offset": 512 }
                ]
              }
            ]
          },
          {
            "index": 1,
            "id": "0x3e",
            "nb_streams": 1,
            "type": "Tile Grid",
            "disposition": { "default": 0 },
            "streams": [
              { "index": 90, "codec_name": "hevc", "width": 2016, "height": 1512, "pix_fmt": "gray" }
            ],
            "components": [
              {
                "nb_tiles": 1,
                "coded_width": 2016,
                "coded_height": 1512,
                "horizontal_offset": 0,
                "vertical_offset": 0,
                "width": 2016,
                "height": 1512,
                "subcomponents": [
                  { "stream_index": 0, "tile_horizontal_offset": 0, "tile_vertical_offset": 0 }
                ]
              }
            ]
          }
        ],
        "streams": [
          { "index": 0, "codec_type": "video", "width": 512, "height": 512, "pix_fmt": "yuvj420p", "disposition": { "default": 0, "dependent": 0 } },
          { "index": 91, "codec_type": "video", "width": 2016, "height": 1512, "pix_fmt": "gray", "disposition": { "default": 0, "dependent": 0 } }
        ]
      }
      """;

    var gridPlan = ProductionMediaDecodeAdapter.ParseHeifDecodePlan(tiledProbeJson, primaryIsGrid: true);
    Require(gridPlan is not null, "A tiled HEIC probe must yield a decode plan.");
    Require(gridPlan!.ExpectsColor, "The primary RGB tile grid must expect color output.");
    Require((gridPlan.ExpectedWidth, gridPlan.ExpectedHeight) == (1000, 750), $"Expected 1000x750 grid dimensions; got {gridPlan.ExpectedWidth}x{gridPlan.ExpectedHeight}.");
    Require(gridPlan.MapSpecifier == "[out]", $"A tiled HEIC plan must map [out]; got {gridPlan.MapSpecifier}.");
    Require(gridPlan.FilterComplex == "[0:0][0:1][0:2][0:3]xstack=inputs=4:layout=0_0|512_0|0_512|512_512[grid];[grid]crop=1000:750:0:0[out]", $"Unexpected filtergraph: {gridPlan.FilterComplex}");
    Require(!gridPlan.FilterComplex!.Contains("91", StringComparison.Ordinal) && !gridPlan.FilterComplex.Contains("90", StringComparison.Ordinal), "The primary grid plan must never reference auxiliary gray streams.");

    var rotatedPlan = ProductionMediaDecodeAdapter.ParseHeifDecodePlan(tiledProbeJson, primaryIsGrid: true, rotationAngle: 3, mirrorAxis: 1);
    Require(rotatedPlan is not null, "A rotated tiled HEIC probe must yield a decode plan.");
    Require((rotatedPlan!.ExpectedWidth, rotatedPlan.ExpectedHeight) == (750, 1000), $"A 270-degree CCW rotated grid must swap dimensions to 750x1000; got {rotatedPlan.ExpectedWidth}x{rotatedPlan.ExpectedHeight}.");
    Require(rotatedPlan.FilterComplex!.EndsWith("crop=1000:750:0:0,transpose=1,hflip[out]", StringComparison.Ordinal), $"Unexpected rotated/mirrored filtergraph: {rotatedPlan.FilterComplex}");

    const string singleProbeJson = """
      {
        "streams": [
          { "index": 0, "codec_type": "video", "width": 2016, "height": 1512, "pix_fmt": "gray", "disposition": { "default": 0, "dependent": 0 } },
          { "index": 1, "codec_type": "video", "width": 1280, "height": 854, "pix_fmt": "yuv420p", "disposition": { "default": 0, "dependent": 1 } },
          { "index": 2, "codec_type": "video", "width": 1280, "height": 854, "pix_fmt": "yuvj420p", "disposition": { "default": 1, "dependent": 0 } }
        ]
      }
      """;
    var singlePlan = ProductionMediaDecodeAdapter.ParseHeifDecodePlan(singleProbeJson, primaryIsGrid: false);
    Require(singlePlan is not null, "A non-tiled HEIC probe must yield a decode plan.");
    Require(singlePlan!.FilterComplex is null && singlePlan.MapSpecifier == "0:2", $"A non-tiled HEIC must explicitly map the default non-gray non-dependent stream 0:2; got {singlePlan.MapSpecifier}.");
    Require(singlePlan.ExpectsColor && (singlePlan.ExpectedWidth, singlePlan.ExpectedHeight) == (1280, 854), "The single-stream plan must record color and primary dimensions.");

    var args = ProductionMediaDecodeAdapter.HeifDecodeArguments("input.heic", "output.png", gridPlan);
    Require(args.Contains("-filter_complex") && args.Contains(gridPlan.FilterComplex!) && args.Contains("-map") && args.Contains("[out]"), "HeifDecodeArguments must include -filter_complex and -map from the plan.");
  }

  private static void ValidateHeifOutputRejectsGrayscaleAndMismatchedDimensions()
  {
    var root = CreateTempRoot("minnex-heif-guardrail");
    try
    {
      var grayPath = Path.Combine(root, "gray.png");
      using (var gray = Image.Black(1000, 750, bands: 1))
      {
        gray.Pngsave(grayPath);
      }

      var wrongSizePath = Path.Combine(root, "wrong-size.png");
      using (var wrongSize = Image.Black(512, 512, bands: 3))
      {
        wrongSize.Pngsave(wrongSizePath);
      }

      var rgbPath = Path.Combine(root, "rgb.png");
      using (var rgb = Image.Black(1000, 750, bands: 3))
      {
        rgb.Pngsave(rgbPath);
      }

      var rgbRotatedPath = Path.Combine(root, "rgb-rot.png");
      using (var rgbRot = Image.Black(750, 1000, bands: 3))
      {
        rgbRot.Pngsave(rgbRotatedPath);
      }

      var plan = new ProductionMediaDecodeAdapter.HeifDecodePlan("[0:0]xstack[out]", "[out]", ExpectsColor: true, ExpectedWidth: 1000, ExpectedHeight: 750);
      var container = new HeifContainer(new HashSet<string>(StringComparer.Ordinal) { "heic" }, PrimaryIccProfile: null, PrimaryIsGrid: true, PrimaryWidth: 1000, PrimaryHeight: 750);

      var grayError = ProductionMediaDecodeAdapter.ValidateHeifOutput(grayPath, container, plan);
      Require(grayError is not null && grayError.Contains("grayscale", StringComparison.OrdinalIgnoreCase), $"Guardrail must reject grayscale output for a color primary image; got '{grayError}'.");

      var sizeError = ProductionMediaDecodeAdapter.ValidateHeifOutput(wrongSizePath, container, plan);
      Require(sizeError is not null && sizeError.Contains("512x512", StringComparison.Ordinal), $"Guardrail must reject mismatched dimensions; got '{sizeError}'.");

      Require(ProductionMediaDecodeAdapter.ValidateHeifOutput(rgbPath, container, plan) is null, "Guardrail must accept full-color RGB output at primary dimensions.");
      Require(ProductionMediaDecodeAdapter.ValidateHeifOutput(rgbRotatedPath, container, plan) is null, "Guardrail must accept rotated full-color RGB output at swapped primary dimensions.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void ValidateHeifOutputAllowsOnePixelYuv420RoundingOnOddDimensions()
  {
    var root = CreateTempRoot("minnex-heif-odd-yuv420");
    try
    {
      string SaveRgb(string name, int w, int h)
      {
        var path = Path.Combine(root, name);
        using var img = Image.Black(w, h, bands: 3);
        img.Pngsave(path);
        return path;
      }

      // Odd width 2995x2358 -> YUV 4:2:0 decodes to 2994x2358 (expected - 1 on odd width).
      var oddWidthPlan = new ProductionMediaDecodeAdapter.HeifDecodePlan(null, "0:v:0", ExpectsColor: true, ExpectedWidth: 2995, ExpectedHeight: 2358);
      var oddWidthContainer = new HeifContainer(new HashSet<string>(StringComparer.Ordinal) { "heic" }, PrimaryIccProfile: null, PrimaryIsGrid: false, PrimaryWidth: 2995, PrimaryHeight: 2358);
      Require(ProductionMediaDecodeAdapter.ValidateHeifOutput(SaveRgb("odd-w-rounded.png", 2994, 2358), oddWidthContainer, oddWidthPlan) is null, "Odd width rounded down by 1px for YUV 4:2:0 must pass.");
      Require(ProductionMediaDecodeAdapter.ValidateHeifOutput(SaveRgb("odd-w-rotated-rounded.png", 2358, 2994), oddWidthContainer, oddWidthPlan) is null, "Rotated odd width rounded down by 1px for YUV 4:2:0 must pass.");
      Require(ProductionMediaDecodeAdapter.ValidateHeifOutput(SaveRgb("odd-w-too-small.png", 2993, 2358), oddWidthContainer, oddWidthPlan) is not null, "Odd width off by 2px must still be rejected.");
      Require(ProductionMediaDecodeAdapter.ValidateHeifOutput(SaveRgb("even-h-rounded.png", 2995, 2357), oddWidthContainer, oddWidthPlan) is not null, "Even height reduced by 1px must still be rejected.");

      // Odd height 1320x1987 -> YUV 4:2:0 decodes to 1320x1986 (expected - 1 on odd height).
      var oddHeightPlan = new ProductionMediaDecodeAdapter.HeifDecodePlan(null, "0:v:0", ExpectsColor: true, ExpectedWidth: 1320, ExpectedHeight: 1987);
      var oddHeightContainer = new HeifContainer(new HashSet<string>(StringComparer.Ordinal) { "heic" }, PrimaryIccProfile: null, PrimaryIsGrid: false, PrimaryWidth: 1320, PrimaryHeight: 1987);
      Require(ProductionMediaDecodeAdapter.ValidateHeifOutput(SaveRgb("odd-h-rounded.png", 1320, 1986), oddHeightContainer, oddHeightPlan) is null, "Odd height rounded down by 1px for YUV 4:2:0 must pass.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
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

  /// <summary>
  /// The mean grayscale difference of <paramref name="still"/> and a reference picture, both shrunk
  /// to 24x32, and the difference when the still is turned half way, for scale.
  /// </summary>
  private static (double Matching, double Turned) GrayDifferences(Image still, string referencePath)
  {
    using var reference = Image.NewFromFile(referencePath, access: Enums.Access.Random);
    using var a = Gray(still);
    using var b = Gray(reference);
    using var turned = a.Rot180();
    return (Difference(a, b), Difference(turned, b));

    static Image Gray(Image image)
    {
      using var small = image.ThumbnailImage(24, height: 32, size: Enums.Size.Force);
      using var gray = small.Colourspace(Enums.Interpretation.Bw);
      return gray.ExtractBand(0).Cast(Enums.BandFormat.Float);
    }

    static double Difference(Image left, Image right)
    {
      using var delta = left - right;
      using var absolute = delta.Abs();
      return absolute.Avg();
    }
  }

  private static void RunFfmpeg(params string[] arguments)
  {
    var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var error = process.StandardError.ReadToEnd();
    process.WaitForExit();
    Require(process.ExitCode == 0, $"ffmpeg failed: {error}");
  }

  private static string CorpusPath(string repoRoot, string profile, string relativePath)
  {
    var path = Path.Combine(repoRoot, "testdata", "corpora", profile, relativePath.Replace('/', Path.DirectorySeparatorChar));
    Require(File.Exists(path), $"Decode fixture must be materialized: {relativePath}.");
    return path;
  }

  private static string CreateTempRoot(string prefix) =>
          Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}")).FullName;

  /// <summary>Finds the scripted test-ffmpeg and test-magick tools and nothing else.</summary>
  private static MetadataToolLocator TestToolLocator() =>
          new(
                  new VersionProcessLauncher(),
                  getEnvironmentVariable: _ => string.Empty,
                  fileExists: path => path.EndsWith("test-ffmpeg", StringComparison.Ordinal) || path.EndsWith("test-magick", StringComparison.Ordinal),
                  isWindows: false,
                  bundledToolsRoot: "/minnex-tools");

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>Stands in for ffmpeg and ImageMagick: records each run and writes a 64x48 PNG as its output.</summary>
  private sealed class ScriptedToolRunner : IPerceptualToolProcessRunner
  {
    public (bool Success, string? Error) FfmpegResult { get; init; } = (true, null);

    public List<string> Executables { get; } = new();

    public IReadOnlyList<string>? FfmpegArguments { get; private set; }

    public IReadOnlyList<string>? MagickArguments { get; private set; }

    public (bool Success, string? Error) Run(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
      var name = Path.GetFileName(executable);
      Executables.Add(name);
      var result = (Success: true, Error: (string?)null);
      if (name == "test-ffmpeg")
      {
        FfmpegArguments = arguments.ToArray();
        result = FfmpegResult;
      }
      else if (name == "test-magick")
      {
        MagickArguments = arguments.ToArray();
      }

      if (result.Success)
      {
        using var proxy = Image.Black(64, 48, bands: 3);
        proxy.Pngsave(arguments[^1]);
      }

      return result;
    }

    public bool CaptureBinary(string executable, IReadOnlyList<string> arguments, string outputPath, long maximumBytes, CancellationToken cancellationToken, string? standardInput = null) => false;
  }

  private sealed class VersionProcessLauncher : IExternalProcessLauncher
  {
    public IExternalToolProcess Launch(ExternalToolProcessStartInfo startInfo) => new VersionProcess();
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
      return "test tool 1.0";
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
