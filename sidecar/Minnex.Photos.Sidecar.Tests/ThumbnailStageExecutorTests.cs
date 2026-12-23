using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;
using static ThumbnailTestSupport;

internal static class ThumbnailStageExecutorTests
{
  private static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();

  private static void Require(bool condition, string message) =>
          ThumbnailTestSupport.Require(condition, message);

  public static void Run()
  {
    LaneBatchWritesTierFilesAndArtifactRows();
    LaneBatchIsolatesItemFailures();
    LaneBatchRerunReplacesTheArtifactSet();
    BlocksItemsWithoutAReadableSource();
    EncodesConfiguredTiersFromOneDecodeWithoutChangingSource();
    KeepsTinySourcesAtTheirSizeAndWarns();
    EncodesOrientationCorrectedPixels();
    EncodesEveryExifOrientationToDisplayTopLeft();
    EncodesWebpWhenFormatIsSelected();
    EncodesAllTiersFromOneStillBeforeWorkspaceCleanup();
    IncompleteEncodeDoesNotWritePrimaryPointer();
    CancellationDuringDecodeReleasesTheItem();
    RecordsRawFullDecodeDuration();
    FallsBackToFirstVideoFrameWhenSeekFails();
    DecodeFailureWritesNoCacheFiles();
    DiscoversStageThroughRegistryWithoutHardcodingUi();
    StoresThePerceptualHashWithItsDecodeProvenance();
    DecodeOnceKeepsTheTierBytesAndHashesOfSeparateDecodes();
    AFailedRenderNeverRemovesTheHashOrTiers();
    AnUnreadableSourceBlocksTheItemAndKeepsTheHash();
    RerunDeletesTierFilesTheNewSetNoLongerNames();
    FailedItemWriteKeepsTheTierFilesTheStoredSetNames();
  }

  /// <summary>
  /// Every decode path writes one perceptual hash row for the revision, with the decode path, input
  /// artifact, hash version and the source size and modification time seen under the lease.
  /// </summary>
  private static void StoresThePerceptualHashWithItsDecodeProvenance()
  {
    using var database = CreateDatabase();
    var cases = new (string MediaId, string File, FingerprintDecodePath Path, PerceptualInputArtifactClass Artifact, int Version)[]
    {
      ("media_hash_jpeg", "still.jpg", FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, 1),
      ("media_hash_heic", "fallback.heic", FingerprintDecodePath.ImagePrep, PerceptualInputArtifactClass.RenderedProxy, 1),
      ("media_hash_video", "clip.mov", FingerprintDecodePath.FfmpegKeyframe, PerceptualInputArtifactClass.VideoKeyframe, 5),
      ("media_hash_preview", "preview.dng", FingerprintDecodePath.RawPreview, PerceptualInputArtifactClass.EmbeddedPreview, 4),
      ("media_hash_raw", "no-preview.cr2", FingerprintDecodePath.RawFull, PerceptualInputArtifactClass.RenderedProxy, 2),
    };
    foreach (var testCase in cases)
    {
      SeedLibraryItem(database.Path, testCase.MediaId, Path.Combine(database.Root, "photos", testCase.File), 800, 600);
    }

    var decoder = new MediaDecodeFixtureAdapter(request =>
    {
      var testCase = cases.Single(item => request.SourcePath.EndsWith(item.File, StringComparison.Ordinal));
      return MediaDecodeResult.Succeeded(testCase.Path, testCase.Artifact, request.SourcePath, width: 800, height: 600);
    });

    var results = RunBatch(CreateExecutor(database, decoder: decoder), database, cases.Select(item => Item($"item_{item.MediaId}", item.MediaId)).ToArray());

    var expected = ThumbnailStubEncoder.Hash;
    var repository = new PerceptualHashRepository();
    using var connection = OpenConnection(database.Path);
    using var command = connection.CreateCommand();
    foreach (var testCase in cases)
    {
      var result = Result(results, $"item_{testCase.MediaId}");
      Require(result.Success, $"{testCase.MediaId} must complete: {result.ErrorMessage}");
      Require(
              result.OutputFields![PipelineReferenceStages.PerceptualHashField.Value] == FingerprintHashCodec.SignedIntegerToUInt64Hex(expected.Dhash),
              $"{testCase.MediaId} must report its dHash as perceptual_hash.");
      var source = Path.Combine(database.Root, "photos", testCase.File);
      var row = repository.FindByRevisionId(command, testCase.MediaId)
              ?? throw new InvalidOperationException($"{testCase.MediaId} must store a perceptual hash.");
      Require(row.Dhash == expected.Dhash && row.Phash == expected.Phash, $"{testCase.MediaId} must store the hash of the rendered hash pixels.");
      Require(row.DecodePath == testCase.Path && row.ArtifactClass == testCase.Artifact, $"{testCase.MediaId} must store the decode provenance of its one decode.");
      Require(row.HashVersion == testCase.Version, $"{testCase.MediaId} must store hash version {testCase.Version}, got {row.HashVersion}.");
      Require(
              row.DescribesSource(new FileInfo(source).Length, File.GetLastWriteTimeUtc(source)),
              $"{testCase.MediaId} must store the source size and modification time seen while it was decoded.");
    }
  }

