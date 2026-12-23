using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// Unit, security/fuzz, routing, and real bundled-tool end-to-end tests for Cross-OS Format Parity:
/// bundled LibRaw (<c>dcraw_emu</c>), native C# <see cref="OraArchive"/>, <see cref="EipArchive"/>,
/// <see cref="AriRawDecoder"/>, and FFmpeg 7.1 still/video format routing.
/// </summary>
internal static class CrossOsFormatParityTests
{
  public static void Run(string repoRoot)
  {
    OraArchiveRejectsMalformedAndAdversarialZips();
    EipArchiveRejectsMalformedAndAdversarialZips();
    AriRawDecoderValidatesHeadersAndDecodesSyntheticFrames();
    LibRawIsPrimaryFullRawDecoderWithRetryAndImageMagickFallback();
    FfmpegStillRouteUsesUniversalExrFilterAndFallsBackToImageMagick();
    DecodesAll25CrossOsParityFormatsAndJpeg2000EndToEnd(repoRoot);
    ExtractsMetadataFromAriEipAndOraEndToEnd(repoRoot);
    Console.WriteLine("CrossOsFormatParityTests passed.");
  }

  private static void OraArchiveRejectsMalformedAndAdversarialZips()
  {
    var root = CreateTempRoot("minnex-ora-sec");
    try
    {
      Require(!OraArchive.TryInspect(Path.Combine(root, "missing.ora"), out _, out _), "Missing .ora must fail.");

      var zero = Path.Combine(root, "zero.ora");
      File.WriteAllBytes(zero, Array.Empty<byte>());
      Require(!OraArchive.TryInspect(zero, out _, out _), "0-byte .ora must fail.");

      var plainText = Path.Combine(root, "text.ora");
      File.WriteAllText(plainText, "not a zip archive at all");
      Require(!OraArchive.TryInspect(plainText, out _, out _), "Plain text .ora must fail.");

      var emptyZip = Path.Combine(root, "empty.ora");
      using (var archive = ZipFile.Open(emptyZip, ZipArchiveMode.Create))
      {
      }

      Require(!OraArchive.TryInspect(emptyZip, out _, out _), "Empty ZIP .ora must fail.");

      var corruptZip = Path.Combine(root, "corrupt.ora");
      File.WriteAllBytes(corruptZip, new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0xFF, 0xFF });
      Require(!OraArchive.TryInspect(corruptZip, out _, out _), "Corrupt ZIP .ora must fail.");

      var validPng = MakeMinimalPngBytes(16, 12);

      // Wrong mimetype
      var wrongMime = WriteZip(Path.Combine(root, "wrong-mime.ora"),
          ("mimetype", Encoding.ASCII.GetBytes("application/x-krita"), CompressionLevel.NoCompression),
          ("mergedimage.png", validPng, CompressionLevel.NoCompression));
      Require(!OraArchive.TryInspect(wrongMime, out _, out var mimeErr) && mimeErr!.Contains("mimetype", StringComparison.OrdinalIgnoreCase),
          $"Wrong mimetype .ora must be rejected; got '{mimeErr}'.");

      // Missing mergedimage.png and Thumbnails/thumbnail.png
      var noStill = WriteZip(Path.Combine(root, "no-still.ora"),
          ("mimetype", Encoding.ASCII.GetBytes("image/openraster"), CompressionLevel.NoCompression),
          ("stack.xml", Encoding.UTF8.GetBytes("<image w=\"16\" h=\"12\"/>"), CompressionLevel.NoCompression));
      Require(!OraArchive.TryInspect(noStill, out _, out _), ".ora without mergedimage.png or thumbnail must fail.");

      // Non-PNG bytes inside mergedimage.png
      var fakePng = WriteZip(Path.Combine(root, "fake-png.ora"),
          ("mimetype", Encoding.ASCII.GetBytes("image/openraster"), CompressionLevel.NoCompression),
          ("mergedimage.png", Encoding.ASCII.GetBytes("definitely not a png header"), CompressionLevel.NoCompression));
      var outPng = Path.Combine(root, "out-fake.png");
      Require(!OraArchive.TryExtractMergedPngToFile(fakePng, outPng, out _, out _), "Non-PNG mergedimage.png must fail extraction.");
      Require(!File.Exists(outPng), "Failed .ora extraction must not leave a partial output file behind.");

      // Zip-slip traversal, rooted path, drive letter, NUL character
      foreach (var badEntry in new[] { "../evil.png", "sub/../../evil.png", "/etc/passwd", "\\windows\\win.ini", "C:drive.png", "bad\0name.png" })
      {
        var adversarial = WriteZip(Path.Combine(root, $"slip-{Guid.NewGuid():N}.ora"),
            ("mimetype", Encoding.ASCII.GetBytes("image/openraster"), CompressionLevel.NoCompression),
            ("mergedimage.png", validPng, CompressionLevel.NoCompression),
            (badEntry, Encoding.ASCII.GetBytes("x"), CompressionLevel.NoCompression));
        Require(!OraArchive.TryInspect(adversarial, out _, out _), $"Adversarial .ora entry path '{badEntry}' must be rejected.");
      }

      // Entry count bomb (>512)
      var tooManyPath = Path.Combine(root, "too-many.ora");
      using (var archive = ZipFile.Open(tooManyPath, ZipArchiveMode.Create))
      {
        WriteEntry(archive, "mimetype", Encoding.ASCII.GetBytes("image/openraster"), CompressionLevel.NoCompression);
        WriteEntry(archive, "mergedimage.png", validPng, CompressionLevel.NoCompression);
        for (var i = 0; i <= OraArchive.MaxEntryCount; i++)
        {
          WriteEntry(archive, $"data/layer-{i}.bin", new byte[] { 1 }, CompressionLevel.NoCompression);
        }
      }

      Require(!OraArchive.TryInspect(tooManyPath, out _, out _), ".ora with > MaxEntryCount entries must be rejected.");

      // Compression-ratio zip bomb (>100:1 over 1 MiB threshold)
      var bombPayload = new byte[4 * 1024 * 1024]; // 4 MiB of zeros compresses > 1000:1
      var zipBomb = WriteZip(Path.Combine(root, "bomb.ora"),
          ("mimetype", Encoding.ASCII.GetBytes("image/openraster"), CompressionLevel.NoCompression),
          ("mergedimage.png", validPng, CompressionLevel.NoCompression),
          ("data/zeros.bin", bombPayload, CompressionLevel.SmallestSize));
      Require(!OraArchive.TryInspect(zipBomb, out _, out var bombErr) && bombErr!.Contains("ratio", StringComparison.OrdinalIgnoreCase),
          $"Zip bomb .ora must be rejected by compression ratio guard; got '{bombErr}'.");

      // Valid fallback to Thumbnails/thumbnail.png when mergedimage.png is absent
      var fallbackOra = WriteZip(Path.Combine(root, "fallback.ora"),
          ("mimetype", Encoding.ASCII.GetBytes("image/openraster"), CompressionLevel.NoCompression),
          ("stack.xml", Encoding.UTF8.GetBytes("<image w=\"16\" h=\"12\"/>"), CompressionLevel.NoCompression),
          ("Thumbnails/thumbnail.png", validPng, CompressionLevel.NoCompression));
      var extractedFallback = Path.Combine(root, "fallback-out.png");
      Require(OraArchive.TryExtractMergedPngToFile(fallbackOra, extractedFallback, out var info, out var fallbackErr),
          $"Valid .ora with Thumbnails/thumbnail.png must extract: {fallbackErr}");
      Require(info is { CanvasWidth: 16, CanvasHeight: 12, PrimaryStillEntryName: "Thumbnails/thumbnail.png" },
          $"Unexpected .ora inspection result: {info}.");
      Require(File.Exists(extractedFallback) && new FileInfo(extractedFallback).Length == validPng.Length,
          "Extracted .ora PNG size must match.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void EipArchiveRejectsMalformedAndAdversarialZips()
  {
    var root = CreateTempRoot("minnex-eip-sec");
    try
    {
      Require(!EipArchive.TryInspect(Path.Combine(root, "missing.eip"), out _, out _), "Missing .eip must fail.");

      var zero = Path.Combine(root, "zero.eip");
      File.WriteAllBytes(zero, Array.Empty<byte>());
      Require(!EipArchive.TryInspect(zero, out _, out _), "0-byte .eip must fail.");

      var plainText = Path.Combine(root, "text.eip");
      File.WriteAllText(plainText, "plain text");
      Require(!EipArchive.TryInspect(plainText, out _, out _), "Plain text .eip must fail.");

      var emptyZip = Path.Combine(root, "empty.eip");
      using (var archive = ZipFile.Open(emptyZip, ZipArchiveMode.Create))
      {
      }

      Require(!EipArchive.TryInspect(emptyZip, out _, out _), "Empty ZIP .eip must fail.");

      var fakeRaw = new byte[] { 0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00 };

      // No allowlisted RAW inside
      var noRaw = WriteZip(Path.Combine(root, "no-raw.eip"),
          ("settings.cos", Encoding.UTF8.GetBytes("<IMG/>"), CompressionLevel.NoCompression),
          ("payload.exe", Encoding.ASCII.GetBytes("MZ"), CompressionLevel.NoCompression));
      Require(!EipArchive.TryInspect(noRaw, out _, out _), ".eip without an allowlisted inner RAW must fail.");

      // Zip-slip & invalid paths
      foreach (var badEntry in new[] { "../escape.iiq", "nested/../../escape.dng", "/etc/shadow.iiq", "C:evil.iiq", "null\0byte.iiq" })
      {
        var adversarial = WriteZip(Path.Combine(root, $"slip-{Guid.NewGuid():N}.eip"),
            (badEntry, fakeRaw, CompressionLevel.NoCompression));
        Require(!EipArchive.TryInspect(adversarial, out _, out _), $"Adversarial .eip path '{badEntry}' must be rejected.");
      }

      // Entry count bomb (>64)
      var tooManyPath = Path.Combine(root, "too-many.eip");
      using (var archive = ZipFile.Open(tooManyPath, ZipArchiveMode.Create))
      {
        WriteEntry(archive, "photo.iiq", fakeRaw, CompressionLevel.NoCompression);
        for (var i = 0; i <= EipArchive.MaxEntryCount; i++)
        {
          WriteEntry(archive, $"extra-{i}.cos", new byte[] { 1 }, CompressionLevel.NoCompression);
        }
      }

      Require(!EipArchive.TryInspect(tooManyPath, out _, out _), ".eip exceeding MaxEntryCount must be rejected.");

      // Compression-ratio bomb
      var bombPayload = new byte[4 * 1024 * 1024];
      var zipBomb = WriteZip(Path.Combine(root, "bomb.eip"),
          ("photo.iiq", fakeRaw, CompressionLevel.NoCompression),
          ("bomb.cos", bombPayload, CompressionLevel.SmallestSize));
      Require(!EipArchive.TryInspect(zipBomb, out _, out var bombErr) && bombErr!.Contains("ratio", StringComparison.OrdinalIgnoreCase),
          $"Zip bomb .eip must be rejected by compression ratio guard; got '{bombErr}'.");

      // Valid .eip extracts strictly to safe allowlisted filename 'inner.<ext>' regardless of nested folder name
      var validEip = WriteZip(Path.Combine(root, "valid.eip"),
          ("nested/PhaseOne Shot #1.IIQ", fakeRaw, CompressionLevel.NoCompression),
          ("nested/PhaseOne Shot #1.cos", Encoding.UTF8.GetBytes("<IMG/>"), CompressionLevel.NoCompression));
      var extractDir = Path.Combine(root, "extracted");
      Require(EipArchive.TryExtractPrimaryRawToDirectory(validEip, extractDir, out var extractedPath, out var innerFormat, out var extractErr),
          $"Valid .eip must extract cleanly: {extractErr}");
      Require(innerFormat == "iiq" && Path.GetFileName(extractedPath) == "inner.iiq",
          $"Extracted .eip filename must be sanitized to 'inner.iiq'; got '{extractedPath}' ({innerFormat}).");
      Require(File.ReadAllBytes(extractedPath!).SequenceEqual(fakeRaw), "Extracted .eip RAW payload bytes must match.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void AriRawDecoderValidatesHeadersAndDecodesSyntheticFrames()
  {
    var root = CreateTempRoot("minnex-ari-sec");
    try
    {
      Require(!AriRawDecoder.TryReadHeader(Path.Combine(root, "missing.ari"), out _, out _), "Missing .ari must fail.");

      // Too short / 0-byte
      Require(!AriRawDecoder.TryParseHeader(Array.Empty<byte>(), 0, out _, out _), "0-byte .ari must fail.");
      Require(!AriRawDecoder.TryParseHeader(new byte[100], 100, out _, out _), "Truncated <256 byte .ari must fail.");

      // Valid baseline LE header (32x24)
      var validLe = BuildSyntheticAri(32, 24, littleEndian: true);
      Require(AriRawDecoder.TryParseHeader(validLe, validLe.Length, out var leHeader, out var leErr) && leHeader is not null,
          $"Synthetic LE .ari must parse: {leErr}");
      Require(leHeader is { Width: 32, Height: 24, Version: 3, Make: "ARRI", Model: "ALEXA Mini", Iso: 800, WhiteBalanceKelvin: 5600 },
          $"Unexpected LE .ari header fields: {leHeader}.");

      // Bad magic
      var badMagic = (byte[])validLe.Clone();
      badMagic[0] = (byte)'X';
      Require(!AriRawDecoder.TryParseHeader(badMagic, badMagic.Length, out _, out _), "Bad magic .ari must fail.");

      // Bad byte-order marker
      var badEndian = (byte[])validLe.Clone();
      badEndian[4] = 0xAA;
      Require(!AriRawDecoder.TryParseHeader(badEndian, badEndian.Length, out _, out _), "Bad byte-order marker .ari must fail.");

      // Unsupported version != 3
      var badVer = (byte[])validLe.Clone();
      BinaryPrimitives.WriteUInt32LittleEndian(badVer.AsSpan(0x0C, 4), 2u);
      Require(!AriRawDecoder.TryParseHeader(badVer, badVer.Length, out _, out _), "Version != 3 .ari must fail.");

      // Header size out of bounds (too small, too large, > fileLength)
      foreach (var badHeaderSize in new uint[] { 64u, (uint)(AriRawDecoder.MaxHeaderSize + 16), (uint)(validLe.Length + 64) })
      {
        var mutated = (byte[])validLe.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(0x08, 4), badHeaderSize);
        Require(!AriRawDecoder.TryParseHeader(mutated, mutated.Length, out _, out _), $"Out-of-bounds headerSize {badHeaderSize} must fail.");
      }

      // Invalid dimensions: zero, < MinDimension, odd, > MaxDimension, > MaxPixelCount (12000x10000 = 120 MP)
      foreach (var (w, h) in new (uint, uint)[] { (0, 24), (8, 24), (33, 24), (32, 25), (20000, 24), (12000, 10000) })
      {
        var mutated = (byte[])validLe.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(0x14, 4), w);
        BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(0x18, 4), h);
        Require(!AriRawDecoder.TryParseHeader(mutated, 1_000_000_000L, out _, out _), $"Invalid .ari dimensions {w}x{h} must fail.");
      }

      // Payload offset < headerSize or payload exceeds fileLength
      var badOffset = (byte[])validLe.Clone();
      BinaryPrimitives.WriteUInt32LittleEndian(badOffset.AsSpan(0x44, 4), 128u);
      Require(!AriRawDecoder.TryParseHeader(badOffset, badOffset.Length, out _, out _), "Payload offset inside header must fail.");
      Require(!AriRawDecoder.TryParseHeader(validLe, validLe.Length - 1, out _, out _), "Truncated pixel payload must fail.");

      // NaN / Infinity / negative WB gains must clamp cleanly instead of failing or throwing
      var wildGains = (byte[])validLe.Clone();
      BinaryPrimitives.WriteSingleLittleEndian(wildGains.AsSpan(0x64, 4), float.NaN);
      BinaryPrimitives.WriteSingleLittleEndian(wildGains.AsSpan(0x68, 4), float.PositiveInfinity);
      BinaryPrimitives.WriteSingleLittleEndian(wildGains.AsSpan(0x6C, 4), -5.0f);
      Require(AriRawDecoder.TryParseHeader(wildGains, wildGains.Length, out var clampedHeader, out _) && clampedHeader is not null,
          "Non-finite/negative WB gains must clamp cleanly.");
      Require(float.IsFinite(clampedHeader!.RedGain) && clampedHeader.RedGain > 0
              && float.IsFinite(clampedHeader.GreenGain) && clampedHeader.GreenGain > 0
              && float.IsFinite(clampedHeader.BlueGain) && clampedHeader.BlueGain > 0,
          $"Clamped WB gains must be finite and positive; got ({clampedHeader.RedGain}, {clampedHeader.GreenGain}, {clampedHeader.BlueGain}).");

      // Decode both LE and BE synthetic .ari files (with identical logical Bayer values packed
      // according to each file's endianness) and verify they produce byte-identical sRGB PNG pixels!
      byte[]? lePixels = null;
      byte[]? bePixels = null;
      foreach (var littleEndian in new[] { true, false })
      {
        var bytes = BuildSyntheticAri(64, 48, littleEndian);
        var ariPath = Path.Combine(root, littleEndian ? "synth-le.ari" : "synth-be.ari");
        var pngPath = Path.Combine(root, littleEndian ? "synth-le.png" : "synth-be.png");
        File.WriteAllBytes(ariPath, bytes);
        Require(AriRawDecoder.TryDecodeToPngFile(ariPath, pngPath, 2048, out var decodedHeader, out var decodeErr),
            $"Synthetic {(littleEndian ? "LE" : "BE")} .ari decode failed: {decodeErr}");
        Require(decodedHeader is { Width: 64, Height: 48 } && decodedHeader.IsLittleEndian == littleEndian,
            $"Decoded synthetic .ari header mismatch: {decodedHeader}.");
        using var img = Image.NewFromFile(pngPath);
        Require(img.Width == 32 && img.Height == 24 && img.Bands == 3,
            $"Half-res Bayer quad PNG of 64x48 .ari must load in libvips as 32x24 RGB; got {img.Width}x{img.Height}x{img.Bands}.");
        var pixels = img.WriteToMemory<byte>();
        if (littleEndian)
        {
          lePixels = pixels;
        }
        else
        {
          bePixels = pixels;
        }
      }

      Require(lePixels is not null && bePixels is not null && lePixels.SequenceEqual(bePixels),
          "Big-endian and little-endian ARRIRAW v3 files encoding the same Bayer samples must unpack to identical RGB pixels.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void LibRawIsPrimaryFullRawDecoderWithRetryAndImageMagickFallback()
  {
    var root = CreateTempRoot("minnex-libraw-route");
    try
    {
      var rawPath = Path.Combine(root, "sample.iiq");
      File.WriteAllBytes(rawPath, new byte[] { 0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00 });

      // 1. Primary path: dcraw_emu runs with -w -o 1 -T -Z <output>
      var primaryRunner = new ScriptedToolRunner((exe, args) =>
      {
        var outPath = args[args.ToList().IndexOf("-Z") + 1];
        WriteSolidTiff(outPath, 160, 120);
        return (true, null);
      });
      var primaryAdapter = new ProductionMediaDecodeAdapter(
          new MediaDecodeToolOptions(DcrawEmuPath: "test-dcraw_emu", MagickPath: "test-magick", WorkspaceRoot: root),
          formatCatalog: null,
          VersionLocator(path => path.EndsWith("test-dcraw_emu", StringComparison.Ordinal) || path.EndsWith("test-magick", StringComparison.Ordinal)),
          primaryRunner);
      using (var decoded = primaryAdapter.Decode(
          new MediaDecodeRequest(rawPath, "iiq", new MediaDecodeSettings(RawPreferEmbeddedPreview: false)),
          CancellationToken.None))
      {
        Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.RawFull && decoded.DecoderTool == "dcraw_emu",
            $"LibRaw full RAW decode must succeed with RawFull/dcraw_emu; got {decoded.Success} {decoded.DecodePath} ({decoded.DecoderTool}): {decoded.Message}");
        Require(primaryRunner.Calls.Count == 1 && primaryRunner.Calls[0].Executable.EndsWith("test-dcraw_emu", StringComparison.Ordinal),
            $"dcraw_emu must be called once as primary full RAW decoder; calls: {string.Join(", ", primaryRunner.Calls.Select(c => c.Executable))}.");
        Require(primaryRunner.Calls[0].Arguments.Contains("-w", StringComparer.Ordinal)
                && primaryRunner.Calls[0].Arguments.Contains("-T", StringComparer.Ordinal)
                && !primaryRunner.Calls[0].Arguments.Contains("-h", StringComparer.Ordinal),
            "Default-size dcraw_emu call must include -w and -T without -h.");
      }

      // 1b. Large-sensor optimization: when FallbackWidth/Height > 2x MaxProxyDimension, dcraw_emu uses -h (half-size)
      var largeRunner = new ScriptedToolRunner((exe, args) =>
      {
        var outPath = args[args.ToList().IndexOf("-Z") + 1];
        WriteSolidTiff(outPath, 2048, 1536);
        return (true, null);
      });
      var largeAdapter = new ProductionMediaDecodeAdapter(
          new MediaDecodeToolOptions(DcrawEmuPath: "test-dcraw_emu", WorkspaceRoot: root),
          formatCatalog: null,
          VersionLocator(path => path.EndsWith("test-dcraw_emu", StringComparison.Ordinal)),
          largeRunner);
      using (var decoded = largeAdapter.Decode(
          new MediaDecodeRequest(rawPath, "iiq", new MediaDecodeSettings(RawPreferEmbeddedPreview: false), FallbackWidth: 8000, FallbackHeight: 6000),
          CancellationToken.None))
      {
        Require(decoded.Success && decoded.DecoderTool == "dcraw_emu", "Large-sensor LibRaw decode must succeed.");
        Require(largeRunner.Calls.Single().Arguments.Contains("-h", StringComparer.Ordinal),
            "Large-sensor (>2x MaxProxyDimension) full RAW decode must pass -h to dcraw_emu to cut temp TIFF I/O by 4x.");
      }

      // 2. Retry without -w when -w fails
      var retryCount = 0;
      var retryRunner = new ScriptedToolRunner((exe, args) =>
      {
        retryCount++;
        if (args.Contains("-w", StringComparer.Ordinal))
        {
          return (false, "Cannot compute camera white balance");
        }

        var outPath = args[args.ToList().IndexOf("-Z") + 1];
        WriteSolidTiff(outPath, 120, 90);
        return (true, null);
      });
      var retryAdapter = new ProductionMediaDecodeAdapter(
          new MediaDecodeToolOptions(DcrawEmuPath: "test-dcraw_emu", MagickPath: "test-magick", WorkspaceRoot: root),
          formatCatalog: null,
          VersionLocator(path => path.EndsWith("test-dcraw_emu", StringComparison.Ordinal)),
          retryRunner);
      using (var decoded = retryAdapter.Decode(
          new MediaDecodeRequest(rawPath, "iiq", new MediaDecodeSettings(RawPreferEmbeddedPreview: false)),
          CancellationToken.None))
      {
        Require(decoded.Success && retryCount == 2,
            $"dcraw_emu must retry without -w when -w fails; success={decoded.Success}, attempts={retryCount}.");
        Require(!retryRunner.Calls[1].Arguments.Contains("-w", StringComparer.Ordinal),
            "Second dcraw_emu attempt must omit -w.");
      }

      // 3. Fallback to ImageMagick when dcraw_emu fails
      var fallbackRunner = new ScriptedToolRunner((exe, args) =>
      {
        if (exe.EndsWith("test-dcraw_emu", StringComparison.Ordinal))
        {
          return (false, "Unsupported RAW variant");
        }

        WriteSolidPng(args[^1], 100, 80);
        return (true, null);
      });
      var fallbackAdapter = new ProductionMediaDecodeAdapter(
          new MediaDecodeToolOptions(DcrawEmuPath: "test-dcraw_emu", MagickPath: "test-magick", WorkspaceRoot: root),
          formatCatalog: null,
          VersionLocator(path => path.EndsWith("test-dcraw_emu", StringComparison.Ordinal) || path.EndsWith("test-magick", StringComparison.Ordinal)),
          fallbackRunner);
      using (var decoded = fallbackAdapter.Decode(
          new MediaDecodeRequest(rawPath, "iiq", new MediaDecodeSettings(RawPreferEmbeddedPreview: false)),
          CancellationToken.None))
      {
        Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.RawFull && decoded.DecoderTool == "imagemagick",
            $"Full RAW decode must fall back to ImageMagick when dcraw_emu fails: {decoded.Message}");
        Require(fallbackRunner.Calls.Any(c => c.Executable.EndsWith("test-dcraw_emu", StringComparison.Ordinal))
                && fallbackRunner.Calls.Last().Executable.EndsWith("test-magick", StringComparison.Ordinal),
            "Fallback path must try dcraw_emu first and fall back to magick.");
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void FfmpegStillRouteUsesUniversalExrFilterAndFallsBackToImageMagick()
  {
    var root = CreateTempRoot("minnex-ffmpeg-still-route");
    try
    {
      var exrPath = Path.Combine(root, "studio.exr");
      File.WriteAllBytes(exrPath, new byte[] { 0x76, 0x2F, 0x31, 0x01, 0x02, 0x00, 0x00, 0x00 });

      var runner = new ScriptedToolRunner((exe, args) =>
      {
        WriteSolidPng(args[^1], 128, 64);
        return (true, null);
      });
      var adapter = new ProductionMediaDecodeAdapter(
          new MediaDecodeToolOptions(FfmpegPath: "test-ffmpeg", MagickPath: "test-magick", WorkspaceRoot: root),
          formatCatalog: null,
          VersionLocator(path => path.EndsWith("test-ffmpeg", StringComparison.Ordinal)),
          runner);

      using (var decoded = adapter.Decode(new MediaDecodeRequest(exrPath, "exr"), CancellationToken.None))
      {
        Require(decoded.Success && decoded.DecodePath == FingerprintDecodePath.ImagePrep && decoded.DecoderTool == "ffmpeg",
            $"OpenEXR FFmpeg still decode must succeed via ImagePrep with DecoderTool=ffmpeg: {decoded.Message}");
        var args = runner.Calls.Single().Arguments;
        Require(!args.Contains("-apply_trc", StringComparer.Ordinal),
            "OpenEXR FFmpeg command must not use removed -apply_trc flag.");
        var vfIndex = args.ToList().IndexOf("-vf");
        Require(vfIndex >= 0 && args[vfIndex + 1].Contains("colorspace=iall=bt709:itrc=linear:all=bt709:trc=srgb", StringComparison.Ordinal),
            $"OpenEXR filter must apply universal linear-to-sRGB colorspace conversion; got '{(vfIndex >= 0 ? args[vfIndex + 1] : "<none>")}'.");
      }

      // Fallback to ImageMagick when ffmpeg is unavailable
      var fallbackRunner = new ScriptedToolRunner((exe, args) =>
      {
        WriteSolidPng(args[^1], 128, 64);
        return (true, null);
      });
      var fallbackAdapter = new ProductionMediaDecodeAdapter(
          new MediaDecodeToolOptions(FfmpegPath: "missing-ffmpeg", MagickPath: "test-magick", WorkspaceRoot: root),
          formatCatalog: null,
          VersionLocator(path => path.EndsWith("test-magick", StringComparison.Ordinal)),
          fallbackRunner);
      using (var decoded = fallbackAdapter.Decode(new MediaDecodeRequest(exrPath, "exr"), CancellationToken.None))
      {
        Require(decoded.Success && fallbackRunner.Calls.Single().Executable.EndsWith("test-magick", StringComparison.Ordinal),
            "FFmpeg-still formats must cleanly fall back to ImageMagick if ffmpeg is unavailable.");
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// End-to-end decode verification of ALL 25 newly added cross-OS parity formats plus JPEG 2000
  /// (<c>.jp2</c>, <c>.j2k</c>, <c>.jpc</c>) using the real hydrated <c>extended-formats</c> corpus
  /// and real bundled media tools (<c>dcraw_emu</c>, <c>ffmpeg</c>, <c>magick</c>, <c>exiftool</c>) + native decoders.
  /// </summary>
  private static void DecodesAll25CrossOsParityFormatsAndJpeg2000EndToEnd(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "extended-formats");

    var toolOptions = BuildRealToolOptions(repoRoot);
    var adapter = new ProductionMediaDecodeAdapter(toolOptions);
    var corpusRoot = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats");
    var manifestPaths = LoadExtendedFormatsPathsById(repoRoot);

    // Every single one of the 25 net-new extensions + 3 existing JPEG 2000 extensions routed through FFmpeg.
    var samples = new (string Format, string ItemId, bool IsRaw)[]
    {
      // 11 new RAWs (native AriRawDecoder, native EipArchive -> LibRaw, and 9 real CC0 camera RAWs via LibRaw)
      ("ari", "raw_pixls_ari_alexa_mini", true),
      ("eip", "raw_pixls_iiq_p40_plus_eip_package", true),
      ("iiq", "raw_pixls_iiq_p40_plus", true),
      ("kdc", "raw_pixls_kdc_dc120", true),
      ("mdc", "raw_pixls_mdc_rd_175", true),
      ("nrw", "raw_pixls_nrw_coolpix_b700", true),
      ("ori", "raw_pixls_ori_om_3", true),
      ("sr2", "raw_pixls_sr2_dsc_r1", true),
      ("srf", "raw_pixls_srf_dsc_f828", true),
      ("sti", "raw_pixls_sti_evolution_75", true),
      ("x3f", "raw_pixls_x3f_dp1", true),

      // 9 new rasters (FFmpeg stills: exr, j2c; ImageMagick zero-delegate stills: cin, dcm, dpx, farbfeld, ff, pcd, qoi)
      ("exr", "poly_haven_studio_small_03_1k_exr", false),
      ("j2c", "burkardt_underwater_bmx_j2c", false),
      ("cin", "burkardt_underwater_bmx_cin", false),
      ("dcm", "pydicom_mr_small_dcm", false),
      ("dpx", "burkardt_underwater_bmx_dpx", false),
      ("farbfeld", "burkardt_underwater_bmx_farbfeld", false),
      ("ff", "burkardt_underwater_bmx_ff", false),
      ("pcd", "burkardt_underwater_bmx_pcd", false),
      ("qoi", "burkardt_underwater_bmx_qoi", false),

      // 1 new editor/authoring archive (native OraArchive -> libvips)
      ("ora", "burkardt_underwater_bmx_ora_package", false),

      // 4 new video containers (bundled LGPL FFmpeg 7.1)
      ("wtv", "commons_sintel_extract_wtv_transcode", false),
      ("ismv", "commons_sintel_extract_ismv_transcode", false),
      ("dvr-ms", "commons_sintel_extract_dvr_ms_transcode", false),
      ("ogm", "commons_xacti_ac8ex_sample_ogm_alias", false),

      // Existing JPEG 2000 stills now routed through bundled FFmpeg for macOS cross-OS parity
      ("jp2", "imagemagick_input_jp2", false),
      ("j2k", "imagemagick_input_j2k", false),
      ("jpc", "imagemagick_input_jpc", false),
    };

    var resolved = new List<(string Format, string RelativePath, string FullPath, bool IsRaw)>(samples.Length);
    var missing = new List<string>();
    foreach (var sample in samples)
    {
      Require(manifestPaths.TryGetValue(sample.ItemId, out var relativePath),
          $"extended-formats.manifest.json must contain item '{sample.ItemId}'.");
      var fullPath = Path.Combine(corpusRoot, relativePath!);
      if (!File.Exists(fullPath))
      {
        missing.Add(relativePath!);
      }

      resolved.Add((sample.Format, relativePath!, fullPath, sample.IsRaw));
    }

    if (missing.Count > 0)
    {
      throw new GroupSkippedException(
          $"hydrated extended-formats cross-OS parity samples; {missing.Count} missing: {string.Join(", ", missing.Take(5))}");
    }

    var decodedSummary = new List<string>(resolved.Count);
    foreach (var sample in resolved)
    {
      var fullPath = sample.FullPath;

      // Default decode path (exercises embedded RAW preview when present, native ORA/ARI/EIP, FFmpeg stills/videos, ImageMagick stills)
      var (defaultPath, defaultWidth, defaultHeight) = adapter.Decode(
          new MediaDecodeRequest(fullPath, sample.Format),
          decoded =>
          {
            Require(decoded.Success && !string.IsNullOrWhiteSpace(decoded.StillImagePath),
                $".{sample.Format} ({sample.RelativePath}) default decode failed: [{decoded.WarningType}] {decoded.Message}");
            using var image = Image.NewFromFile(decoded.StillImagePath!);
            Require(image.Width > 0 && image.Height > 0,
                $".{sample.Format} decoded still has non-positive dimensions {image.Width}x{image.Height}.");
            Require(image.Bands >= 1, $".{sample.Format} decoded still has no bands.");
            // Force libvips to actually materialize pixel bytes
            var thumb = image.ThumbnailImage(64);
            using (thumb)
            {
              var bytes = thumb.WriteToMemory<byte>();
              Require(bytes.Length > 0, $".{sample.Format} thumbnail pixels were empty.");
            }

            return (decoded.DecodePath, image.Width, image.Height);
          },
          CancellationToken.None);

      // For ALL RAW formats, also force RawPreferEmbeddedPreview = false so LibRaw (dcraw_emu) / AriRawDecoder / EipArchive -> LibRaw
      // is genuinely exercised end-to-end instead of relying only on embedded JPEG previews.
      if (sample.IsRaw)
      {
        var (fullDecodePath, fullWidth, fullHeight) = adapter.Decode(
            new MediaDecodeRequest(fullPath, sample.Format, new MediaDecodeSettings(RawPreferEmbeddedPreview: false)),
            decoded =>
            {
              Require(decoded.Success && !string.IsNullOrWhiteSpace(decoded.StillImagePath),
                  $".{sample.Format} ({sample.RelativePath}) full RAW decode (LibRaw/native) failed: [{decoded.WarningType}] {decoded.Message}");
              Require(decoded.DecodePath == FingerprintDecodePath.RawFull,
                  $".{sample.Format} with RawPreferEmbeddedPreview=false must report RawFull; got {decoded.DecodePath}.");
              using var image = Image.NewFromFile(decoded.StillImagePath!);
              Require(image.Width > 0 && image.Height > 0 && Math.Max(image.Width, image.Height) <= 2048,
                  $".{sample.Format} full RAW decoded still must be positive and bounded to 2048px; got {image.Width}x{image.Height}.");
              using var thumb = image.ThumbnailImage(64);
              Require(thumb.WriteToMemory<byte>().Length > 0, $".{sample.Format} full RAW pixels were empty.");
              return (decoded.DecodePath, image.Width, image.Height);
            },
            CancellationToken.None);
        decodedSummary.Add($".{sample.Format}({defaultPath}:{defaultWidth}x{defaultHeight}, {fullDecodePath}:{fullWidth}x{fullHeight})");
      }
      else
      {
        decodedSummary.Add($".{sample.Format}({defaultPath}:{defaultWidth}x{defaultHeight})");
      }
    }

    Console.WriteLine($"  End-to-end decoded all {resolved.Count} cross-OS parity & JPEG 2000 formats: {string.Join(", ", decodedSummary)}.");
  }

  private static void ExtractsMetadataFromAriEipAndOraEndToEnd(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    var corpusRoot = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats");
    var manifestPaths = LoadExtendedFormatsPathsById(repoRoot);
    var ariPath = Path.Combine(corpusRoot, manifestPaths["raw_pixls_ari_alexa_mini"]);
    var eipPath = Path.Combine(corpusRoot, manifestPaths["raw_pixls_iiq_p40_plus_eip_package"]);
    var oraPath = Path.Combine(corpusRoot, manifestPaths["burkardt_underwater_bmx_ora_package"]);
    if (!File.Exists(ariPath) || !File.Exists(eipPath) || !File.Exists(oraPath))
    {
      throw new GroupSkippedException("hydrated .ari/.eip/.ora samples in testdata/corpora/extended-formats");
    }

    Require(AriRawDecoder.TryReadHeader(ariPath, out var ariHeader, out var ariErr) && ariHeader is not null,
        $"Real ARRI .ari header read failed: {ariErr}");
    Require(ariHeader is { Width: 3424, Height: 2202, Make: "ARRI" },
        $"Expected ARRI ALEXA Mini 3424x2202, got {ariHeader}.");

    Require(EipArchive.TryInspect(eipPath, out var eipInfo, out var eipErr) && eipInfo is not null,
        $"Real Capture One .eip inspect failed: {eipErr}");
    Require(eipInfo!.PrimaryRawFormat == "iiq" && eipInfo.SettingsEntryNames.Any(name => name.EndsWith(".cos", StringComparison.OrdinalIgnoreCase)),
        $"Expected .eip containing .iiq + .cos; got {eipInfo}.");

    Require(OraArchive.TryInspect(oraPath, out var oraInfo, out var oraErr) && oraInfo is not null,
        $"Real OpenRaster .ora inspect failed: {oraErr}");
    Require(oraInfo is { CanvasWidth: 1076, CanvasHeight: 773, PrimaryStillEntryName: "mergedimage.png" },
        $"Expected .ora 1076x773 mergedimage.png; got {oraInfo}.");
  }

  private static Dictionary<string, string> LoadExtendedFormatsPathsById(string repoRoot)
  {
    var manifestPath = Path.Combine(repoRoot, "testdata", "manifests", "extended-formats.manifest.json");
    using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
    var map = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
    {
      map[item.GetProperty("id").GetString()!] = item.GetProperty("relative_path").GetString()!;
    }

    return map;
  }

  private static MediaDecodeToolOptions BuildRealToolOptions(string repoRoot)
  {
    var bundledRoot = Path.Combine(repoRoot, "build", "local-sidecar", "tools");
    string? Pick(string unixName, string winName)
    {
      if (!Directory.Exists(bundledRoot))
      {
        return null;
      }

      var fileName = OperatingSystem.IsWindows() ? winName : unixName;
      var candidate = Path.Combine(bundledRoot, fileName);
      return File.Exists(candidate) ? candidate : null;
    }

    return new MediaDecodeToolOptions(
        ExiftoolPath: Pick("exiftool", "exiftool.exe"),
        FfmpegPath: Pick("ffmpeg", "ffmpeg.exe"),
        MagickPath: Pick("magick", "magick.exe"),
        DcrawEmuPath: Pick("dcraw_emu", "dcraw_emu.exe"));
  }

  private static byte[] BuildSyntheticAri(int width, int height, bool littleEndian)
  {
    const int headerSize = 4096;
    var packedBytes = (width * height * 3) / 2;
    var data = new byte[headerSize + packedBytes];
    var span = data.AsSpan();

    "ARRI"u8.CopyTo(span[..4]);
    WriteU32(span, 0x04, 0x78563412u, littleEndian);
    WriteU32(span, 0x08, headerSize, littleEndian);
    WriteU32(span, 0x0C, 3u, littleEndian);
    WriteU32(span, 0x14, (uint)width, littleEndian);
    WriteU32(span, 0x18, (uint)height, littleEndian);
    WriteU32(span, 0x44, headerSize, littleEndian);
    WriteU32(span, 0x48, (uint)packedBytes, littleEndian);
    WriteU32(span, 0x5C, 5600u, littleEndian);
    WriteF32(span, 0x64, 1.8f, littleEndian);
    WriteF32(span, 0x68, 1.0f, littleEndian);
    WriteF32(span, 0x6C, 1.5f, littleEndian);
    WriteU32(span, 0x78, 256u, littleEndian);
    Encoding.ASCII.GetBytes("ALEXA Mini").CopyTo(span.Slice(0x2F8, 10));
    WriteU32(span, 0x7F8, 800u, littleEndian);

    // Pack deterministic 12-bit Bayer samples matching header endianness so LE and BE represent the same image
    var outIdx = headerSize;
    for (var y = 0; y < height; y++)
    {
      for (var x = 0; x < width; x += 2)
      {
        var p0 = (ushort)(280 + ((x * 29 + y * 53) % 3400));
        var p1 = (ushort)(280 + (((x + 1) * 29 + y * 53) % 3400));
        if (littleEndian)
        {
          data[outIdx++] = (byte)(p0 & 0xFF);
          data[outIdx++] = (byte)(((p0 >> 8) & 0x0F) | ((p1 & 0x0F) << 4));
          data[outIdx++] = (byte)((p1 >> 4) & 0xFF);
        }
        else
        {
          data[outIdx++] = (byte)((p0 >> 4) & 0xFF);
          data[outIdx++] = (byte)(((p0 & 0x0F) << 4) | ((p1 >> 8) & 0x0F));
          data[outIdx++] = (byte)(p1 & 0xFF);
        }
      }
    }

    return data;
  }

  private static void WriteU32(Span<byte> buffer, int offset, uint value, bool littleEndian)
  {
    if (littleEndian)
    {
      BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(offset, 4), value);
    }
    else
    {
      BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(offset, 4), value);
    }
  }

  private static void WriteF32(Span<byte> buffer, int offset, float value, bool littleEndian)
  {
    if (littleEndian)
    {
      BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset, 4), value);
    }
    else
    {
      BinaryPrimitives.WriteSingleBigEndian(buffer.Slice(offset, 4), value);
    }
  }

  private static byte[] MakeMinimalPngBytes(int width, int height)
  {
    using var img = Image.Black(width, height, bands: 3);
    return img.PngsaveBuffer();
  }

  private static void WriteSolidPng(string path, int width, int height)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var img = Image.Black(width, height, bands: 3);
    img.Pngsave(path);
  }

  private static void WriteSolidTiff(string path, int width, int height)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var img = Image.Black(width, height, bands: 3);
    img.Tiffsave(path);
  }

  private static string WriteZip(string path, params (string Name, byte[] Data, CompressionLevel Level)[] entries)
  {
    using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
    foreach (var (name, data, level) in entries)
    {
      WriteEntry(archive, name, data, level);
    }

    return path;
  }

  private static void WriteEntry(ZipArchive archive, string name, byte[] data, CompressionLevel level)
  {
    var entry = archive.CreateEntry(name, level);
    using var stream = entry.Open();
    stream.Write(data, 0, data.Length);
  }

  private static MetadataToolLocator VersionLocator(Func<string, bool> fileExists) =>
      new(
          new FakeVersionLauncher(),
          getEnvironmentVariable: _ => string.Empty,
          fileExists: fileExists,
          isWindows: false,
          bundledToolsRoot: "/minnex-tools");

  private static string CreateTempRoot(string prefix)
  {
    var root = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    return root;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class FakeVersionLauncher : IExternalProcessLauncher
  {
    public IExternalToolProcess Launch(ExternalToolProcessStartInfo startInfo) =>
        new FakeVersionProcess(
            startInfo.ExecutablePath.Contains("dcraw_emu", StringComparison.OrdinalIgnoreCase)
                ? "dcraw_emu: LibRaw 0.22.3 test"
                : "test-tool 1.0");
  }

  private sealed class FakeVersionProcess(string versionLine) : IExternalToolProcess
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
      return versionLine;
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

  private sealed class ScriptedToolRunner(Func<string, IReadOnlyList<string>, (bool Success, string? Error)> handler) : IPerceptualToolProcessRunner
  {
    public List<(string Executable, IReadOnlyList<string> Arguments)> Calls { get; } = new();

    public (bool Success, string? Error) Run(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
      Calls.Add((executable, arguments.ToArray()));
      return handler(executable, arguments);
    }

    public bool CaptureBinary(
        string executable,
        IReadOnlyList<string> arguments,
        string outputPath,
        long maximumBytes,
        CancellationToken cancellationToken,
        string? standardInput = null) =>
        false;
  }
}
