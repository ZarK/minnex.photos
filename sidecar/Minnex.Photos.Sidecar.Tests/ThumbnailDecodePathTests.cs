using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;

internal static class ThumbnailDecodePathTests
{
  private static readonly string[] ProfileIds = { "standard", "extended-formats", "realworld", "video", "negative" };

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static void Run(string repoRoot)
  {
    ThumbnailAndVisualIdentityPathNamesCannotDrift();
    SharedFamilyRoutingMatchesVisualIdentity();
    ProductionStillJpegUsesLibvipsWithoutExternalProcess(repoRoot);
    ManifestsLockDecodePathsAndFailureCategories(repoRoot);
    HeifThumbnailsRerunThroughImagePrepWhenTheStillIsUnreadable(repoRoot);
    StillsGoToTheDecoderThatReadsThem(repoRoot);
    UprightProxyOfARotatedSourceIsNotRotatedAgain();
    DecodedStillReportsItsOwnHeaderDimensions();
    LongPathJpegEncodesEveryTier(repoRoot);
    ThumbnailOrientationComesFromIfd0Only();
    StartupSweepDeletesOnlyStaleDecodeWorkspaces();
    TiersOfProfiledAndCmykSourcesAreSrgbWhileTheHashViewIsUnchanged();
    TiersOfAProfiledFloatScrgbSourceShowItsColours();
    OnlySourceAndHashViewFailuresAreStillDecodeFailures();
  }

  private static void ThumbnailAndVisualIdentityPathNamesCannotDrift()
  {
    var pairs = new (FingerprintDecodePath Path, string Thumbnail)[]
    {
      (FingerprintDecodePath.LibvipsStill, ThumbnailDecodePaths.LibvipsStill),
      (FingerprintDecodePath.LibvipsHeic, ThumbnailDecodePaths.LibvipsHeic),
      (FingerprintDecodePath.FfmpegHeif, ThumbnailDecodePaths.FfmpegHeif),
      (FingerprintDecodePath.RawPreview, ThumbnailDecodePaths.RawPreview),
      (FingerprintDecodePath.RawFull, ThumbnailDecodePaths.RawFull),
      (FingerprintDecodePath.ImagePrep, ThumbnailDecodePaths.ImagePrep),
      (FingerprintDecodePath.FfmpegKeyframe, ThumbnailDecodePaths.FfmpegKeyframe),
    };

    foreach (var (path, thumbnail) in pairs)
    {
      Require(
              thumbnail == FingerprintStorageValues.FormatDecodePath(path),
              $"Thumbnail path '{thumbnail}' drifted from visual identity '{FingerprintStorageValues.FormatDecodePath(path)}'.");
    }

    Require(
            FingerprintStorageValues.FormatDecodePath(FingerprintDecodePath.None) == "none",
            "The unused visual-identity none path must stay out of thumbnail success vocabulary.");
  }

  private static void SharedFamilyRoutingMatchesVisualIdentity()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var settings = MediaDecodeSettings.CreateDefault();
    var cases = new (string Format, FingerprintDecodePath Path)[]
    {
      ("jpg", FingerprintDecodePath.LibvipsStill),
      ("jpeg", FingerprintDecodePath.LibvipsStill),
      ("png", FingerprintDecodePath.LibvipsStill),
      ("webp", FingerprintDecodePath.LibvipsStill),
      ("tif", FingerprintDecodePath.LibvipsStill),
      ("bmp", FingerprintDecodePath.ImagePrep),
      ("gif", FingerprintDecodePath.LibvipsStill),
      ("apng", FingerprintDecodePath.LibvipsStill),
      ("jp2", FingerprintDecodePath.ImagePrep),
      ("jpc", FingerprintDecodePath.ImagePrep),
      ("jxl", FingerprintDecodePath.ImagePrep),
      ("avif", FingerprintDecodePath.LibvipsStill),
      ("heic", FingerprintDecodePath.FfmpegHeif),
      ("heif", FingerprintDecodePath.FfmpegHeif),
      ("cr2", FingerprintDecodePath.RawPreview),
      ("dng", FingerprintDecodePath.RawPreview),
      ("gpr", FingerprintDecodePath.RawPreview),
      ("svg", FingerprintDecodePath.LibvipsStill),
      ("xcf", FingerprintDecodePath.ImagePrep),
      ("psd", FingerprintDecodePath.ImagePrep),
      ("mp4", FingerprintDecodePath.FfmpegKeyframe),
      ("webm", FingerprintDecodePath.FfmpegKeyframe),
    };

    foreach (var testCase in cases)
    {
      var classification = catalog.Classify(testCase.Format);
      Require(classification is not null, $"Catalog must classify '{testCase.Format}'.");
      var routed = MediaDecodeFixtureAdapter.Route(testCase.Format, classification!, settings);
      Require(routed.Path == testCase.Path, $"Shared routing for '{testCase.Format}' produced {routed.Path}, expected {testCase.Path}.");
    }