  /// <summary>
  /// One decode feeds both views. A JPEG whose EXIF orientation is 6 while the resolved orientation
  /// is 1 must hash in the file's own orientation (the libvips autorotate) and keep unrotated tiers;
  /// a PNG with alpha is flattened on white in both views. The tier bytes and both hashes are pinned
  /// to the values the separate thumbnail and fingerprint decodes produced.
  /// </summary>
  private static void DecodeOnceKeepsTheTierBytesAndHashesOfSeparateDecodes()
  {
    var cases = new[]
    {
      new PinnedRender(
              "media_pinned_jpeg",
              "orientation-6.jpg",
              Orientation: 1,
              SourceSha256: "c260cc1ec8b7d25967b14e0ddc983d799a1d8695cc58de0cd0e27adfb85f16df",
              TierSha256: new[]
              {
                "fc42c39e57710179a88097cb80c1727ee8e98b14051d3496ce47c97edcc88fef",
                "e2fefa647d777fda95714a2efc4ce9ce4ef0a5797d724c35555efc50f94bd18e",
                "ff3a1ffc56e67e4fa30b6302331093c1c89a369c93a46d150c858e749a6ff435",
              },
              SmallSize: (256, 160),
              DhashHex: "e3cde63445cc6c2c",
              PhashHex: "f9d675dc03c21591",
              ResolvedOrientationDhashHex: "08e4b6a767dda969"),
      new PinnedRender(
              "media_pinned_png",
              "alpha.png",
              Orientation: null,
              SourceSha256: "36b166d9a9d37dad9e9d1877c071f0e128b6eb13721aa6c420cd38e56936b81d",
              TierSha256: new[]
              {
                "bb2c09e54b9f9b4c1ac424fefabdad35fb090e99ca48ca6eff283facb2a7a9c0",
                "c5f6ee03a295fdf35df21aacab9124e73f0f7338f2b89d123279ce8c636300b8",
                "6904228904d2dc823adeb6a54091e9f5f339caa073d4c70485c1877ef4202beb",
              },
              SmallSize: (256, 192),
              DhashHex: "2c2c91d1746c70a4",
              PhashHex: "a196eb80f3f68d22",
              ResolvedOrientationDhashHex: null),
    };

    foreach (var testCase in cases)
    {
      using var database = CreateDatabase();
      var sourcePath = Path.Combine(database.Root, "photos", testCase.File);
      Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
      int width;
      int height;
      if (testCase.Orientation is null)
      {
        (width, height) = (1200, 900);
        PinnedStills.WriteAlphaPng(sourcePath, width, height);
      }
      else
      {
        (width, height) = (1600, 1000);
        PinnedStills.WriteBlockJpeg(sourcePath, width, height, exifOrientation: 6);
      }

      Require(Sha256Hex(File.ReadAllBytes(sourcePath)) == testCase.SourceSha256, $"{testCase.File}: the generated source changed, so the pinned values no longer apply.");
      SeedLibraryItem(database.Path, testCase.MediaId, sourcePath, width, height, orientation: testCase.Orientation);

      var result = RunBatch(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, Item("item_pinned", testCase.MediaId))[0].Result;

      Require(result.Success, $"{testCase.File} must encode: {result.ErrorMessage}");
      var tiers = new ThumbnailRepository(database.Path).ListByRevisionId(testCase.MediaId);
      var tierOrder = new[] { ThumbnailTiers.Small, ThumbnailTiers.Medium, ThumbnailTiers.Large };
      for (var index = 0; index < tierOrder.Length; index++)
      {
        var file = TierFile(database, testCase.MediaId, tierOrder[index]);
        var sha = Sha256Hex(File.ReadAllBytes(file));
        Require(sha == testCase.TierSha256[index], $"{testCase.File}: the {tierOrder[index]} tier bytes changed; got {sha}.");
        Require(tiers.Single(row => row.SizeTier == tierOrder[index]).ContentSha256 == sha, $"{testCase.File}: the {tierOrder[index]} row must record the SHA-256 of its bytes.");
      }

      Require(ReadStillSize(TierFile(database, testCase.MediaId, ThumbnailTiers.Small)) == testCase.SmallSize, $"{testCase.File}: the tiers must follow the resolved orientation.");
      using var connection = OpenConnection(database.Path);
      using var command = connection.CreateCommand();
      var stored = new PerceptualHashRepository().FindByRevisionId(command, testCase.MediaId)!;
      var dhashHex = FingerprintHashCodec.SignedIntegerToUInt64Hex(stored.Dhash!.Value);
      var phashHex = FingerprintHashCodec.SignedIntegerToUInt64Hex(stored.Phash!.Value);
      Require(dhashHex == testCase.DhashHex && phashHex == testCase.PhashHex, $"{testCase.File}: the stored hash changed; got {dhashHex}/{phashHex}.");
      Require(dhashHex != testCase.ResolvedOrientationDhashHex, $"{testCase.File}: the hash view must not use the resolved orientation.");
      using var separateStill = LibvipsRuntime.Open(sourcePath, access: Enums.Access.Random, failOn: Enums.FailOn.Error, revalidate: true);
      var separate = PerceptualHash.Compute(PerceptualPixels.From(separateStill, CancellationToken.None));
      Require(stored.Dhash == separate.Dhash && stored.Phash == separate.Phash, $"{testCase.File}: the stored hash must equal a separate decode of the source.");
    }
  }

