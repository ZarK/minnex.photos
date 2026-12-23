using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static class PerceptualHashTests
{
  public static void Run(string repoRoot)
  {
    ComputesKnownDhashBitOrder();
    ComputesKnownPhashMedianThreshold();
    ComputesKnownPhashTieCases();
    RejectsNonCanonicalPixelBuffers();
    DecodeOnceStoresGoldenHashesForEveryDecodePath(repoRoot);
  }

  private static void ComputesKnownDhashBitOrder()
  {
    var descending = new byte[PerceptualHash.DhashWidth * PerceptualHash.DhashHeight];
    for (var row = 0; row < PerceptualHash.DhashHeight; row++)
    {
      for (var column = 0; column < PerceptualHash.DhashWidth; column++)
      {
        descending[(row * PerceptualHash.DhashWidth) + column] = (byte)(255 - column);
      }
    }

    var dhash = PerceptualHash.ComputeDhash(descending);
    Require(FingerprintHashCodec.SignedIntegerToUInt64Hex(dhash) == "ffffffffffffffff", "A row that descends at every comparison must set all dHash bits MSB-first.");
  }

  private static void ComputesKnownPhashMedianThreshold()
  {
    var pixels = new byte[PerceptualHash.PhashSize * PerceptualHash.PhashSize];
    for (var y = 0; y < PerceptualHash.PhashSize; y++)
    {
      for (var x = 0; x < PerceptualHash.PhashSize; x++)
      {
        pixels[(y * PerceptualHash.PhashSize) + x] = (byte)(((x * 7) + (y * 11)) % 256);
      }
    }

    var phash = PerceptualHash.ComputePhash(pixels);
    Require(FingerprintHashCodec.SignedIntegerToUInt64Hex(phash) == "95c9953f600f5a71", "The 32x32 DCT and median threshold must retain the canonical fixture bit order.");
    Require(PerceptualHash.ComputePhash(pixels) == phash, "pHash must be deterministic across repeated calculations.");
  }

  private static void RejectsNonCanonicalPixelBuffers()
  {
    RequireThrows<ArgumentException>(() => PerceptualHash.ComputeDhash(new byte[71]), "dHash must reject non-9x8 inputs.");
    RequireThrows<ArgumentException>(() => PerceptualHash.ComputePhash(new byte[1023]), "pHash must reject non-32x32 inputs.");
  }

  private static void ComputesKnownPhashTieCases()
  {
    var flat = Enumerable.Repeat((byte)127, PerceptualHash.PhashSize * PerceptualHash.PhashSize).ToArray();
    Require(
            FingerprintHashCodec.SignedIntegerToUInt64Hex(PerceptualHash.ComputePhash(flat)) == "8000000000000000",
            "A constant image must retain only the mathematically non-zero DC bit.");

    var symmetric = new byte[PerceptualHash.PhashSize * PerceptualHash.PhashSize];
    for (var y = 0; y < PerceptualHash.PhashSize; y++)
    {
      for (var x = 0; x < PerceptualHash.PhashSize; x++)
      {
        var mirroredX = Math.Min(x, PerceptualHash.PhashSize - 1 - x);
        symmetric[(y * PerceptualHash.PhashSize) + x] = (byte)((mirroredX * 17 + y * 3) % 256);
      }
    }

    var symmetricHash = PerceptualHash.ComputePhash(symmetric);
    Require(
            FingerprintHashCodec.SignedIntegerToUInt64Hex(symmetricHash) == "820a088888880882",
            $"The fixed-point symmetric-image known answer changed: {FingerprintHashCodec.SignedIntegerToUInt64Hex(symmetricHash)}.");
  }


  /// <summary>
  /// The thumbnail stage's single decode stores these exact hashes, one corpus file per decode path.
  /// A libvips, ImageMagick, ffmpeg or preview change that moves a hash fails here and needs a hash
  /// version.
  /// </summary>
  private static void DecodeOnceStoresGoldenHashesForEveryDecodePath(string repoRoot)
  {
    var cases = new[]
    {
      new GoldenCase("realworld", "photos/coco_2017/val2017/000000000139.jpg", FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, 1, "07979f8f93d1c185", "95d3f8748359f805"),
      new GoldenCase("extended-formats", "photos/burkardt_data/png/underwater_bmx.png", FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, 1, "33331e0807333e27", "c044d7d595ec3cd8"),
      new GoldenCase("extended-formats", "photos/imagemagick/PerlMagick/t/tiff/input_truecolor.tif", FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, 1, "8e42480866167e3e", "8a39461fc52f8de1"),
      new GoldenCase("extended-formats", "photos/libheif/examples/example.heic", FingerprintDecodePath.FfmpegHeif, PerceptualInputArtifactClass.SourceDecode, PerceptualHashVersions.FfmpegHeif, "3f3f3e3213074770", "80c5f13fa6bb4899"),
      new GoldenCase("extended-formats", "photos/raw_pixls_us/Canon/EOS 40D/_MG_0154.CR2", FingerprintDecodePath.RawPreview, PerceptualInputArtifactClass.EmbeddedPreview, 4, "a010008280a38b8b", "96a344b35cbe43a9"),
      new GoldenCase("extended-formats", "photos/raw_pixls_us/Pentax/K10D/_IGP7284.PEF", FingerprintDecodePath.RawPreview, PerceptualInputArtifactClass.EmbeddedPreview, 4, "700e0e8425e58f3c", "9d0a6675231ff90c"),
      new GoldenCase("video", "videos/ucf101/CuttingInKitchen/v_CuttingInKitchen_g01_c01.avi", FingerprintDecodePath.FfmpegKeyframe, PerceptualInputArtifactClass.VideoKeyframe, 5, "424561e3f3f3f3a3", "962928d6776d26aa"),
      new GoldenCase("extended-formats", "photos/raw_pixls_us/Canon/EOS 40D/_MG_0154.CR2", FingerprintDecodePath.RawFull, PerceptualInputArtifactClass.RenderedProxy, 2, "a0100080a0a38b8b", "96a344b35cbe43aa"),
    };

    foreach (var testCase in cases)
    {
      TestResources.RequireCorpus(repoRoot, testCase.Profile);
      var path = Path.Combine(repoRoot, "testdata", "corpora", testCase.Profile, testCase.RelativePath.Replace('/', Path.DirectorySeparatorChar));
      Require(File.Exists(path), $"Golden decode fixture must be materialized: {testCase.RelativePath}.");
      using var database = ThumbnailTestSupport.CreateDatabase();
      ThumbnailTestSupport.SeedLibraryItem(database.Path, "media_golden", path, width: null, height: null, fileSize: new FileInfo(path).Length);
      var rawFull = testCase.DecodePath == FingerprintDecodePath.RawFull;
      using var jobParams = JsonDocument.Parse(rawFull ? """{"thumbnail":{"rawPreferEmbeddedPreview":false}}""" : "{}");

      var result = PipelineEngineTestSupport.RunLaneBatch(
              ThumbnailTestSupport.CreateExecutor(database, decoder: new ProductionMediaDecodeAdapter(), encoder: new ThumbnailArtifactFiles()),
              database.Path,
              "job_thumbnails",
              "subtask_thumbs",
              PipelineReferenceStages.GenerateThumbnailsStageId,
              new[] { new PipelineWorkItem("item_golden", 0, FilePath: null, DiscoveredFileId: null, "media_golden") },
              jobParams.RootElement).Single().Result;

      Require(result.Success, $"{testCase.RelativePath} must render: {result.ErrorMessage}");
      using var connection = ThumbnailTestSupport.OpenConnection(database.Path);
      using var command = connection.CreateCommand();
      var stored = new PerceptualHashRepository().FindByRevisionId(command, "media_golden")
              ?? throw new InvalidOperationException($"{testCase.RelativePath} must store a perceptual hash.");
      var dhashHex = FingerprintHashCodec.SignedIntegerToUInt64Hex(stored.Dhash!.Value);
      var phashHex = FingerprintHashCodec.SignedIntegerToUInt64Hex(stored.Phash!.Value);
      Require(
              stored.DecodePath == testCase.DecodePath && stored.ArtifactClass == testCase.ArtifactClass && stored.HashVersion == testCase.HashVersion,
              $"{testCase.RelativePath} must store {testCase.DecodePath}/{testCase.ArtifactClass} version {testCase.HashVersion}; got {stored.DecodePath}/{stored.ArtifactClass} version {stored.HashVersion}.");
      Require(dhashHex == testCase.DhashHex && phashHex == testCase.PhashHex, $"{testCase.RelativePath} ({testCase.DecodePath}) golden hash moved: got {dhashHex}/{phashHex}.");
    }
  }

  private sealed record GoldenCase(
          string Profile,
          string RelativePath,
          FingerprintDecodePath DecodePath,
          PerceptualInputArtifactClass ArtifactClass,
          int HashVersion,
          string DhashHex,
          string PhashHex);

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
}