    var rawFull = MediaDecodeFixtureAdapter.Route("cr2", catalog.Classify("cr2")!, new MediaDecodeSettings(RawPreferEmbeddedPreview: false));
    Require(rawFull.Path == FingerprintDecodePath.RawFull && rawFull.WarningType == "decode_fallback", "Disabling RAW preview preference must select raw-full with fallback evidence.");
  }

  private static void ProductionStillJpegUsesLibvipsWithoutExternalProcess(string repoRoot)
  {
    var path = Path.Combine(repoRoot, "testdata", "corpora", "standard", "photos", "coco_2017", "val2017", "000000540502.jpg");
    Require(File.Exists(path), "Standard JPEG fixture must be materialized for production decode.");
    using var decoded = new ProductionMediaDecodeAdapter().Decode(
            new MediaDecodeRequest(path, "jpg"),
            CancellationToken.None);
    Require(decoded.Success, $"Production JPEG decode failed: {decoded.Message}");
    Require(decoded.DecodePath == FingerprintDecodePath.LibvipsStill, "Production JPEG decode must use libvips-still.");
    Require(decoded.StillImagePath == path, "Production JPEG decode must read the source itself, with no proxy still.");
  }

  private static void HeifThumbnailsRerunThroughImagePrepWhenTheStillIsUnreadable(string repoRoot)
  {
    var root = CreateTempRoot("minnex-heic-thumbnails");
    try
    {
      var fixture = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "libheif", "examples", "example.heic");
      Require(File.Exists(fixture), "The libheif example HEIC must be materialized for thumbnail decode.");
      var fixtureTiers = new ProductionMediaDecodeAdapter().Decode(
              new MediaDecodeRequest(fixture, "heic", FallbackWidth: 400, FallbackHeight: 300),
              decoded => EncodeTiers(decoded, Path.Combine(root, "fixture")),
              CancellationToken.None);
      Require(
              fixtureTiers.Count == ThumbnailTiers.DefaultEnabled.Count && fixtureTiers.All(file => File.Exists(file.FilePath) && file.FileSizeBytes > 0),
              "Every thumbnail tier of the libheif example HEIC must encode.");

      // The stand-in tools write a still for both ffmpeg and ImageMagick; the consumer cannot read
      // the ffmpeg one.
      var unreadable = Path.Combine(root, "unreadable.heic");
      File.WriteAllText(unreadable, "this HEIC container cannot be read");
      var runner = new ProxyRenderingToolRunner(64, 48);
      var adapter = new ProductionMediaDecodeAdapter(
              new MediaDecodeToolOptions(MagickPath: HelperPath(), FfmpegPath: HelperPath()),
              formatCatalog: null,
              locator: null,
              runner);
      var attempts = new List<(FingerprintDecodePath Path, string? WarningType, int? Width, int? Height)>();
      var tiers = adapter.Decode(
              new MediaDecodeRequest(unreadable, "heic", FallbackWidth: 4000, FallbackHeight: 3000),
              decoded =>
              {
                attempts.Add((decoded.DecodePath, decoded.WarningType, decoded.Width, decoded.Height));
                if (decoded.DecodePath == FingerprintDecodePath.FfmpegHeif)
                {
                  throw new PerceptualDecodeException("Simulated unreadable HEIF still.");
                }

                return EncodeTiers(decoded, Path.Combine(root, "forced"));
              },
              CancellationToken.None);

      Require(attempts.Count == 2 && runner.Calls == 2, $"An unreadable HEIF still must rerun the consumer once on the image-prep proxy; attempts {attempts.Count}, tool runs {runner.Calls}.");
      Require(attempts[0].Path == FingerprintDecodePath.FfmpegHeif, "The first consumer attempt must receive the ffmpeg HEIF still.");
      Require(
              attempts[1] == (FingerprintDecodePath.ImagePrep, "decode_fallback", 64, 48),
              $"The rerun must report image-prep, decode_fallback and the proxy header dimensions; got {attempts[1]}.");
      Require(tiers.Count == ThumbnailTiers.DefaultEnabled.Count && tiers.All(file => File.Exists(file.FilePath)), "The image-prep rerun must encode every thumbnail tier.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// The bundled libvips has no JPEG XL, JPEG 2000 or BMP loader, so those stills go straight to
  /// image preparation: one tool run and no failed libvips open first. SVG is read by libvips. A
  /// still of a libvips format that libvips cannot read, such as a TIFF or a JPEG, is decoded again
  /// through image preparation.
  /// </summary>
  private static void StillsGoToTheDecoderThatReadsThem(string repoRoot)
  {
    var root = CreateTempRoot("minnex-still-routing");
    try
    {
      var corpus = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos");
      var svgFixture = Path.Combine(corpus, "imagemagick", "tests", "input_svg_gradient_transform.svg");
      Require(File.Exists(svgFixture), "The corpus SVG must be materialized.");
      var (svgPath, svgSize, svgTiers) = new ProductionMediaDecodeAdapter().Decode(
              new MediaDecodeRequest(svgFixture, "svg"),
              decoded => (decoded.DecodePath, (decoded.Width, decoded.Height), EncodeTiers(decoded, Path.Combine(root, "svg"))),
              CancellationToken.None);
      Require(svgPath == FingerprintDecodePath.LibvipsStill && svgSize == (100, 100), $"The corpus SVG must be read by libvips at 100x100; got {svgPath} {svgSize}.");
      Require(svgTiers.Count == ThumbnailTiers.DefaultEnabled.Count, "Every tier of the corpus SVG must encode.");

      var runner = new ProxyRenderingToolRunner(64, 48);
      var adapter = new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(MagickPath: HelperPath()), formatCatalog: null, locator: null, runner);
      foreach (var format in new[] { "jxl", "jp2", "j2k", "jpc", "bmp", "ico" })
      {
        var source = Path.Combine(root, $"picture.{format}");
        File.WriteAllText(source, "read by the image-preparation stand-in");
        var calls = runner.Calls;
        var attempts = new List<(FingerprintDecodePath Path, string? WarningType)>();
        var tiers = adapter.Decode(
                new MediaDecodeRequest(source, format, FallbackWidth: 400, FallbackHeight: 300),
                decoded =>
                {
                  attempts.Add((decoded.DecodePath, decoded.WarningType));
                  return EncodeTiers(decoded, Path.Combine(root, format));
                },
                CancellationToken.None);
        Require(
                attempts.SequenceEqual(new[] { (FingerprintDecodePath.ImagePrep, (string?)null) }) && runner.Calls == calls + 1,
                $"A {format} still must go straight to image preparation with one tool run; attempts {string.Join(", ", attempts)}, tool runs {runner.Calls - calls}.");
        Require(tiers.Count == ThumbnailTiers.DefaultEnabled.Count, $"Every tier of the {format} proxy must encode.");
      }

      foreach (var format in new[] { "tif", "jpg" })
      {
        var unreadable = Path.Combine(root, $"unreadable.{format}");
        File.WriteAllText(unreadable, "this still cannot be read by libvips");
        var calls = runner.Calls;
        var attempts = new List<(FingerprintDecodePath Path, string? WarningType)>();
        adapter.Decode(
                new MediaDecodeRequest(unreadable, format, FallbackWidth: 400, FallbackHeight: 300),
                decoded =>
                {
                  attempts.Add((decoded.DecodePath, decoded.WarningType));
                  return EncodeTiers(decoded, Path.Combine(root, $"unreadable-{format}"));
                },
                CancellationToken.None);
        Require(
                attempts.SequenceEqual(new[] { (FingerprintDecodePath.LibvipsStill, (string?)null), (FingerprintDecodePath.ImagePrep, "decode_fallback") }) && runner.Calls == calls + 1,
                $"An unreadable {format} still must rerun once on the image-prep proxy; attempts {string.Join(", ", attempts)}, tool runs {runner.Calls - calls}.");
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void UprightProxyOfARotatedSourceIsNotRotatedAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var source = Path.Combine(database.Root, "photos", "rotated.heic");
    Directory.CreateDirectory(Path.GetDirectoryName(source)!);
    File.WriteAllText(source, "this HEIC container cannot be read by libvips");

    // Metadata records the landscape sensor size and EXIF orientation 6 (rotate 90 degrees
    // clockwise); the image-prep proxy is rendered auto-oriented, so it is already upright portrait.
    ThumbnailTestSupport.SeedLibraryItem(database.Path, "media_rotated", source, 4032, 3024, orientation: 6);
    // ffmpeg is missing, so ImageMagick renders the HEIC.
    var adapter = new ProductionMediaDecodeAdapter(
            new MediaDecodeToolOptions(MagickPath: HelperPath(), FfmpegPath: Path.Combine(database.Root, "missing", "ffmpeg.exe")),
            formatCatalog: null,
            locator: null,
            new ProxyRenderingToolRunner(300, 400));
    var executor = ThumbnailTestSupport.CreateExecutor(database, decoder: adapter, encoder: new ThumbnailArtifactFiles());

    var result = PipelineEngineTestSupport.RunLaneBatch(
            executor,
            database.Path,
            "job_thumbnails",
            "subtask_thumbs",
            PipelineReferenceStages.GenerateThumbnailsStageId,
            new[] { new PipelineWorkItem("item_rotated", 0, FilePath: null, DiscoveredFileId: null, "media_rotated") },
            JsonDocument.Parse("{}").RootElement.Clone()).Single().Result;

    Require(result.Success, $"The upright proxy must encode every tier: {result.ErrorMessage}");
    Require(result.OutputFields![PipelineReferenceStages.DecodePathUsedField.Value] == ThumbnailDecodePaths.ImagePrep, "The item must be encoded from the image-prep proxy.");
    var aspectRatio = double.Parse(result.OutputFields[PipelineReferenceStages.AspectRatioField.Value], CultureInfo.InvariantCulture);
    Require(Math.Abs(aspectRatio - 0.75) < 0.000001, $"An upright portrait proxy must keep its portrait aspect ratio; got {aspectRatio}.");
    Require(Math.Abs(ThumbnailTestSupport.Scalar<double>(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_rotated';") - 0.75) < 0.000001, "The stored aspect ratio must be portrait.");

    using var small = Image.NewFromFile(
            ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_rotated", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat),
            access: Enums.Access.Random,
            failOn: Enums.FailOn.Error);
    Require((small.Width, small.Height) == (192, 256), $"The small tier must be upright portrait; got {small.Width}x{small.Height}.");
    Require(small.Getpoint(10, 10)[0] > 200 && small.Getpoint(small.Width - 10, 10)[0] < 50, "The proxy's top-left marker must stay at the top left of the tier.");

    var warning = result.Warnings!.Single(item => item.WarningType == "decode_fallback");
    Require(warning.Message == "Thumbnail decoding reported decode_fallback.", $"The warning message must be stable text; got '{warning.Message}'.");
    Require(JsonSerializer.Serialize(warning.Details).Contains("rotated.heic", StringComparison.Ordinal), "The source path must go into the warning details.");
  }

  private static void DecodedStillReportsItsOwnHeaderDimensions()
  {
    var root = CreateTempRoot("minnex-decoded-dimensions");
    try
    {
      var png = Path.Combine(root, "generated.png");
      using (var image = Image.Black(40, 30, bands: 3))
      {
        image.Pngsave(png);
      }

      var adapter = new ProductionMediaDecodeAdapter();
      using var withoutMetadata = adapter.Decode(new MediaDecodeRequest(png, "png"), CancellationToken.None);
      Require(withoutMetadata.Success && withoutMetadata.Width == 40 && withoutMetadata.Height == 30, $"A PNG without metadata dimensions must report its decoded 40x30 header; got {withoutMetadata.Width}x{withoutMetadata.Height}.");
      using var staleMetadata = adapter.Decode(new MediaDecodeRequest(png, "png", FallbackWidth: 1, FallbackHeight: 1), CancellationToken.None);
      Require(staleMetadata.Width == 40 && staleMetadata.Height == 30, "Decoded header dimensions must win over metadata dimensions.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void LongPathJpegEncodesEveryTier(string repoRoot)
  {
    var root = CreateTempRoot("minnex-long-path");
    try
    {
      var directory = root;
      while (directory.Length < LibvipsRuntime.WindowsMaxPathLength + 20)
      {
        directory = Path.Combine(directory, new string('d', 48));
      }

      Directory.CreateDirectory(directory);
      var source = Path.Combine(directory, "long-path-source.jpg");
      File.Copy(Path.Combine(repoRoot, "testdata", "corpora", "standard", "photos", "coco_2017", "val2017", "000000540502.jpg"), source);
      Require(source.Length >= LibvipsRuntime.WindowsMaxPathLength, "The long-path fixture must exceed the Windows MAX_PATH length.");

      var tiers = new ProductionMediaDecodeAdapter().Decode(
              new MediaDecodeRequest(source, "jpg"),
              decoded =>
              {
                Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.LibvipsStill, $"A long-path JPEG must decode through libvips: {decoded.Message}");
                Require(decoded.Width > 0 && decoded.Height > 0, "A long-path JPEG must report its decoded dimensions.");
                return EncodeTiers(decoded, Path.Combine(root, "cache"));
              },
              CancellationToken.None);
      Require(tiers.Count == ThumbnailTiers.DefaultEnabled.Count && tiers.All(file => File.Exists(file.FilePath) && file.FileSizeBytes > 0), "A long-path JPEG must encode every thumbnail tier.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// Runs real exiftool extraction, resolution and thumbnail generation on landscape JPEGs whose
  /// Orientation sits in IFD0, in IFD1 (the embedded thumbnail's directory) or in both. Only the IFD0
  /// tag may turn the thumbnail, exactly as the libvips autorotate does.
  /// </summary>
  private static void ThumbnailOrientationComesFromIfd0Only()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var photos = Path.Combine(database.Root, "photos");
    Directory.CreateDirectory(photos);
    var cases = new (string Name, int? Ifd0, int? Ifd1, int? ExpectedOrientation)[]
    {
      ("ifd1_only", null, 6, null),
      ("ifd0_upright_ifd1_rotated", 1, 6, 1),
      ("ifd0_rotated", 6, null, 6),
    };
    foreach (var (name, ifd0, ifd1, _) in cases)
    {
      WriteLandscapeJpegWithExif(Path.Combine(photos, $"{name}.jpg"), ifd0, ifd1);
    }

    var items = SeedDiscoveredFiles(database.Path, photos, cases.Select(item => item.Name).ToArray());
    using var noJobParams = JsonDocument.Parse("{}");
    var extraction = PipelineEngineTestSupport.RunLaneBatch(
            new MetadataExtractionStageExecutor(database.Path, () => ThumbnailTestSupport.TestNow),
            database.Path,
            "job_orientation",
            "subtask_extraction",
            PipelineReferenceStages.MetadataExtractionStageId,
            items,
            noJobParams.RootElement);
    Require(extraction.All(result => result.Result.Success), $"Real exiftool extraction must succeed: {string.Join(" | ", extraction.Select(result => result.Result.ErrorMessage))}");
    var resolved = PipelineEngineTestSupport.RunLaneBatch(
            new ResolveMetadataStageExecutor(database.Path, () => ThumbnailTestSupport.TestNow),
            database.Path,
            "job_orientation",
            "subtask_resolve",
            PipelineReferenceStages.ResolveMetadataStageId,
            items,
            noJobParams.RootElement);
    var executor = ThumbnailTestSupport.CreateExecutor(database, decoder: new ProductionMediaDecodeAdapter(), encoder: new ThumbnailArtifactFiles());

    foreach (var (name, _, _, expectedOrientation) in cases)
    {
      var mediaId = resolved.Single(result => result.ItemId == $"item_{name}").Result.MinnexItemId
              ?? throw new InvalidOperationException($"Resolution must name the minnex item of {name}.");
      var stored = ThumbnailTestSupport.ScalarOrNull(database.Path, $"SELECT orientation FROM minnex_items WHERE id = '{mediaId}';");
      int? orientation = stored is null or DBNull ? null : Convert.ToInt32(stored, CultureInfo.InvariantCulture);
      Require(
              orientation == expectedOrientation,
              $"{name}: the resolved orientation must come from IFD0 only; expected {expectedOrientation?.ToString(CultureInfo.InvariantCulture) ?? "none"}, got {orientation?.ToString(CultureInfo.InvariantCulture) ?? "none"}.");

      var thumbnail = ThumbnailTestSupport.RunItem(executor, database, mediaId);
      Require(thumbnail?.Success == true, $"{name}: the thumbnail must encode: {thumbnail?.ErrorMessage}");
      using var autorotated = Image.NewFromFile(Path.Combine(photos, $"{name}.jpg"), access: Enums.Access.Random).Autorot();
      using var small = Image.NewFromFile(
              ThumbnailPaths.AbsoluteFile(database.CacheRoot, ThumbnailTestSupport.Scalar<string>(database.Path, $"SELECT shown_revision_id FROM minnex_items WHERE id = '{mediaId}';"), ThumbnailTiers.Small, ThumbnailTiers.JpegFormat),
              access: Enums.Access.Random,
              failOn: Enums.FailOn.Error);
      Require(
              (small.Width, small.Height) == (autorotated.Width, autorotated.Height),
              $"{name}: the thumbnail must have the libvips autorotate shape {autorotated.Width}x{autorotated.Height}; got {small.Width}x{small.Height}.");
      Require(
              IsWhite(small, 4, 4) == IsWhite(autorotated, 4, 4) && IsWhite(small, small.Width - 5, 4) == IsWhite(autorotated, autorotated.Width - 5, 4),
              $"{name}: the thumbnail must turn the marker the way the libvips autorotate does.");
      if (expectedOrientation is null or 1)
      {
        Require(small.Width > small.Height && IsWhite(small, 4, 4), $"{name}: the thumbnail must stay upright, landscape with the marker at the top left.");
      }
    }
  }

  private static bool IsWhite(Image image, int x, int y) => image.Getpoint(x, y)[0] > 200;

  /// <summary>
  /// Writes a 96x64 black JPEG with a white marker at the top left, and an EXIF segment whose
  /// Orientation is in IFD0, in IFD1 or in both.
  /// </summary>
  private static void WriteLandscapeJpegWithExif(string path, int? ifd0Orientation, int? ifd1Orientation)
  {
    const int width = 96;
    const int height = 64;
    var pixels = new byte[width * height * 3];
    for (var y = 0; y < 24; y++)
    {
      Array.Fill(pixels, byte.MaxValue, y * width * 3, 24 * 3);
    }

    byte[] jpeg;
    using (var image = Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar))
    {
      jpeg = image.JpegsaveBuffer(q: 95, keep: Enums.ForeignKeep.None);
    }

    // A little-endian TIFF structure: IFD0 (optional Orientation, Software), then an optional IFD1
    // that holds only an Orientation.
    using var tiff = new MemoryStream();
    using (var writer = new BinaryWriter(tiff))
    {
      var ifd0Entries = ifd0Orientation is null ? 1 : 2;
      writer.Write("II*\0"u8);
      writer.Write(8u);
      writer.Write((ushort)ifd0Entries);
      if (ifd0Orientation is { } orientation0)
      {
        WriteShortEntry(writer, 0x0112, orientation0);
      }

      writer.Write((ushort)0x0131);
      writer.Write((ushort)2);
      writer.Write(4u);
      writer.Write("abc\0"u8);
      writer.Write(ifd1Orientation is null ? 0u : (uint)(8 + 2 + (12 * ifd0Entries) + 4));
      if (ifd1Orientation is { } orientation1)
      {
        writer.Write((ushort)1);
        WriteShortEntry(writer, 0x0112, orientation1);
        writer.Write(0u);
      }
    }

    var payload = "Exif\0\0"u8.ToArray().Concat(tiff.ToArray()).ToArray();
    var segmentLength = payload.Length + 2;
    var app1 = new byte[] { 0xFF, 0xE1, (byte)(segmentLength >> 8), (byte)segmentLength }.Concat(payload);
    File.WriteAllBytes(path, jpeg.Take(2).Concat(app1).Concat(jpeg.Skip(2)).ToArray());
  }

  private static void WriteShortEntry(BinaryWriter writer, ushort tag, int value)
  {
    writer.Write(tag);
    writer.Write((ushort)3);
    writer.Write(1u);
    writer.Write((ushort)value);
    writer.Write((ushort)0);
  }

  private static IReadOnlyList<PipelineWorkItem> SeedDiscoveredFiles(string databasePath, string root, IReadOnlyList<string> names)
  {
    LibraryTestRecords.EnsureJob(databasePath, "job_orientation");
    ThumbnailTestSupport.Execute(databasePath, """
            INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at)
            VALUES ('subtask_extraction', 'job_orientation', 'metadata_extraction', 'Extract Metadata', '2026-01-01T00:00:00.000Z');
            INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at)
            VALUES ('subtask_resolve', 'job_orientation', 'resolve_metadata', 'Resolve Metadata', '2026-01-01T00:00:00.000Z');
            """);
    var items = new List<PipelineWorkItem>();
    foreach (var name in names)
    {
      var path = Path.Combine(root, $"{name}.jpg");
      var file = LibraryTestRecords.AddFile(databasePath, "job_orientation", root, $"{name}.jpg", key: name, size: new FileInfo(path).Length);
      items.Add(new PipelineWorkItem($"item_{name}", items.Count, path, file.DiscoveredFileId, null));
    }

    return items;
  }

  private static void StartupSweepDeletesOnlyStaleDecodeWorkspaces()
  {
    var root = CreateTempRoot("minnex-workspace-sweep");
    try
    {
      var cutoff = DateTime.UtcNow.AddMinutes(-1);
      var stale = Path.Combine(root, "minnex-perceptual-stale");
      var live = Path.Combine(root, "minnex-perceptual-live");
      var unrelated = Path.Combine(root, "other-stale");
      foreach (var directory in new[] { stale, live, unrelated })
      {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "proxy.png"), "decoded proxy");
      }

      Directory.SetCreationTimeUtc(stale, cutoff.AddHours(-1));
      Directory.SetCreationTimeUtc(unrelated, cutoff.AddHours(-1));

      var deleted = ProductionMediaDecodeAdapter.DeleteStaleWorkspaces(root, cutoff);

      Require(deleted == 1 && !Directory.Exists(stale), "A decode workspace created before the cutoff must be deleted with its files.");
      Require(Directory.Exists(live), "A decode workspace created after the cutoff belongs to a running decode and must stay.");
      Require(Directory.Exists(unrelated), "Only decode workspaces may be deleted.");
      Require(ProductionMediaDecodeAdapter.DeleteStaleWorkspaces(Path.Combine(root, "missing"), cutoff) == 0, "A missing workspace root must delete nothing.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// A Display P3 JPEG and an untagged CMYK JPEG, both made from the same sRGB colours, must give
  /// untagged 3-band sRGB tiers that show those colours, not the raw P3 or CMYK values. The hash
  /// view must stay the source's own pixels, exactly as a separate decode sees them.
  /// </summary>
  private static void TiersOfProfiledAndCmykSourcesAreSrgbWhileTheHashViewIsUnchanged()
  {
    var root = CreateTempRoot("minnex-srgb-tiers");
    try
    {
      double[] left = { 200, 30, 40 };
      double[] right = { 40, 160, 90 };
      using var srgb = TwoColourStill(640, 480, left, right);
      using var p3 = srgb.IccTransform("p3", inputProfile: "srgb");
      using var cmykTagged = srgb.IccTransform("cmyk", inputProfile: "srgb");
      using var cmyk = cmykTagged.Mutate(image => image.Remove("icc-profile-data"));
      var cases = new (string Name, Image Still, double Tolerance)[]
      {
        // The P3 round trip is close to lossless; CMYK loses a little to its narrower gamut.
        ("display-p3.jpg", p3, 6),
        ("cmyk.jpg", cmyk, 16),
      };

      foreach (var (name, still, tolerance) in cases)
      {
        var source = Path.Combine(root, name);
        still.Jpegsave(source, q: 95);
        using (var loaded = Image.NewFromFile(source))
        {
          var sample = loaded.Getpoint(160, 240);
          var rawIsVisiblyOff = sample.Length != 3 || sample.Zip(left).Any(pair => Math.Abs(pair.First - pair.Second) > tolerance);
          Require(rawIsVisiblyOff, $"{name}: the fixture's raw pixels must differ from the sRGB colour, or the test proves nothing.");
        }

        var requests = ThumbnailTiers.DefaultEnabled
                .Select(tier =>
                {
                  var (width, height) = ThumbnailGeometry.Fit(640, 480, ThumbnailTiers.MaxDimension(tier));
                  return new ThumbnailEncodeRequest(
                          Path.Combine(root, "cache", Path.GetFileNameWithoutExtension(name), $"{tier}.jpg"),
                          tier,
                          width,
                          height,
                          ThumbnailTiers.DefaultQuality(tier),
                          ThumbnailTiers.JpegFormat,
                          source);
                })
                .ToList();
        var render = new ThumbnailArtifactFiles().EncodeAll(requests);

        foreach (var file in render.Files)
        {
          using var tier = Image.NewFromFile(file.FilePath);
          Require(tier.Bands == 3 && tier.Interpretation == Enums.Interpretation.Srgb, $"{name}: {Path.GetFileName(file.FilePath)} must be a 3-band sRGB tier; got {tier.Bands} bands, {tier.Interpretation}.");
          Require(!tier.Contains("icc-profile-data"), $"{name}: {Path.GetFileName(file.FilePath)} must carry no ICC profile.");
          foreach (var (x, expected) in new[] { (tier.Width / 4, left), (tier.Width * 3 / 4, right) })
          {
            var pixel = tier.Getpoint(x, tier.Height / 2);
            Require(
                    pixel.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) <= tolerance),
                    $"{name}: {Path.GetFileName(file.FilePath)} must show sRGB ({string.Join(",", expected)}); got ({string.Join(",", pixel)}).");
          }
        }

        using var separateStill = LibvipsRuntime.Open(source, access: Enums.Access.Random, failOn: Enums.FailOn.Error, revalidate: true);
        var separate = PerceptualPixels.From(separateStill, CancellationToken.None);
        Require(
                render.HashPixels.DhashPixels.SequenceEqual(separate.DhashPixels) && render.HashPixels.PhashPixels.SequenceEqual(separate.PhashPixels),
                $"{name}: the hash view must be the source's own pixels, not the sRGB tier view.");
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// A float scRGB TIFF (linear light, 0 to 1) that carries an ICC profile must give tiers that show
  /// its colours. An ICC transform reads float values as device values and turns such a tier black.
  /// </summary>
  private static void TiersOfAProfiledFloatScrgbSourceShowItsColours()
  {
    var root = CreateTempRoot("minnex-scrgb-tiers");
    try
    {
      double[] left = { 200, 30, 40 };
      double[] right = { 40, 160, 90 };
      using var srgb = TwoColourStill(300, 200, left, right);
      using var tagged = srgb.IccTransform("srgb", inputProfile: "srgb");
      var profile = (byte[])tagged.Get("icc-profile-data");
      using var linear = srgb.Colourspace(Enums.Interpretation.Scrgb);
      using var profiled = linear.Mutate(image => image.Set(GValue.BlobType, "icc-profile-data", profile));
      var source = Path.Combine(root, "float-scrgb.tif");
      profiled.Tiffsave(source);
      using (var loaded = Image.NewFromFile(source))
      {
        Require(
                loaded.Format == Enums.BandFormat.Float && loaded.Interpretation == Enums.Interpretation.Scrgb && loaded.Contains("icc-profile-data"),
                $"The fixture must load as float scRGB with an ICC profile, or the test proves nothing; got {loaded.Format}, {loaded.Interpretation}.");
      }

      var requests = ThumbnailTiers.DefaultEnabled
              .Select(tier =>
              {
                var (width, height) = ThumbnailGeometry.Fit(300, 200, ThumbnailTiers.MaxDimension(tier));
                return new ThumbnailEncodeRequest(
                        Path.Combine(root, "cache", $"{tier}.jpg"),
                        tier,
                        width,
                        height,
                        ThumbnailTiers.DefaultQuality(tier),
                        ThumbnailTiers.JpegFormat,
                        source);
              })
              .ToList();
      var render = new ThumbnailArtifactFiles().EncodeAll(requests);

      foreach (var file in render.Files)
      {
        using var tier = Image.NewFromFile(file.FilePath);
        Require(tier.Bands == 3 && tier.Interpretation == Enums.Interpretation.Srgb, $"{Path.GetFileName(file.FilePath)} must be a 3-band sRGB tier; got {tier.Bands} bands, {tier.Interpretation}.");
        foreach (var (x, expected) in new[] { (tier.Width / 4, left), (tier.Width * 3 / 4, right) })
        {
          var pixel = tier.Getpoint(x, tier.Height / 2);
          Require(
                  pixel.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) <= 6),
                  $"{Path.GetFileName(file.FilePath)} must show ({string.Join(",", expected)}); got ({string.Join(",", pixel)}).");
        }
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// A still that cannot be opened is a still decode failure, which sends a primary HEIC still or
  /// RAW preview to its fallback decoder. A libvips failure while the tiers are made, here a WebP
  /// tier wider than WebP allows, is not: it fails the item without changing how it is hashed.
  /// </summary>
  private static void OnlySourceAndHashViewFailuresAreStillDecodeFailures()
  {
    var root = CreateTempRoot("minnex-tier-failure");
    try
    {
      var still = Path.Combine(root, "still.jpg");
      using (var image = TwoColourStill(64, 48, new double[] { 200, 30, 40 }, new double[] { 40, 160, 90 }))
      {
        image.Jpegsave(still);
      }

      var broken = Path.Combine(root, "broken.jpg");
      File.WriteAllText(broken, "not an image");
      ThumbnailEncodeRequest Request(string source, int width, string format) =>
              new(Path.Combine(root, "cache", $"small.{format}"), ThumbnailTiers.Small, width, 12, 80, format, source);

      var unreadable = RequireThrows(() => new ThumbnailArtifactFiles().EncodeAll(new[] { Request(broken, 64, ThumbnailTiers.JpegFormat) }));
      Require(ProductionMediaDecodeAdapter.IsStillDecodeFailure(unreadable), $"A still that cannot be opened must be a still decode failure; got {unreadable}.");

      var tierFailure = RequireThrows(() => new ThumbnailArtifactFiles().EncodeAll(new[] { Request(still, 20_000, ThumbnailTiers.WebpFormat) }));
      Require(tierFailure is PipelineSchedulerException, $"A failed tier must fail the encode; got {tierFailure}.");
      Require(!ProductionMediaDecodeAdapter.IsStillDecodeFailure(tierFailure), $"A failed tier must not be a still decode failure; got {tierFailure}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static Exception RequireThrows(Action action)
  {
    try
    {
      action();
    }
    catch (Exception ex)
    {
      return ex;
    }

    throw new InvalidOperationException("The encode was expected to fail.");
  }

  private static Image TwoColourStill(int width, int height, double[] left, double[] right)
  {
    using var leftHalf = Image.Black(width / 2, height, bands: 3).NewFromImage(left);
    using var rightHalf = Image.Black(width - (width / 2), height, bands: 3).NewFromImage(right);
    using var joined = leftHalf.Join(rightHalf, Enums.Direction.Horizontal);
    return joined.Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
  }

  private static IReadOnlyList<ThumbnailEncodedFile> EncodeTiers(MediaDecodeResult decoded, string cacheDirectory)
  {
    Require(decoded.Success && decoded.StillImagePath is not null, $"Thumbnail decode failed: {decoded.Message}");
    Require(decoded.Width > 0 && decoded.Height > 0, "Thumbnail decode must provide dimensions.");
    var requests = ThumbnailTiers.DefaultEnabled
            .Select(tier =>
            {
              var (width, height) = ThumbnailGeometry.Fit(decoded.Width!.Value, decoded.Height!.Value, ThumbnailTiers.MaxDimension(tier));
              return new ThumbnailEncodeRequest(
                      Path.Combine(cacheDirectory, $"{tier}.jpg"),
                      tier,
                      width,
                      height,
                      ThumbnailTiers.DefaultQuality(tier),
                      ThumbnailTiers.JpegFormat,
                      decoded.StillImagePath!);
            })
            .ToList();
    return new ThumbnailArtifactFiles().EncodeAll(requests).Files;
  }

  private static string CreateTempRoot(string prefix)
  {
    var root = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    return root;
  }

  private static string HelperPath()
  {
    var helperName = OperatingSystem.IsWindows() ? "Minnex.Photos.Sidecar.Tests.exe" : "Minnex.Photos.Sidecar.Tests";
    var helperPath = Path.Combine(AppContext.BaseDirectory, helperName);
    Require(File.Exists(helperPath), $"Visual tool helper must exist at '{helperPath}'.");
    return helperPath;
  }

  /// <summary>
  /// Stands in for ImageMagick: renders a real PNG proxy at the output argument, black with a
  /// white marker in its top-left quarter.
  /// </summary>
  private sealed class ProxyRenderingToolRunner : IPerceptualToolProcessRunner
  {
    private readonly int width;
    private readonly int height;

    public ProxyRenderingToolRunner(int width, int height)
    {
      this.width = width;
      this.height = height;
    }

    public int Calls { get; private set; }

    public (bool Success, string? Error) Run(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
      Calls++;
      using var marker = (Image.Black(Math.Max(1, width / 4), Math.Max(1, height / 4), bands: 3) + 255).Cast(Enums.BandFormat.Uchar);
      using var proxy = marker.Embed(0, 0, width, height);
      proxy.Pngsave(arguments[^1]);
      return (true, null);
    }

    public bool CaptureBinary(string executable, IReadOnlyList<string> arguments, string outputPath, long maximumBytes, CancellationToken cancellationToken, string? standardInput = null) => false;
  }

  private static void ManifestsLockDecodePathsAndFailureCategories(string repoRoot)
  {
    var seenSuccess = new HashSet<string>(StringComparer.Ordinal);
    var seenFailure = new HashSet<string>(StringComparer.Ordinal);
    foreach (var profile in ProfileIds)
    {
      var path = Path.Combine(repoRoot, "testdata", "expected", "thumbnails", $"{profile}.expected.json");
      Require(File.Exists(path), $"Expected thumbnail manifest missing: {path}");
      using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
      foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
      {
        var status = item.GetProperty("thumbnail_status").GetString();
        var decodePath = item.TryGetProperty("decode_path", out var decode) && decode.ValueKind == System.Text.Json.JsonValueKind.String
                ? decode.GetString()
                : null;
        if (status == "generated")
        {
          Require(
                  decodePath is ThumbnailDecodePaths.LibvipsStill
                          or ThumbnailDecodePaths.FfmpegHeif
                          or ThumbnailDecodePaths.RawPreview
                          or ThumbnailDecodePaths.RawFull
                          or ThumbnailDecodePaths.ImagePrep
                          or ThumbnailDecodePaths.FfmpegKeyframe,
                  $"{profile} generated item must use a shared decode path, got '{decodePath}'.");
          seenSuccess.Add(decodePath!);
        }
        else if (status == "failed")
        {
          Require(decodePath == "failed", $"{profile} failed item must record decode_path failed.");
          if (item.TryGetProperty("failure_reason", out var reason) && reason.ValueKind == System.Text.Json.JsonValueKind.String)
          {
            seenFailure.Add(reason.GetString()!);
          }
        }
      }
    }

    Require(seenSuccess.Contains(ThumbnailDecodePaths.LibvipsStill), "Standard still coverage must include libvips-still.");
    Require(seenSuccess.Contains(ThumbnailDecodePaths.FfmpegHeif), "Extended/realworld coverage must include ffmpeg-heif.");
    Require(seenSuccess.Contains(ThumbnailDecodePaths.RawPreview), "RAW preview coverage must include raw-preview.");
    Require(seenSuccess.Contains(ThumbnailDecodePaths.FfmpegKeyframe), "Video coverage must include ffmpeg-keyframe.");
    Require(seenSuccess.Contains(ThumbnailDecodePaths.ImagePrep), "Long-tail coverage must include image-prep.");
    Require(seenFailure.Count > 0, "Negative coverage must include failed decode categories.");
  }
}