  /// <summary>
  /// A render that fails never removes the stored hash or tiers: a decode timeout, an encode
  /// failure, a source another program holds, a source that changed while it was decoded and a
  /// source that is gone. A changed or deleted file reaches the library through the scan instead.
  /// </summary>
  private static void AFailedRenderNeverRemovesTheHashOrTiers()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "lifecycle.jpg");
    SeedLibraryItem(database.Path, "media_lifecycle", sourcePath, 800, 600);
    var mode = "succeed";
    var decoder = new MediaDecodeFixtureAdapter(request =>
    {
      switch (mode)
      {
        case "decode_timeout":
          return MediaDecodeResult.Failed("Video decoding exceeded the item deadline.", "decode_timeout");
        case "changed":
          File.SetLastWriteTimeUtc(request.SourcePath, File.GetLastWriteTimeUtc(request.SourcePath).AddMinutes(5));
          break;
      }

      return MediaDecodeResult.Succeeded(FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, request.SourcePath, width: 800, height: 600);
    });
    var executor = CreateExecutor(database, decoder: decoder);
    var variant = 0;
    StageExecutionResult? Render(GenerateThumbnailsStageExecutor stage) => RenderAgain(stage, database, "media_lifecycle", ref variant);
    int HashRows() => Scalar<int>(database.Path, "SELECT COUNT(*) FROM perceptual_hashes WHERE revision_id = 'media_lifecycle';");

    Require(Render(executor)?.Success == true && HashRows() == 1, "A rendered item must store its hash.");

    mode = "decode_timeout";
    var timedOut = Render(executor);
    Require(timedOut is { Success: false } && HashRows() == 1, "A decode timeout must fail the item and keep the stored hash.");

    mode = "succeed";
    var failedEncode = Render(CreateExecutor(database, decoder: decoder, encoder: new FailAfterFirstTierEncoder()));
    Require(failedEncode is { Success: false } && HashRows() == 1, "An encode failure must fail the item and keep the stored hash.");

    using (new FileStream(sourcePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
      var held = Render(executor);
      Require(held?.BlockedReason == ThumbnailBlockedReasons.SourceFileUnreadable && HashRows() == 1, "A source another program holds must block the item and keep the stored hash.");
    }

    // Mark the committed tier files, so a render that moved new files into place would show.
    var tierFiles = ThumbnailTiers.DefaultEnabled.Select(tier => TierFile(database, "media_lifecycle", tier)).ToArray();
    foreach (var file in tierFiles)
    {
      File.WriteAllText(file, "committed tier");
    }

    mode = "changed";
    var changed = Render(executor);
    Require(changed is { Success: false } && changed.ErrorMessage == GenerateThumbnailsStageExecutor.SourceChangedMessage, "A source that changed while it was decoded must fail the item.");
    Require(HashRows() == 1, "A source that changed while it was decoded must keep the stored hash.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_lifecycle';") == 3, "A source change must not replace the stored tier rows.");
    Require(tierFiles.All(file => File.ReadAllText(file) == "committed tier"), "A source change must not replace the committed tier files.");
    Require(Directory.GetFiles(database.CacheRoot, "*.staged*", SearchOption.AllDirectories).Length == 0, "A source change must leave no staged tier files.");

    mode = "succeed";
    Require(Render(executor)?.Success == true && HashRows() == 1, "A rerun must store the hash again.");
    File.Delete(sourcePath);
    var gone = Render(executor);
    Require(gone?.BlockedReason == ThumbnailBlockedReasons.SourceFileUnreadable, "A deleted source must block the item.");
    Require(HashRows() == 1 && Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_lifecycle';") == 3, "A deleted source must keep the stored hash and tiers.");
  }

  /// <summary>
  /// A file whose source folder cannot be reached, as on an unplugged disk, and a file missing
  /// from a folder that exists both block the item and keep the stored hash.
  /// </summary>
  private static void AnUnreadableSourceBlocksTheItemAndKeepsTheHash()
  {
    using var database = CreateDatabase();
    var volume = Path.Combine(database.Root, "volume");
    var sourcePath = Path.Combine(volume, "photos", "on-volume.jpg");
    SeedLibraryItem(database.Path, "media_volume", sourcePath, 800, 600);
    var executor = CreateExecutor(database);
    var variant = 0;
    int HashRows() => Scalar<int>(database.Path, "SELECT COUNT(*) FROM perceptual_hashes WHERE revision_id = 'media_volume';");
    Require(RenderAgain(executor, database, "media_volume", ref variant)?.Success == true && HashRows() == 1, "A rendered item must store its hash.");

    Directory.Delete(volume, recursive: true);
    var unreachable = RenderAgain(executor, database, "media_volume", ref variant);
    Require(unreachable?.BlockedReason == ThumbnailBlockedReasons.SourceFileUnreadable, "A source that cannot be reached must block the item.");
    Require(HashRows() == 1, "A source that cannot be reached must keep its stored hash.");

    Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
    var gone = RenderAgain(executor, database, "media_volume", ref variant);
    Require(gone?.BlockedReason == ThumbnailBlockedReasons.SourceFileUnreadable, "A file missing from a reachable source must block the item.");
    Require(HashRows() == 1, "A file missing from a reachable source must keep its stored hash.");
  }

  /// <summary>
  /// Tier files that a rerun no longer names, such as a removed tier or another format, are deleted.
  /// A file outside the stage's cache root is never deleted.
  /// </summary>
  private static void RerunDeletesTierFilesTheNewSetNoLongerNames()
  {
    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_orphans", Path.Combine(database.Root, "photos", "orphans.jpg"), 800, 600);
    SeedLibraryItem(database.Path, "media_foreign", Path.Combine(database.Root, "photos", "foreign.jpg"), 800, 600);
    var executor = CreateExecutor(database);
    Require(RunItem(executor, database, "media_orphans")?.Success == true, "The first run must complete.");
    var jpegFiles = ThumbnailTiers.DefaultEnabled.Select(tier => TierFile(database, "media_orphans", tier)).ToArray();
    Require(jpegFiles.All(File.Exists), "The first run must write every JPEG tier.");

    var otherCacheRoot = Path.Combine(database.Root, "other-cache");
    var variant = 0;
    Require(RunItem(CreateExecutor(database, cacheRoot: otherCacheRoot), database, "media_foreign")?.Success == true, "The item must render into the other cache.");
    var foreignFiles = ThumbnailTiers.DefaultEnabled.Select(tier => ThumbnailPaths.AbsoluteFile(otherCacheRoot, "media_foreign", tier, ThumbnailTiers.JpegFormat)).ToArray();
    Require(RenderAgain(executor, database, "media_foreign", ref variant)?.Success == true, "The item must render again into this stage's cache.");
    Require(foreignFiles.All(File.Exists), "Tier files outside the stage's cache root must never be deleted.");

    var webpSmall = JsonDocument.Parse("""{"thumbnail":{"format":"webp","enabledSizes":["small"]}}""").RootElement.Clone();
    var rerun = RunBatch(executor, database, webpSmall, default, Item("item_orphans", "media_orphans"))[0].Result;

    Require(rerun.Success, $"The rerun must complete: {rerun.ErrorMessage}");
    Require(jpegFiles.All(file => !File.Exists(file)), "Tier files the new set no longer names must be deleted.");
    Require(File.Exists(ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_orphans", ThumbnailTiers.Small, ThumbnailTiers.WebpFormat)), "The new tier file must stay.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_orphans';") == 1, "Only the new tier set must keep artifact rows.");
  }

  /// <summary>
  /// A rerun whose item write fails, here because the hash cannot be stored, rolls back its rows
  /// and must keep the tier files that the stored artifact set still names.
  /// </summary>
  private static void FailedItemWriteKeepsTheTierFilesTheStoredSetNames()
  {
    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_kept_tiers", Path.Combine(database.Root, "photos", "kept-tiers.jpg"), 800, 600);
    var executor = CreateExecutor(database);
    Require(RunItem(executor, database, "media_kept_tiers")?.Success == true, "The first run must complete.");
    var jpegFiles = ThumbnailTiers.DefaultEnabled.Select(tier => TierFile(database, "media_kept_tiers", tier)).ToArray();
    Execute(database.Path, """
            CREATE TRIGGER reject_perceptual_hash
            BEFORE INSERT ON perceptual_hashes
            BEGIN
              SELECT RAISE(ABORT, 'The hash could not be stored.');
            END;
            """);

    var webpSmall = JsonDocument.Parse("""{"thumbnail":{"format":"webp","enabledSizes":["small"]}}""").RootElement.Clone();
    var rerun = RunBatch(executor, database, webpSmall, default, Item("item_kept_tiers", "media_kept_tiers"))[0].Result;

    Require(!rerun.Success && rerun.ErrorMessage?.StartsWith("Result persistence failed: ", StringComparison.Ordinal) == true, $"A rerun whose write fails must fail; got '{rerun.ErrorMessage}'.");
    Require(
            Scalar<string>(database.Path, "SELECT group_concat(format, ',') FROM thumbnail_artifacts WHERE revision_id = 'media_kept_tiers';") == "jpeg,jpeg,jpeg",
            "The failed write must leave the stored JPEG artifact rows.");
    Require(jpegFiles.All(File.Exists), "The tier files the stored rows name must not be deleted when the write fails.");
  }

  private sealed record PinnedRender(
          string MediaId,
          string File,
          int? Orientation,
          string SourceSha256,
          string[] TierSha256,
          (int Width, int Height) SmallSize,
          string DhashHex,
          string PhashHex,
          string? ResolvedOrientationDhashHex);

  /// <summary>Deterministic sources for the pinned render test; each block has a fixed pseudo-random value, so no rotation looks the same.</summary>
  private static class PinnedStills
  {
    public static void WriteBlockJpeg(string path, int width, int height, int exifOrientation)
    {
      var pixels = new byte[width * height * 3];
      for (var y = 0; y < height; y++)
      {
        for (var x = 0; x < width; x++)
        {
          var index = ((y * width) + x) * 3;
          var block = BlockValue(x / 80, y / 80);
          pixels[index] = (byte)block;
          pixels[index + 1] = (byte)((block * 7 + (x * 64 / width)) & 0xFF);
          pixels[index + 2] = (byte)(y * 255 / (height - 1));
        }
      }

      byte[] jpeg;
      using (var image = Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar))
      {
        jpeg = image.JpegsaveBuffer(q: 90, keep: Enums.ForeignKeep.None);
      }

      // A little-endian TIFF structure whose IFD0 holds only the Orientation.
      using var tiff = new MemoryStream();
      using (var writer = new BinaryWriter(tiff))
      {
        writer.Write("II*\0"u8);
        writer.Write(8u);
        writer.Write((ushort)1);
        writer.Write((ushort)0x0112);
        writer.Write((ushort)3);
        writer.Write(1u);
        writer.Write((ushort)exifOrientation);
        writer.Write((ushort)0);
        writer.Write(0u);
      }

      var payload = "Exif\0\0"u8.ToArray().Concat(tiff.ToArray()).ToArray();
      var segmentLength = payload.Length + 2;
      var app1 = new byte[] { 0xFF, 0xE1, (byte)(segmentLength >> 8), (byte)segmentLength }.Concat(payload);
      File.WriteAllBytes(path, jpeg.Take(2).Concat(app1).Concat(jpeg.Skip(2)).ToArray());
    }

    public static void WriteAlphaPng(string path, int width, int height)
    {
      var pixels = new byte[width * height * 4];
      for (var y = 0; y < height; y++)
      {
        for (var x = 0; x < width; x++)
        {
          var index = ((y * width) + x) * 4;
          var block = BlockValue(x / 60, y / 60);
          pixels[index] = (byte)block;
          pixels[index + 1] = (byte)((block * 3) & 0xFF);
          pixels[index + 2] = (byte)(x * 255 / (width - 1));
          pixels[index + 3] = (byte)(64 + (y * 191 / (height - 1)));
        }
      }

      using var image = Image.NewFromMemory(pixels, width, height, 4, Enums.BandFormat.Uchar);
      image.Pngsave(path);
    }

    private static int BlockValue(int column, int row)
    {
      var seed = unchecked((uint)((column * 73856093) ^ (row * 19349663)));
      seed = unchecked((seed * 1103515245u) + 12345u);
      return (int)((seed >> 16) & 0xFF);
    }
  }

  private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

  private static void LaneBatchWritesTierFilesAndArtifactRows()
  {
    using var database = CreateDatabase();
    var stillPath = Path.Combine(database.Root, "photos", "lane.jpg");
    var heicPath = Path.Combine(database.Root, "photos", "lane.heic");
    WriteTestStill(stillPath, 800, 600);
    WriteTestStill(heicPath, 800, 600);
    SeedLibraryItem(database.Path, "media_lane_still", stillPath, 800, 600);
    SeedLibraryItem(database.Path, "media_lane_heic", heicPath, 800, 600);
    var decoder = new MediaDecodeFixtureAdapter(request => request.SourcePath.EndsWith(".heic", StringComparison.Ordinal)
            ? MediaDecodeResult.Succeeded(
                    FingerprintDecodePath.ImagePrep,
                    PerceptualInputArtifactClass.RenderedProxy,
                    request.SourcePath,
                    width: 800,
                    height: 600,
                    warningType: "decode_fallback",
                    message: "The primary HEIC decoder was unavailable; the image-preparation backend was used.")
            : MediaDecodeResult.Succeeded(
                    FingerprintDecodePath.LibvipsStill,
                    PerceptualInputArtifactClass.SourceDecode,
                    request.SourcePath,
                    width: 800,
                    height: 600));
    var executor = CreateExecutor(database, decoder: decoder, encoder: new ThumbnailArtifactFiles());
    Require(
            executor.LaneProfile == new StageLaneProfile(GenerateThumbnailsStageExecutor.ItemsPerBatch, int.MaxValue) && GenerateThumbnailsStageExecutor.ItemsPerBatch == 8,
            "Thumbnail lanes must claim at most eight items per batch with no stage limit on lanes.");

    var results = RunBatch(executor, database, Item("item_still", "media_lane_still"), Item("item_heic", "media_lane_heic"));

    Require(results.Count == 2, "Every item of the batch must get a result.");
    var still = Result(results, "item_still");
    var heic = Result(results, "item_heic");
    Require(still.Success && heic.Success, $"Readable sources must complete. still={still.ErrorMessage} heic={heic.ErrorMessage}");
    Require(still.OutputFields![PipelineReferenceStages.ThumbnailPathField.Value] == "thumbnails/me/media_lane_still_{size}.jpg", "A completed item must report the thumbnail path template.");
    Require(Math.Abs(double.Parse(still.OutputFields[PipelineReferenceStages.AspectRatioField.Value], CultureInfo.InvariantCulture) - (4d / 3d)) < 0.000001, "A completed item must report the corrected aspect ratio.");
    Require(still.OutputFields[PipelineReferenceStages.DecodePathUsedField.Value] == ThumbnailDecodePaths.LibvipsStill, "A JPEG item must report the still decode path.");
    Require(heic.OutputFields![PipelineReferenceStages.DecodePathUsedField.Value] == ThumbnailDecodePaths.ImagePrep, "A fallback decode must report its decode path.");
    Require(still.Warnings is null, "A clean decode must not report warnings.");
    Require(heic.Warnings is not null && heic.Warnings.Any(warning => warning.WarningType == "decode_fallback"), "Decode warnings must pass through to the item result.");
    foreach (var mediaId in new[] { "media_lane_still", "media_lane_heic" })
    {
      Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = '{mediaId}';") == 3, $"{mediaId} must have one artifact row per tier.");
      Require(ScalarOrNull(database.Path, $"SELECT aspect_ratio FROM minnex_items WHERE id = '{mediaId}';") is not null, $"{mediaId} must take the aspect ratio of its tiers.");
      foreach (var tier in ThumbnailTiers.DefaultEnabled)
      {
        Require(File.Exists(ThumbnailPaths.AbsoluteFile(database.CacheRoot, mediaId, tier, ThumbnailTiers.JpegFormat)), $"{mediaId} must have its {tier} cache file.");
      }
    }

    Require(ReadStillSize(ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_lane_still", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat)) == (256, 192), "The small tier must fit 256 on the long side.");
    Require(Scalar<string>(database.Path, "SELECT decode_path FROM thumbnail_artifacts WHERE revision_id = 'media_lane_heic' AND size_tier = 'small';") == ThumbnailDecodePaths.ImagePrep, "The persisted decode path must match the decoder.");
    Require(Math.Abs(Scalar<double>(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_lane_still';") - (4d / 3d)) < 0.000001, "The persisted aspect ratio must be the corrected display ratio.");
  }

  private static void LaneBatchIsolatesItemFailures()
  {
    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_decode_bad", Path.Combine(database.Root, "photos", "decode-bad.jpg"), 800, 600);
    SeedLibraryItem(database.Path, "media_encode_bad", Path.Combine(database.Root, "photos", "encode-bad.jpg"), 800, 600);
    SeedLibraryItem(database.Path, "media_good", Path.Combine(database.Root, "photos", "good.jpg"), 800, 600);
    var decoder = new MediaDecodeFixtureAdapter(request => request.SourcePath.EndsWith("decode-bad.jpg", StringComparison.Ordinal)
            ? MediaDecodeResult.Failed("forced decode failure for lane test")
            : MediaDecodeResult.Succeeded(
                    FingerprintDecodePath.LibvipsStill,
                    PerceptualInputArtifactClass.SourceDecode,
                    request.SourcePath,
                    width: 800,
                    height: 600));
    var executor = CreateExecutor(database, decoder: decoder, encoder: new FailingForMediaEncoder("media_encode_bad"));

    var results = RunBatch(
            executor,
            database,
            new PipelineWorkItem("item_no_media", 0, FilePath: null, DiscoveredFileId: null, MinnexItemId: null),
            Item("item_unknown", "media_unknown"),
            Item("item_decode_bad", "media_decode_bad"),
            Item("item_encode_bad", "media_encode_bad"),
            Item("item_good", "media_good"));

    Require(results.Count == 5, "Every item of the batch must get a result.");
    Require(Result(results, "item_no_media").BlockedReason == ThumbnailBlockedReasons.MissingRevision, "An item that names no file must be blocked.");
    Require(Result(results, "item_unknown").BlockedReason == ThumbnailBlockedReasons.MissingRevision, "An item whose minnex item is gone must be blocked.");
    var decodeBad = Result(results, "item_decode_bad");
    Require(!decodeBad.Success && decodeBad.BlockedReason is null && decodeBad.ErrorMessage == "forced decode failure for lane test", "A decode failure must fail only its item with the decoder message.");
    var encodeBad = Result(results, "item_encode_bad");
    Require(!encodeBad.Success && encodeBad.ErrorMessage == FailingForMediaEncoder.Message, "An encode failure must fail only its item with the encoder message.");
    Require(Result(results, "item_good").Success, "A good item in the same batch must complete.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id <> 'media_good';") == 0, "Failed and blocked items must not write artifact rows.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM minnex_items WHERE aspect_ratio IS NOT NULL AND id <> 'media_good';") == 0, "Failed items must not change their minnex item.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_good';") == 3, "The good item must write its artifact set.");
  }

  /// <summary>
  /// A second run over a revision whose tiers and hash are current decodes nothing; a run whose
  /// tier settings differ renders again and replaces the set.
  /// </summary>
  private static void LaneBatchRerunReplacesTheArtifactSet()
  {
    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_again", Path.Combine(database.Root, "photos", "again.jpg"), 1024, 512);
    var clock = TestNow;
    var decodes = 0;
    var decoder = new MediaDecodeFixtureAdapter(request =>
    {
      decodes++;
      return MediaDecodeResult.Succeeded(FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, request.SourcePath, width: 1024, height: 512);
    });
    var executor = CreateExecutor(database, () => clock, decoder: decoder);

    Require(RunBatch(executor, database, Item("item_again", "media_again"))[0].Result.Success, "The first run must complete.");
    var firstStamp = Scalar<string>(database.Path, "SELECT MIN(generated_at) FROM thumbnail_artifacts WHERE revision_id = 'media_again';");
    clock = TestNow.AddMinutes(2);
    var second = RunBatch(executor, database, Item("item_again", "media_again"))[0].Result;

    Require(second.Success && decodes == 1, "A second run over current tiers must complete without decoding.");
    Require(second.OutputFields![PipelineReferenceStages.ThumbnailPathField.Value] == "thumbnails/me/media_again_{size}.jpg", "A second run must report the same thumbnail path template.");
    Require(Scalar<string>(database.Path, "SELECT MIN(generated_at) FROM thumbnail_artifacts WHERE revision_id = 'media_again';") == firstStamp, "A second run over current tiers must keep them.");

    // The OS emptied the cache folder: the rows stay, the files are gone, and the previews are made again.
    Require(MissingPreviews.FindMissing(database.Path).Count == 0, "A photo with every preview file is not missing any.");
    var tierFiles = new List<string>();
    using (var connection = OpenConnection(database.Path))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT file_path FROM thumbnail_artifacts WHERE revision_id = 'media_again';";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        tierFiles.Add(LibraryFiles.FullPath(LibraryFiles.Folder(database.Path), reader.GetString(0)));
      }
    }

    Require(tierFiles.Count == 3 && tierFiles.All(File.Exists), "The three previews are on disk before the cache is emptied.");
    tierFiles.ForEach(File.Delete);
    Require(MissingPreviews.FindMissing(database.Path).SequenceEqual(new[] { "media_again" }), "The start finds the photo whose previews are gone.");
    var remade = RunBatch(executor, database, Item("item_again", "media_again"))[0].Result;
    Require(remade.Success && decodes == 2 && tierFiles.All(File.Exists), $"Previews whose files are gone are made again; decodes {decodes}.");
    Require(MissingPreviews.FindMissing(database.Path).Count == 0, "Once made again, no preview is missing.");

    var variant = 0;
    var third = RenderAgain(executor, database, "media_again", ref variant);
    Require(third?.Success == true && decodes == 3, "A run with other tier settings must render again.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_again';") == 3, "A rerun must keep one artifact row per tier.");
    Require(Scalar<string>(database.Path, "SELECT MIN(generated_at) FROM thumbnail_artifacts WHERE revision_id = 'media_again';") != firstStamp, "A rerun must replace the generation metadata.");
  }

  private static void BlocksItemsWithoutAReadableSource()
  {
    using var database = CreateDatabase();
    var elsewhere = SeedLibraryItem(database.Path, "media_orphan", Path.Combine(database.Root, "elsewhere", "orphan.jpg"), 800, 600);
    Execute(database.Path, $"DELETE FROM source_folder_locations WHERE source_folder_id = (SELECT source_folder_id FROM file_copies WHERE id = '{elsewhere.FileCopyId}');");
    var gonePath = Path.Combine(database.Root, "photos", "gone.jpg");
    SeedLibraryItem(database.Path, "media_gone", gonePath, 800, 600);
    File.Delete(gonePath);

    var results = RunBatch(CreateExecutor(database), database, Item("item_orphan", "media_orphan"), Item("item_gone", "media_gone"));

    Require(Result(results, "item_orphan").BlockedReason == ThumbnailBlockedReasons.MissingSourceFileContext, "A file whose source folder has no location on this computer should block with Missing source file context.");
    Require(Result(results, "item_gone").BlockedReason == ThumbnailBlockedReasons.SourceFileUnreadable, "A deleted source file should block with Source file unreadable.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts;") == 0, "Blocked items must not write artifact rows.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM minnex_items WHERE aspect_ratio IS NOT NULL;") == 0, "Blocked items must not change their minnex items.");
    RequireNoCacheFiles(database, "Blocked items must not write cache files.");
  }

  private static void EncodesConfiguredTiersFromOneDecodeWithoutChangingSource()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "tiers.jpg");
    WriteTestStill(sourcePath, 800, 600);
    var sourceBytes = File.ReadAllBytes(sourcePath);
    var sourceWriteTime = File.GetLastWriteTimeUtc(sourcePath);
    SeedLibraryItem(database.Path, "media_tiers", sourcePath, 800, 600);
    var decodeCount = 0;
    var decoder = new MediaDecodeFixtureAdapter(request =>
    {
      decodeCount++;
      return MediaDecodeResult.Succeeded(FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, request.SourcePath, width: 800, height: 600);
    });

    var result = RunBatch(CreateExecutor(database, decoder: decoder, encoder: new ThumbnailArtifactFiles()), database, Item("item_tiers", "media_tiers"))[0].Result;

    Require(result.Success, $"A readable still should encode every tier. error={result.ErrorMessage}");
    Require(decodeCount == 1, "Every enabled tier must come from a single decode.");
    Require(File.ReadAllBytes(sourcePath).SequenceEqual(sourceBytes) && File.GetLastWriteTimeUtc(sourcePath) == sourceWriteTime, "Encoding must not change the source bytes or last-write time.");
    Require(ReadStillSize(TierFile(database, "media_tiers", ThumbnailTiers.Small)) == (256, 192), "The small tier must fit 256 on the long side.");
    Require(ReadStillSize(TierFile(database, "media_tiers", ThumbnailTiers.Medium)) == (512, 384), "The medium tier must fit 512 on the long side.");
    Require(ReadStillSize(TierFile(database, "media_tiers", ThumbnailTiers.Large)) == (800, 600), "The large tier must not upscale an 800x600 source.");
    Require(
            Scalar<string>(database.Path, "SELECT group_concat(size_tier || '=' || quality, ',') FROM (SELECT size_tier, quality FROM thumbnail_artifacts WHERE revision_id = 'media_tiers' ORDER BY size_tier);") == "large=88,medium=85,small=82",
            "The default qualities must be 82, 85 and 88 for the small, medium and large tiers.");
  }

  private static void KeepsTinySourcesAtTheirSizeAndWarns()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "tiny.jpg");
    WriteTestStill(sourcePath, 16, 16);
    SeedLibraryItem(database.Path, "media_tiny", sourcePath, 16, 16);

    var result = RunBatch(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, Item("item_tiny", "media_tiny"))[0].Result;

    Require(result.Success, $"A tiny source should still encode. error={result.ErrorMessage}");
    Require(result.Warnings is not null && result.Warnings.Any(warning => warning.WarningType == "suspiciously_small_decoded_image"), "A tiny decode should emit suspiciously_small_decoded_image.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_tiny';") == 3, "A tiny source should still write one artifact row per tier.");
    Require(ReadStillSize(TierFile(database, "media_tiny", ThumbnailTiers.Large)) == (16, 16), "A tiny source must not be upscaled.");
  }

  private static void EncodesOrientationCorrectedPixels()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "rotated.jpg");
    WriteTestStill(sourcePath, 800, 400);
    SeedLibraryItem(database.Path, "media_rotated", sourcePath, 800, 400, orientation: 6);

    var result = RunBatch(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, Item("item_rotated", "media_rotated"))[0].Result;

    Require(result.Success, $"An orientation 6 source should encode. error={result.ErrorMessage}");
    Require(ReadStillSize(TierFile(database, "media_rotated", ThumbnailTiers.Small)) == (128, 256), "Orientation 6 must turn 800x400 into a 128x256 small tier.");
    Require(Math.Abs(double.Parse(result.OutputFields![PipelineReferenceStages.AspectRatioField.Value], CultureInfo.InvariantCulture) - 0.5d) < 0.000001, "The aspect ratio must use the orientation-corrected display size.");
  }

  /// <summary>
  /// A still whose storage quadrants are red, green, blue and white encodes, for each EXIF
  /// orientation, to the display size with the expected quadrant at the top-left.
  /// </summary>
  private static void EncodesEveryExifOrientationToDisplayTopLeft()
  {
    var expectedTopLeft = new Dictionary<int, (double R, double G, double B)>
    {
      [1] = (255, 0, 0),
      [2] = (0, 255, 0),
      [3] = (255, 255, 255),
      [4] = (0, 0, 255),
      [5] = (255, 0, 0),
      [6] = (0, 0, 255),
      [7] = (255, 255, 255),
      [8] = (0, 255, 0),
    };

    for (var orientation = 1; orientation <= 8; orientation++)
    {
      using var database = CreateDatabase();
      var sourcePath = Path.Combine(database.Root, "photos", $"orient-{orientation}.png");
      WriteCornerMarkedStill(sourcePath, 32, 16);
      var mediaId = $"media_orient_{orientation}";
      SeedLibraryItem(database.Path, mediaId, sourcePath, 32, 16, orientation: orientation);

      var result = RunBatch(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, Item("item_orient", mediaId))[0].Result;

      Require(result.Success, $"Orientation {orientation} should encode. error={result.ErrorMessage}");
      Require(result.OutputFields![PipelineReferenceStages.DecodePathUsedField.Value] == ThumbnailDecodePaths.LibvipsStill, "The corner-marked still should take the still decode path.");
      var encodedPath = TierFile(database, mediaId, ThumbnailTiers.Large);
      var expectedSize = orientation <= 4 ? (32, 16) : (16, 32);
      Require(ReadStillSize(encodedPath) == expectedSize, $"Orientation {orientation} must produce the display size {expectedSize}.");
      Require(ColorMatches(ReadPixel(encodedPath, 1, 1), expectedTopLeft[orientation]), $"Orientation {orientation} must put the expected quadrant at the display top-left.");
    }
  }

  private static void EncodesWebpWhenFormatIsSelected()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "webp-source.jpg");
    WriteTestStill(sourcePath, 400, 300);
    SeedLibraryItem(database.Path, "media_webp", sourcePath, 400, 300);
    var jobParams = JsonDocument.Parse("""{"thumbnail":{"format":"webp"}}""").RootElement.Clone();

    var result = RunBatch(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, jobParams, default, Item("item_webp", "media_webp"))[0].Result;

    Require(result.Success, $"WebP output should encode. error={result.ErrorMessage}");
    Require(result.OutputFields![PipelineReferenceStages.ThumbnailPathField.Value] == "thumbnails/me/media_webp_{size}.webp", "WebP output should change only the path extension.");
    var smallWebp = ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_webp", ThumbnailTiers.Small, ThumbnailTiers.WebpFormat);
    Require(File.Exists(smallWebp), "WebP output should write .webp tier files.");
    Require(ReadStillSize(smallWebp) == (256, 192), "WebP tiers must use the same fit geometry as JPEG tiers.");
  }

  private static void EncodesAllTiersFromOneStillBeforeWorkspaceCleanup()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "workspace-source.jpg");
    WriteTestStill(sourcePath, 400, 300);
    SeedLibraryItem(database.Path, "media_workspace", sourcePath, 400, 300);
    var proxyPath = Path.Combine(Directory.CreateDirectory(Path.Combine(database.Root, "decode-workspace")).FullName, "proxy.jpg");
    var decoder = new MediaDecodeFixtureAdapter(request =>
    {
      File.Copy(request.SourcePath, proxyPath, overwrite: true);
      return MediaDecodeResult.Succeeded(
              FingerprintDecodePath.FfmpegKeyframe,
              PerceptualInputArtifactClass.VideoKeyframe,
              proxyPath,
              width: 400,
              height: 300,
              dispose: () => File.Delete(proxyPath));
    });
    var encodePasses = 0;
    var encoder = new CountingThumbnailEncoder(() =>
    {
      encodePasses++;
      Require(File.Exists(proxyPath), "The decoded still must exist while the tiers are encoded.");
    });

    var result = RunBatch(CreateExecutor(database, decoder: decoder, encoder: encoder), database, Item("item_workspace", "media_workspace"))[0].Result;

    Require(result.Success, $"A proxy-backed decode should encode. error={result.ErrorMessage}");
    Require(encodePasses == 1 && encoder.TierCount == 3, "Every tier must be encoded in one pass over the decoded still.");
    Require(!File.Exists(proxyPath), "The decode workspace must be removed after the tiers are encoded.");
  }

  private static void IncompleteEncodeDoesNotWritePrimaryPointer()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "partial.jpg");
    WriteTestStill(sourcePath, 400, 300);
    SeedLibraryItem(database.Path, "media_partial", sourcePath, 400, 300);

    var result = RunBatch(CreateExecutor(database, encoder: new FailAfterFirstTierEncoder()), database, Item("item_partial", "media_partial"))[0].Result;

    Require(!result.Success && result.ErrorMessage == FailAfterFirstTierEncoder.Message, "An encode failure after the first tier must fail the item.");
    Require(ScalarOrNull(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_partial';") is null, "An incomplete tier set must not change the minnex item.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_partial';") == 0, "An incomplete tier set must not write partial artifact rows.");
  }

  private static void CancellationDuringDecodeReleasesTheItem()
  {
    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_cancel", Path.Combine(database.Root, "photos", "cancel.jpg"), 800, 600);
    using var cancellation = new CancellationTokenSource();
    var decoder = new MediaDecodeFixtureAdapter(_ =>
    {
      cancellation.Cancel();
      cancellation.Token.ThrowIfCancellationRequested();
      throw new InvalidOperationException("The decode should have been cancelled.");
    });

    var results = RunBatch(CreateExecutor(database, decoder: decoder), database, NoJobParams, cancellation.Token, Item("item_cancel", "media_cancel"));

    Require(results.Count == 0, "An item cancelled during decode should get no result, so the engine releases it.");
    Require(ScalarOrNull(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_cancel';") is null, "Cancellation must not change the minnex item.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts;") == 0, "Cancellation must not write artifact rows.");
  }

  private static void RecordsRawFullDecodeDuration()
  {
    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_raw", Path.Combine(database.Root, "photos", "no-preview.cr2"), 4000, 3000);
    var decoder = new MediaDecodeFixtureAdapter(request => MediaDecodeResult.Succeeded(
            FingerprintDecodePath.RawFull,
            PerceptualInputArtifactClass.RenderedProxy,
            request.SourcePath,
            width: 4000,
            height: 3000,
            warningType: "decode_fallback",
            message: "No embedded RAW preview was available; a bounded full RAW decode was used.",
            durationMilliseconds: 37));

    var result = RunBatch(CreateExecutor(database, decoder: decoder), database, Item("item_raw", "media_raw"))[0].Result;

    Require(result.Success, $"A full RAW decode should encode. error={result.ErrorMessage}");
    Require(result.OutputFields![PipelineReferenceStages.DecodePathUsedField.Value] == ThumbnailDecodePaths.RawFull, "A RAW without a usable preview must report raw-full.");
    Require(Scalar<string>(database.Path, "SELECT settings FROM thumbnail_artifacts WHERE revision_id = 'media_raw' AND size_tier = 'medium';").Contains("\"decode_duration_ms\":37", StringComparison.Ordinal), "A full RAW decode must store its duration in the artifact settings.");
  }

  private static void FallsBackToFirstVideoFrameWhenSeekFails()
  {
    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_video", Path.Combine(database.Root, "videos", "short.mp4"), 1280, 720);
    var decoder = new MediaDecodeFixtureAdapter(request => MediaDecodeResult.Succeeded(
            FingerprintDecodePath.FfmpegKeyframe,
            PerceptualInputArtifactClass.VideoKeyframe,
            request.SourcePath,
            width: 1280,
            height: 720,
            warningType: "keyframe_fallback",
            message: "The configured video keyframe was unavailable; the first decodable frame was used."));

    var result = RunBatch(CreateExecutor(database, decoder: decoder), database, Item("item_video", "media_video"))[0].Result;

    Require(result.Success, $"A first-frame fallback should encode. error={result.ErrorMessage}");
    Require(result.OutputFields![PipelineReferenceStages.DecodePathUsedField.Value] == ThumbnailDecodePaths.FfmpegKeyframe, "A first-frame fallback must keep the ffmpeg-keyframe path.");
    Require(result.Warnings is not null && result.Warnings.Any(warning => warning.WarningType == "keyframe_fallback"), "A failed seek must emit keyframe_fallback.");
  }

  private static void DecodeFailureWritesNoCacheFiles()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "broken.jpg");
    SeedLibraryItem(database.Path, "media_broken", sourcePath, 800, 600);
    File.WriteAllText(sourcePath, "not-a-decodable-image");

    var result = RunBatch(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, Item("item_broken", "media_broken"))[0].Result;

    Require(!result.Success && result.BlockedReason is null && !string.IsNullOrWhiteSpace(result.ErrorMessage), "An undecodable source must fail with an error message.");
    Require(ScalarOrNull(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_broken';") is null, "A decode failure must not change the minnex item.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts;") == 0, "A decode failure must not write artifact rows.");
    RequireNoCacheFiles(database, "A decode failure must not write cache files.");
  }

  private static void DiscoversStageThroughRegistryWithoutHardcodingUi()
  {
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var stage = registry.ListStages().Single(item => item.StageId == PipelineReferenceStages.GenerateThumbnailsStageId);
    Require(stage.DisplayName == "Generate Thumbnails", "The registry should expose Generate Thumbnails by its display name.");
    Require(registry.ListStagesByCategory(StageCategory.Core).Any(item => item.StageId == PipelineReferenceStages.GenerateThumbnailsStageId), "Import configuration should find Generate Thumbnails in the core category.");
    Require(registry.ListStagesByExecutionClass(PipelineExecutionClass.StreamingItemWorker).Any(item => item.StageId == PipelineReferenceStages.GenerateThumbnailsStageId), "Job views should find Generate Thumbnails among the streaming item workers.");
  }

  private static IReadOnlyList<StageItemResult> RunBatch(
          GenerateThumbnailsStageExecutor executor,
          TestDatabase database,
          params PipelineWorkItem[] items) =>
          RunBatch(executor, database, NoJobParams, default, items);

  private static IReadOnlyList<StageItemResult> RunBatch(
          GenerateThumbnailsStageExecutor executor,
          TestDatabase database,
          JsonElement jobParams,
          CancellationToken token,
          params PipelineWorkItem[] items) =>
          PipelineEngineTestSupport.RunLaneBatch(
                  executor,
                  database.Path,
                  "job_thumbnails",
                  "subtask_thumbs",
                  PipelineReferenceStages.GenerateThumbnailsStageId,
                  items,
                  jobParams,
                  token);

  /// <summary>
  /// Runs the item with a small-tier quality no earlier run used, so its stored tiers are not
  /// current and the revision renders again.
  /// </summary>
  private static StageExecutionResult? RenderAgain(GenerateThumbnailsStageExecutor executor, TestDatabase database, string id, ref int variant)
  {
    variant++;
    var quality = (60 + variant).ToString(CultureInfo.InvariantCulture);
    var jobParams = JsonDocument.Parse("{\"thumbnail\":{\"quality\":{\"small\":" + quality + "}}}").RootElement.Clone();
    return RunBatch(executor, database, jobParams, default, Item($"item_{id}", id)).SingleOrDefault()?.Result;
  }

  private static string TierFile(TestDatabase database, string mediaId, string tier) =>
          ThumbnailPaths.AbsoluteFile(database.CacheRoot, mediaId, tier, ThumbnailTiers.JpegFormat);

  private static void RequireNoCacheFiles(TestDatabase database, string message) =>
          Require(!Directory.Exists(database.CacheRoot) || Directory.GetFiles(database.CacheRoot, "*", SearchOption.AllDirectories).Length == 0, message);

  private static PipelineWorkItem Item(string itemId, string minnexItemId) =>
          new(itemId, 0, FilePath: null, DiscoveredFileId: null, minnexItemId);

  private static StageExecutionResult Result(IReadOnlyList<StageItemResult> results, string itemId) =>
          results.Single(result => result.ItemId == itemId).Result;

  private static void WriteTestStill(string path, int width, int height)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var image = Image.Black(width, height) + new[] { 32d, 96d, 160d };
    image.Jpegsave(path, q: 90, keep: Enums.ForeignKeep.None);
  }

  private static (int Width, int Height) ReadStillSize(string path)
  {
    LibvipsRuntime.EnsureConfigured();
    using var image = Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error, revalidate: true);
    return (image.Width, image.Height);
  }

  private static void WriteCornerMarkedStill(string path, int width, int height)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var pixels = new byte[checked(width * height * 3)];
    for (var y = 0; y < height; y++)
    {
      for (var x = 0; x < width; x++)
      {
        var index = ((y * width) + x) * 3;
        var (r, g, b) = (x < width / 2, y < height / 2) switch
        {
          (true, true) => (byte.MaxValue, (byte)0, (byte)0),
          (false, true) => ((byte)0, byte.MaxValue, (byte)0),
          (true, false) => ((byte)0, (byte)0, byte.MaxValue),
          _ => (byte.MaxValue, byte.MaxValue, byte.MaxValue),
        };
        pixels[index] = r;
        pixels[index + 1] = g;
        pixels[index + 2] = b;
      }
    }

    using var image = Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
    image.Pngsave(path);
  }

  private static double[] ReadPixel(string path, int x, int y)
  {
    LibvipsRuntime.EnsureConfigured();
    using var image = Image.NewFromFile(path, access: Enums.Access.Random, failOn: Enums.FailOn.Error, revalidate: true);
    return image.Getpoint(x, y);
  }

  private static bool ColorMatches(double[] pixel, (double R, double G, double B) expected) =>
          pixel.Length >= 3
          && Math.Abs(pixel[0] - expected.R) < 40
          && Math.Abs(pixel[1] - expected.G) < 40
          && Math.Abs(pixel[2] - expected.B) < 40;

  /// <summary>Writes the first tier file, then fails.</summary>
  private sealed class FailAfterFirstTierEncoder : IThumbnailArtifactEncoder
  {
    public const string Message = "Forced encode failure after the first tier.";

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
    {
      new ThumbnailStubEncoder().Encode(requests[0]);
      throw new InvalidOperationException(Message);
    }
  }

  /// <summary>Encodes with the real encoder and counts the passes over the decoded still.</summary>
  private sealed class CountingThumbnailEncoder : IThumbnailArtifactEncoder
  {
    private readonly Action onPass;

    public CountingThumbnailEncoder(Action onPass)
    {
      this.onPass = onPass;
    }

    public int TierCount { get; private set; }

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
    {
      onPass();
      var render = new ThumbnailArtifactFiles().EncodeAll(requests, cancellationToken);
      TierCount = render.Files.Count;
      return render;
    }
  }

  private sealed class FailingForMediaEncoder : IThumbnailArtifactEncoder
  {
    public const string Message = "Forced encode failure for lane test.";

    private readonly string failingMediaId;

    public FailingForMediaEncoder(string failingMediaId)
    {
      this.failingMediaId = failingMediaId;
    }

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
    {
      if (Path.GetFileName(requests[0].DestinationPath).StartsWith(failingMediaId + "_", StringComparison.Ordinal))
      {
        throw new InvalidOperationException(Message);
      }

      return new ThumbnailStubEncoder().EncodeAll(requests, cancellationToken);
    }
  }
}
