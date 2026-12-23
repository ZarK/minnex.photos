using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static class NarAndThmTests
{
  public static void Run()
  {
    ThmIsSidecarAndMatchesVideoExtensionsOnly();
    ThmCompanionStampMatchesVideosOnly();
    ThmExtractionMapsCameraAndExposureAndExcludesThumbnailDimensions();
    CorruptThmWarnsWithoutFailingCompanionVideo();
    NarIsDiscoverableAndRequiresZipMagic();
    NarInspectsLumiaStructureAndSelectsPrimaryStillByPriority();
    NarExtractsPrimaryStillAndMotionClipReadOnly();
    NarPrimaryStillMatchesStandaloneCopyAndExportsAsJpeg();
    NarNegativeCasesFailSafely();
    NarDecodesWithProductionAdapter();
  }

  private static void ThmIsSidecarAndMatchesVideoExtensionsOnly()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var thm = catalog.Classify(".thm");
    Require(thm is not null && thm.IsCompanionSidecar && !thm.IsDiscoverableMedia, ".thm must remain a companion sidecar and never be discovered as a standalone photo.");
    var thmUpper = catalog.Classify("MVI_0001.THM");
    Require(thmUpper is not null && thmUpper.IsCompanionSidecar && !thmUpper.IsDiscoverableMedia, ".THM must remain a companion sidecar.");

    using var root = TempRoot();
    var videoExtensions = new[] { ".avi", ".mov", ".mp4", ".mts", ".m2ts", ".3gp" };
    foreach (var ext in videoExtensions)
    {
      var stem = $"CLIP_{ext.TrimStart('.').ToUpperInvariant()}";
      var videoPath = WriteBytes(root.Path, $"{stem}{ext}", new byte[] { 0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p' });
      var thmPath = WriteBytes(root.Path, $"{stem}.THM", MinimalJpegBytes());
      var detector = new MetadataSidecarDetector();
      var candidates = detector.Detect(videoPath);
      Require(candidates.Any(c => c.SidecarType == MetadataSidecarDetector.VideoThmSidecarType
          && string.Equals(Path.GetFullPath(c.SidecarPath), Path.GetFullPath(thmPath), StringComparison.OrdinalIgnoreCase)),
          $"Expected .THM sidecar to pair with companion video '{ext}'.");
    }

    // A .thm beside a still JPEG must NOT pair as a video_thm sidecar.
    var photoPath = WriteBytes(root.Path, "IMG_1001.jpg", MinimalJpegBytes());
    WriteBytes(root.Path, "IMG_1001.thm", MinimalJpegBytes());
    var photoCandidates = new MetadataSidecarDetector().Detect(photoPath);
    Require(photoCandidates.All(c => c.SidecarType != MetadataSidecarDetector.VideoThmSidecarType),
        ".thm must not attach to non-video files such as .jpg.");

    // Orphan .thm stays left alone (not discoverable media).
    WriteBytes(root.Path, "ORPHAN_9999.THM", MinimalJpegBytes());
    var walker = new DiscoveryFileWalker(catalog);
    var discovered = walker.Walk(root.Path);
    Require(discovered.All(e => e.File is null || !e.File.RelativePath.EndsWith(".thm", StringComparison.OrdinalIgnoreCase)),
        "Paired and orphan .thm files must never be discovered as standalone photos.");
  }

  private static void ThmCompanionStampMatchesVideosOnly()
  {
    var entries = new[]
    {
      new FileSystemEntry("MVI_0042.AVI", false, 1024, 100, null, FileAttributes.Normal, 0, null),
      new FileSystemEntry("MVI_0042.THM", false, 5120, 200, null, FileAttributes.Normal, 0, null),
      new FileSystemEntry("IMG_0042.JPG", false, 2048, 300, null, FileAttributes.Normal, 0, null),
      new FileSystemEntry("IMG_0042.THM", false, 5120, 400, null, FileAttributes.Normal, 0, null),
    };
    var stamps = CompanionStamps.Of(entries, metaEntries: null, ignoresCase: true);
    var videoStamp = stamps.For("MVI_0042.AVI");
    Require(videoStamp is not null && videoStamp.Contains("thm_stem=5120:200", StringComparison.Ordinal),
        $"Expected video companion stamp to include thm_stem; got '{videoStamp}'.");
    var photoStamp = stamps.For("IMG_0042.JPG");
    Require(photoStamp is null || !photoStamp.Contains("thm_stem=", StringComparison.Ordinal),
        $"Expected photo companion stamp to exclude thm_stem; got '{photoStamp}'.");
  }

  private static void ThmExtractionMapsCameraAndExposureAndExcludesThumbnailDimensions()
  {
    using var root = TempRoot();
    var videoPath = WriteBytes(root.Path, "MVI_1234.AVI", Encoding.ASCII.GetBytes("RIFFxxxxAVI "));
    var thmBytes = MinimalJpegBytes();
    var thmPath = WriteBytes(root.Path, "MVI_1234.THM", thmBytes);
    var originalThmHash = Convert.ToHexStringLower(SHA256.HashData(thmBytes));

    using var exifJson = JsonDocument.Parse("""
    {
      "IFD0:Make": "Canon",
      "IFD0:Model": "Canon PowerShot S95",
      "ExifIFD:DateTimeOriginal": "2011:08:14 15:23:45",
      "ExifIFD:FNumber": 2.8,
      "ExifIFD:ExposureTime": "1/250",
      "ExifIFD:ISO": 200,
      "ExifIFD:FocalLength": 6.0,
      "ExifIFD:LensModel": "6.0-22.5mm",
      "File:ImageWidth": 160,
      "File:ImageHeight": 120,
      "File:MIMEType": "image/jpeg",
      "File:FileType": "JPEG",
      "IFD0:Orientation": 6
    }
    """);

    var extractor = new MetadataSidecarExtractor();
    var outcome = extractor.Capture(videoPath, new StubMetadataAdapter(exifJson.RootElement), CancellationToken.None);
    Require(outcome.FatalError is null, $"THM extraction must not fail: {outcome.FatalError}");
    Require(outcome.Sidecars.Count == 1 && outcome.Sidecars[0].SidecarType() == MetadataSidecarDetector.VideoThmSidecarType && outcome.Sidecars[0].Status == "read",
        "Expected one read video_thm sidecar.");

    var doc = new MetadataEvidenceDocument(
        MetadataEvidenceMapper.Version,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["exiftool"] = "13.59" },
        Array.Empty<KeyValuePair<string, JsonElement>>(),
        outcome.Sidecars.Select(s => new EvidenceSidecar(
            Path.GetFileName(s.Candidate.SidecarPath),
            s.Candidate.SidecarType,
            "same_stem",
            s.Status,
            s.Reader,
            s.Payload)).ToArray(),
        Array.Empty<EvidenceCatalogueRecord>(),
        FilesystemCreated: null,
        Array.Empty<EvidenceNote>());

    var file = new DiscoveredFileRow(
        DiscoveredFileId: "df-video-1",
        JobId: "job-1",
        JobSourceFolderId: "jsf-1",
        FileCopyId: "fc-video-1",
        RevisionId: "rev-video-1",
        MinnexItemId: "item-video-1",
        Outcome: "discovered",
        DiscoveredFilePath: videoPath,
        RelativePath: "MVI_1234.AVI",
        SourceFolderRoot: root.Path,
        FileSize: 12,
        FileModifiedDate: "2011-08-14T15:23:45Z",
        FileFormat: "avi",
        DiscoveredAt: "2011-08-14T15:23:45Z",
        EvidencePath: "MVI_1234.AVI",
        RevisionState: "active",
        ActiveRevisionId: "rev-video-1");

    var mapped = MetadataEvidenceMapper.Map(doc, 1, file);
    Require(mapped.Candidates.Any(c => c.NormalizedName == "camera_make" && c.NormalizedValue == "Canon" && c.SourceCategory == "video_thm_sidecar" && c.ConfidenceHint <= 0.75),
        "Expected camera_make=Canon from video_thm_sidecar with confidence <= 0.75.");
    Require(mapped.Candidates.Any(c => c.NormalizedName == "camera_model" && c.NormalizedValue == "Canon PowerShot S95" && c.SourceCategory == "video_thm_sidecar"),
        "Expected camera_model from video_thm_sidecar.");
    Require(mapped.Candidates.Any(c => c.NormalizedName == "timestamp" && c.NormalizedValue == "2011-08-14T15:23:45" && c.SourceCategory == "video_thm_sidecar"),
        "Expected DateTimeOriginal timestamp from video_thm_sidecar.");
    Require(mapped.Candidates.Any(c => c.NormalizedName == "iso" && c.NormalizedValue == "200" && c.SourceCategory == "video_thm_sidecar"),
        "Expected ISO from video_thm_sidecar.");
    Require(mapped.Candidates.All(c => c.SourceCategory != "video_thm_sidecar" || c.NormalizedName is not ("image_width" or "image_height" or "mime_type" or "file_type" or "orientation" or "duration")),
        "160x120 THM thumbnail must never supply image_width/height/mime_type/file_type/orientation/duration to its video.");

    // Verify original .THM was never modified.
    var afterHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(thmPath)));
    Require(afterHash == originalThmHash, ".THM sidecar must remain strictly read-only.");
  }

  private static void CorruptThmWarnsWithoutFailingCompanionVideo()
  {
    using var root = TempRoot();
    var videoPath = WriteBytes(root.Path, "MVI_BAD.MP4", MinimalMp4Bytes());
    WriteBytes(root.Path, "MVI_BAD.THM", Encoding.ASCII.GetBytes("not a jpeg"));

    var extractor = new MetadataSidecarExtractor();
    var outcome = extractor.Capture(videoPath, new FailingMetadataAdapter("invalid JPEG"), CancellationToken.None);
    Require(outcome.FatalError is null, "Corrupt .thm must warn rather than fail the companion video.");
    Require(outcome.Sidecars.Count == 1 && outcome.Sidecars[0].Status == "warning", "Expected warning status for corrupt .thm.");
    Require(outcome.Notes.Any(n => n.WarningType == "sidecar_unreadable"), "Expected sidecar_unreadable note for corrupt .thm.");
  }

  private static void NarIsDiscoverableAndRequiresZipMagic()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var nar = catalog.Classify("WP_20150701_12_00_00_Rich.NAR");
    Require(nar is not null && nar.IsDiscoverableMedia && !nar.IsCompanionSidecar && nar.FileFormat == "nar",
        ".nar must be classified as a discoverable photo container.");

    using var root = TempRoot();
    var validNar = WriteNar(root.Path, "head.nar", new[] { ("EV0.jpg", MinimalJpegBytes()) });
    var goodVerdict = catalog.Identify(".nar", File.ReadAllBytes(validNar));
    Require(goodVerdict.Match == MediaContentMatch.Agrees, ".nar starting with a Living Image ZIP entry must agree with content signature.");

    var genericZip = WriteNar(root.Path, "doc.kra", new[] { ("mimetype", Encoding.ASCII.GetBytes("application/x-krita")) });
    var kraVerdict = catalog.Identify(".kra", File.ReadAllBytes(genericZip));
    Require(kraVerdict.Match == MediaContentMatch.NoSignature, ".kra ZIP archive without Living Image entry must not be misidentified as .nar.");

    var badVerdict = catalog.Identify(".nar", Encoding.ASCII.GetBytes("not a zip archive"));
    Require(badVerdict.Match == MediaContentMatch.NotMedia, ".nar without ZIP magic must be rejected as NotMedia.");
  }

  private static void NarInspectsLumiaStructureAndSelectsPrimaryStillByPriority()
  {
    using var root = TempRoot();
    var ev0 = MinimalJpegBytes();
    var larger = MinimalJpegBytes(extraCommentLength: 2048);
    var mp4 = MinimalMp4Bytes();

    // EV0.jpg wins over a larger Extra1.jpg.
    var richNar = WriteNar(root.Path, "WP_20150701_Rich.nar", new[]
    {
      ("Extra1.jpg", larger),
      ("EV0.jpg", ev0),
      ("motion.mp4", mp4),
      ("context.xml", Encoding.UTF8.GetBytes("<context><version>1</version></context>")),
      ("content.xml", Encoding.UTF8.GetBytes("<content><primary>EV0.jpg</primary></content>")),
      ("richsettings.xml", Encoding.UTF8.GetBytes("<richsettings><mode>hdr</mode></richsettings>")),
    });

    Require(NarArchive.TryInspect(richNar, out var info, out var error) && info is not null, $"Expected valid .nar inspection: {error}");
    Require(info!.PrimaryStillEntryName == "EV0.jpg", $"Expected EV0.jpg as primary still; got '{info.PrimaryStillEntryName}'.");
    Require(info.MotionClipEntryName == "motion.mp4", $"Expected motion.mp4 as motion clip; got '{info.MotionClipEntryName}'.");
    Require(info.BracketStillEntryNames.SequenceEqual(new[] { "Extra1.jpg" }, StringComparer.Ordinal), "Expected Extra1.jpg as bracket still.");
    Require(info.XmlMetadataEntryNames.Count == 3, $"Expected 3 XML metadata entries; got {info.XmlMetadataEntryNames.Count}.");

    // Reference.jpg wins when EV0.jpg is absent.
    var refNar = WriteNar(root.Path, "ref.nar", new[] { ("Extra1.jpg", larger), ("Reference.jpg", ev0) });
    Require(NarArchive.TryInspect(refNar, out var refInfo, out _) && refInfo!.PrimaryStillEntryName == "Reference.jpg",
        "Expected Reference.jpg to win when EV0.jpg is absent.");

    // Normal.jpg wins when EV0.jpg and Reference.jpg are absent.
    var normNar = WriteNar(root.Path, "norm.nar", new[] { ("Extra1.jpg", larger), ("Normal.jpg", ev0) });
    Require(NarArchive.TryInspect(normNar, out var normInfo, out _) && normInfo!.PrimaryStillEntryName == "Normal.jpg",
        "Expected Normal.jpg to win when EV0.jpg and Reference.jpg are absent.");

    // Largest .jpg wins when no preferred name exists.
    var fallbackNar = WriteNar(root.Path, "fallback.nar", new[] { ("small.jpg", ev0), ("big.jpg", larger) });
    Require(NarArchive.TryInspect(fallbackNar, out var fallbackInfo, out _) && fallbackInfo!.PrimaryStillEntryName == "big.jpg",
        "Expected largest .jpg to win when no preferred primary name exists.");
  }

  private static void NarExtractsPrimaryStillAndMotionClipReadOnly()
  {
    using var root = TempRoot();
    var ev0 = MinimalJpegBytes(extraCommentLength: 128);
    var mp4 = MinimalMp4Bytes();
    var narPath = WriteNar(root.Path, "living.nar", new[]
    {
      ("EV0.jpg", ev0),
      ("living.mp4", mp4),
      ("context.xml", Encoding.UTF8.GetBytes("<context/>")),
    });
    var beforeHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(narPath)));

    var stillOut = Path.Combine(root.Path, "out", "still.jpg");
    Require(NarArchive.TryExtractPrimaryStillToFile(narPath, stillOut, out var stillErr), $"Extract still failed: {stillErr}");
    Require(File.ReadAllBytes(stillOut).SequenceEqual(ev0), "Extracted primary still bytes must match EV0.jpg exactly.");

    var clipOut = Path.Combine(root.Path, "out", "clip.mp4");
    Require(NarArchive.TryExtractMotionClipToFile(narPath, clipOut, out var hasClip, out var clipErr), $"Extract clip failed: {clipErr}");
    Require(hasClip && File.ReadAllBytes(clipOut).SequenceEqual(mp4), "Extracted motion clip bytes must match embedded living.mp4.");

    var afterHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(narPath)));
    Require(afterHash == beforeHash, ".nar archive must remain strictly read-only.");
  }

  private static void NarPrimaryStillMatchesStandaloneCopyAndExportsAsJpeg()
  {
    using var root = TempRoot();
    var ev0 = MinimalJpegBytes(extraCommentLength: 256);
    var standaloneHash = Convert.ToHexStringLower(SHA256.HashData(ev0));
    var narPath = WriteNar(root.Path, "WP_20150702_Rich.nar", new[] { ("EV0.jpg", ev0) });

    Require(NarArchive.TryExtractPrimaryStillBytes(narPath, out var extracted, out var err), $"Extract bytes failed: {err}");
    Require(Convert.ToHexStringLower(SHA256.HashData(extracted)) == standaloneHash,
        "Extracted EV0.jpg SHA-256 must match standalone copy for exact deduplication.");

    Require(ExportPlanner.ExtensionOf("2015/WP_20150702_Rich.nar") == ".jpg", "ExportPlanner must export .nar with .jpg extension.");
    Require(ExportPlanner.ExtensionOf("2015/WP_20150702_Rich.NAR") == ".jpg", "ExportPlanner must export .NAR with .jpg extension.");
  }

  private static void NarNegativeCasesFailSafely()
  {
    using var root = TempRoot();

    // 1. Empty 0-byte .nar
    var zeroNar = WriteBytes(root.Path, "zero.nar", Array.Empty<byte>());
    Require(!NarArchive.TryInspect(zeroNar, out _, out _), "0-byte .nar must fail safely.");

    // 2. Empty ZIP (PK\x05\x06)
    var emptyZipNar = Path.Combine(root.Path, "empty.nar");
    using (var zip = ZipFile.Open(emptyZipNar, ZipArchiveMode.Create)) { }
    Require(!NarArchive.TryInspect(emptyZipNar, out _, out _), "Empty ZIP .nar must fail safely.");

    // 3. Corrupt/truncated .nar
    var corruptNar = WriteBytes(root.Path, "corrupt.nar", new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0xDE, 0xAD, 0xBE, 0xEF });
    Require(!NarArchive.TryInspect(corruptNar, out _, out _), "Truncated/corrupt .nar must fail safely.");

    // 4. Zip-slip entry paths
    foreach (var badPath in new[] { "../escape.jpg", "a/../../escape.jpg", "/abs/escape.jpg", @"C:\escape.jpg", "ok\0bad.jpg" })
    {
      Require(!NarArchive.TryValidateEntryPath(badPath, out _), $"Zip-slip/unsafe path '{badPath}' must be rejected.");
      var slipNar = WriteNar(root.Path, $"slip_{Guid.NewGuid():N}.nar", new[] { (badPath, MinimalJpegBytes()) });
      Require(!NarArchive.TryInspect(slipNar, out _, out _), $"Archive containing '{badPath}' must be rejected.");
    }

    // 5. No JPEG entry
    var noJpegNar = WriteNar(root.Path, "nojepg.nar", new[] { ("context.xml", Encoding.UTF8.GetBytes("<context/>")) });
    Require(!NarArchive.TryInspect(noJpegNar, out _, out _), ".nar with no JPEG entry must fail safely.");

    // 6. Too many entries (> MaxEntryCount)
    var manyEntries = Enumerable.Range(0, NarArchive.MaxEntryCount + 1)
        .Select(i => ($"entry_{i}.jpg", MinimalJpegBytes()))
        .ToArray();
    var tooManyNar = WriteNar(root.Path, "toomany.nar", manyEntries);
    Require(!NarArchive.TryInspect(tooManyNar, out _, out _), ".nar exceeding MaxEntryCount must fail safely.");

    // 7. Entry named .jpg that does not contain JPEG magic
    var fakeJpegNar = WriteNar(root.Path, "fakejpeg.nar", new[] { ("EV0.jpg", Encoding.ASCII.GetBytes("not a jpeg")) });
    Require(!NarArchive.TryExtractPrimaryStillBytes(fakeJpegNar, out _, out _), ".nar with non-JPEG EV0.jpg must fail safely.");
  }

  private static void NarDecodesWithProductionAdapter()
  {
    using var root = TempRoot();
    // Encode a small real JPEG with NetVips so libvips can decode it through ProductionMediaDecodeAdapter.
    using var image = NetVips.Image.Black(64, 48, bands: 3).Linear(new[] { 1d, 1d, 1d }, new[] { 90d, 140d, 200d }).Cast(NetVips.Enums.BandFormat.Uchar);
    var jpegBytes = image.JpegsaveBuffer(q: 90);
    var narPath = WriteNar(root.Path, "decode.nar", new[] { ("EV0.jpg", jpegBytes), ("context.xml", Encoding.UTF8.GetBytes("<context/>")) });

    var adapter = new ProductionMediaDecodeAdapter();
    using var decoded = adapter.Decode(new MediaDecodeRequest(narPath, "nar"), CancellationToken.None);
    Require(decoded.Success && decoded.StillImagePath is not null && File.Exists(decoded.StillImagePath),
        $"Expected ProductionMediaDecodeAdapter to decode .nar primary still; got success={decoded.Success}, message={decoded.Message}.");
  }

  private static string SidecarType(this CapturedSidecar sidecar) => sidecar.Candidate.SidecarType;

  private static byte[] MinimalJpegBytes(int extraCommentLength = 0)
  {
    // Valid JPEG SOI + optional COM segment + EOI (passes JPEG magic checks cleanly).
    using var stream = new MemoryStream();
    stream.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 });
    stream.Write(Encoding.ASCII.GetBytes("JFIF\0"));
    stream.Write(new byte[] { 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00 });
    if (extraCommentLength > 0)
    {
      var segLen = extraCommentLength + 2;
      stream.WriteByte(0xFF);
      stream.WriteByte(0xFE);
      stream.WriteByte((byte)((segLen >> 8) & 0xFF));
      stream.WriteByte((byte)(segLen & 0xFF));
      stream.Write(new byte[extraCommentLength]);
    }
    stream.Write(new byte[] { 0xFF, 0xD9 });
    return stream.ToArray();
  }

  private static byte[] MinimalMp4Bytes() => new byte[]
  {
    0x00, 0x00, 0x00, 0x18,
    (byte)'f', (byte)'t', (byte)'y', (byte)'p',
    (byte)'i', (byte)'s', (byte)'o', (byte)'m',
    0x00, 0x00, 0x02, 0x00,
    (byte)'i', (byte)'s', (byte)'o', (byte)'m',
    (byte)'m', (byte)'p', (byte)'4', (byte)'1',
  };

  private static string WriteNar(string root, string fileName, IReadOnlyList<(string Name, byte[] Data)> entries)
  {
    var path = Path.Combine(root, fileName);
    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
    using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
    foreach (var (name, data) in entries)
    {
      var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
      using var entryStream = entry.Open();
      entryStream.Write(data, 0, data.Length);
    }

    return path;
  }

  private static string WriteBytes(string root, string fileName, byte[] data)
  {
    var path = Path.Combine(root, fileName);
    File.WriteAllBytes(path, data);
    return path;
  }

  private static TempDirectory TempRoot() => new();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class StubMetadataAdapter(JsonElement output) : IImageMetadataToolAdapter
  {
    private readonly JsonElement cloned = output.Clone();
    public string AdapterName => "exiftool";
    public MetadataToolAvailability ProbeAvailability() => new(true, "exiftool", "13.59", null, null, MetadataToolSource.SystemPath);
    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken) =>
        filePaths.Select(path => MetadataToolInvocationResult.Success(path, cloned.Clone())).ToArray();
    public void Dispose() { }
  }

  private sealed class FailingMetadataAdapter(string message) : IImageMetadataToolAdapter
  {
    public string AdapterName => "exiftool";
    public MetadataToolAvailability ProbeAvailability() => new(true, "exiftool", "13.59", null, null, MetadataToolSource.SystemPath);
    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken) =>
        filePaths.Select(path => MetadataToolInvocationResult.Failure(path, MetadataToolInvocationOutcome.MalformedOutput, message)).ToArray();
    public void Dispose() { }
  }

  private sealed class TempDirectory : IDisposable
  {
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"minnex-nar-thm-{Guid.NewGuid():N}");
    public TempDirectory() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
      try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
  }
}
