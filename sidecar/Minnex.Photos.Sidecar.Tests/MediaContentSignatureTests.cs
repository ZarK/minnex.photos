using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;

/// <summary>
/// The byte signatures of the media types: the tables agree with the catalog, the first signature that matches decides,
/// and every media file of the test corpora agrees with its name, except the files whose name and content disagree.
/// </summary>
internal static class MediaContentSignatureTests
{
  /// <summary>The corpus items whose first bytes do not give the type of their name, and the verdict they get.</summary>
  private static readonly Dictionary<string, MediaContentVerdict> Exceptions = new(StringComparer.Ordinal)
  {
    ["raw_pixls_us_dng_3978"] = new(MediaContentMatch.OtherMedia, "jpg"),
    ["raw_pixls_us_dng_3839"] = new(MediaContentMatch.OtherMedia, "jpg"),
    ["negative_wrong_extension_jpg"] = new(MediaContentMatch.NotMedia, null),
    ["negative_unreadable_source"] = new(MediaContentMatch.NotMedia, null),
    ["negative_zero_byte_jpg"] = new(MediaContentMatch.NotMedia, null),
  };

  private static readonly Dictionary<string, MediaContentMatch> Named = new(StringComparer.Ordinal)
  {
    ["negative_truncated_jpeg"] = MediaContentMatch.Agrees,
    ["negative_truncated_gif"] = MediaContentMatch.Agrees,
    ["negative_unsupported_raw"] = MediaContentMatch.Agrees,
    ["imagemagick_input_jp2"] = MediaContentMatch.Agrees,
    ["raw_pixls_raw_dmc_fz8"] = MediaContentMatch.Agrees,
    ["libheif_simple_osm_tile_alpha_avif"] = MediaContentMatch.Agrees,
    ["libheif_uncompressed_comp_rgb_heif"] = MediaContentMatch.Agrees,
    ["raw_pixls_us_mrw_373"] = MediaContentMatch.NoSignature,
    ["raw_pixls_us_crw_2889"] = MediaContentMatch.NoSignature,
  };

  public static void Run(string repoRoot)
  {
    TestGroups.Run(() => MediaContentSignatureTests.TheTablesAreConsistent());
    TestGroups.Run(() => MediaContentSignatureTests.DatAndModNeedTheirSignature());
    TestGroups.Run(() => MediaContentSignatureTests.CrossOsParityFormatsMatchTheirSignatures());
    TestGroups.Run(() => MediaContentSignatureTests.MissingCorpusReportsExplicitSkips(repoRoot));
    TestGroups.Run(() => MediaContentSignatureTests.DatAndModCorpusSamplesAgreeWithTheirNames(repoRoot));
    TestGroups.Run(() => MediaContentSignatureTests.ExtendedFormatFilesAgreeWithTheirNames(repoRoot));
    TestGroups.Run(() => MediaContentSignatureTests.TheOrderOfTheSignaturesDecides(repoRoot));
    TestGroups.Run(() => MediaContentSignatureTests.EveryCorpusFileAgreesWithItsName(repoRoot));
  }

  /// <summary>
  /// The signature ids are unique and name discoverable formats; every extension names known signatures, is in one
  /// table only, and is discoverable media when the catalog knows it; every discoverable extension is in a table.
  /// </summary>
  private static void TheTablesAreConsistent()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var ids = MediaContentSignatures.All.Select(signature => signature.Id).ToArray();
    Require(ids.Distinct(StringComparer.Ordinal).Count() == ids.Length, $"The signature ids are unique: {string.Join(", ", ids)}.");
    var notDiscoverable = MediaContentSignatures.All.Where(signature => !catalog.IsDiscoverableMedia(signature.FileFormat)).Select(signature => signature.Id).ToArray();
    Require(notDiscoverable.Length == 0, $"Each signature's file format is a discoverable extension of the catalog: {string.Join(", ", notDiscoverable)}.");
    var unknownIds = MediaContentSignatures.ByExtension
        .SelectMany(entry => entry.Value.SignatureIds.Where(id => !ids.Contains(id, StringComparer.Ordinal)).Select(id => $"{entry.Key}:{id}"))
        .ToArray();
    Require(unknownIds.Length == 0, $"Each signature id of an extension exists: {string.Join(", ", unknownIds)}.");
    var inBoth = MediaContentSignatures.ByExtension.Keys.Where(MediaContentSignatures.NoSignatureExtensions.Contains).ToArray();
    Require(inBoth.Length == 0, $"No extension has signatures and none: {string.Join(", ", inBoth)}.");
    var notMedia = MediaContentSignatures.ByExtension.Keys.Concat(MediaContentSignatures.NoSignatureExtensions)
        .Where(extension => catalog.Classify(extension) is { IsDiscoverableMedia: false })
        .ToArray();
    Require(notMedia.Length == 0, $"Each extension of the tables that the catalog knows is discoverable media: {string.Join(", ", notMedia)}.");
    var missing = catalog.Entries
        .Where(entry => entry.DiscoverableByDiscovery)
        .SelectMany(entry => entry.IntakeExtensions)
        .Where(extension => !MediaContentSignatures.ByExtension.ContainsKey(extension) && !MediaContentSignatures.NoSignatureExtensions.Contains(extension))
        .ToArray();
    Require(missing.Length == 0, $"Each discoverable extension of the catalog is in a table: {string.Join(", ", missing)}.");
    Console.WriteLine($"  {MediaContentSignatures.All.Count} signatures, {MediaContentSignatures.ByExtension.Count} extensions with signatures and {MediaContentSignatures.NoSignatureExtensions.Count} without agree with the catalog.");
  }

  /// <summary>
  /// A CR3 named .mp4 is a CR3 and a CR2 named .tif is a CR2: the camera signature comes before the container's. Text
  /// with a QuickTime word at offset 4, or after BM, is no media; a format without a signature takes text by its name.
  /// </summary>
  private static void TheOrderOfTheSignaturesDecides(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    TestResources.RequireCorpus(repoRoot, "import-10k");
    TestResources.RequireCorpus(repoRoot, "negative");
    var catalog = MediaFormatCatalog.CreateDefault();
    var cr3 = Head(Corpus(repoRoot, "extended-formats", "photos/raw_pixls_us/Canon/EOS R6/Canon_EOS_R6_CRAW_ISO_100_crop_nodual.CR3"), MediaContentSignatures.HeadLength);
    var cr2 = Head(Corpus(repoRoot, "import-10k", "photos/raw_pixls_us/cr2/raw_pixls_us_cr2_2102.cr2"), 16);
    var text = Head(Corpus(repoRoot, "negative", "photos/minnex_fixtures/negative/plain_text.jpg"), MediaContentSignatures.HeadLength);
    var bitmapText = "BM"u8.ToArray().Concat(text.Take(30)).ToArray();

    RequireVerdict(catalog.Identify(".mp4", cr3), new(MediaContentMatch.OtherMedia, "cr3"), "A CR3 under .mp4");
    RequireVerdict(catalog.Identify(".tif", cr2), new(MediaContentMatch.OtherMedia, "cr2"), "The first 16 bytes of a CR2 under .tif");
    RequireVerdict(catalog.Identify(".jpg", Encoding.ASCII.GetBytes("The free text")), new(MediaContentMatch.NotMedia, null), "Text with 'free' at offset 4 under .jpg");
    RequireVerdict(catalog.Identify(".jpg", bitmapText), new(MediaContentMatch.NotMedia, null), "BM and 30 bytes of text under .jpg");
    RequireVerdict(catalog.Identify(".tga", text), new(MediaContentMatch.NoSignature, null), "Text under .tga");
    Console.WriteLine("  The first signature that matches decides: a CR3 under .mp4 and a CR2 under .tif are camera RAW, text is no media.");
  }

  private static void DatAndModNeedTheirSignature()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var text = Encoding.ASCII.GetBytes("Plain text file without media header.\n");
    var mpegPsHead = new byte[] { 0x00, 0x00, 0x01, 0xBA, 0x21, 0x00, 0x01, 0x00, 0x01, 0x80, 0x00, 0x01 };
    var cdxaHead = new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'C', (byte)'D', (byte)'X', (byte)'A' };
    var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01 };

    RequireVerdict(catalog.Identify(".dat", text), new(MediaContentMatch.NotMedia, null), "Plain text under .dat");
    RequireVerdict(catalog.Identify(".mod", text), new(MediaContentMatch.NotMedia, null), "Plain text under .mod");
    RequireVerdict(catalog.Identify(".dat", mpegPsHead), new(MediaContentMatch.Agrees, null), "MPEG program stream pack header under .dat");
    RequireVerdict(catalog.Identify(".mod", mpegPsHead), new(MediaContentMatch.Agrees, null), "MPEG program stream pack header under .mod");
    RequireVerdict(catalog.Identify(".dat", cdxaHead), new(MediaContentMatch.Agrees, null), "RIFF CDXA header under .dat");
    RequireVerdict(catalog.Identify(".mod", cdxaHead), new(MediaContentMatch.Agrees, null), "RIFF CDXA header under .mod");
    RequireVerdict(catalog.Identify(".dat", jpegBytes), new(MediaContentMatch.OtherMedia, "jpg"), "JPEG bytes under .dat");
    RequireVerdict(catalog.Identify(".mpeg", text), new(MediaContentMatch.NoSignature, null), "Plain text under .mpeg");
    Console.WriteLine("  .dat and .mod require an MPEG program stream or RIFF CDXA signature; .mpeg keeps NoSignature.");
  }

  private static void CrossOsParityFormatsMatchTheirSignatures()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var text = Encoding.ASCII.GetBytes("Plain text file without media header.\n");

    var ariLe = new byte[] { (byte)'A', (byte)'R', (byte)'R', (byte)'I', 0x12, 0x34, 0x56, 0x78, 0, 0, 0, 0 };
    var ariBe = new byte[] { (byte)'A', (byte)'R', (byte)'R', (byte)'I', 0x78, 0x56, 0x34, 0x12, 0, 0, 0, 0 };
    RequireVerdict(catalog.Identify(".ari", ariLe), new(MediaContentMatch.Agrees, null), "LE ARRI header under .ari");
    RequireVerdict(catalog.Identify(".ari", ariBe), new(MediaContentMatch.Agrees, null), "BE ARRI header under .ari");
    RequireVerdict(catalog.Identify(".ari", text), new(MediaContentMatch.NotMedia, null), "Plain text under .ari");
    RequireVerdict(catalog.Identify(".jpg", ariLe), new(MediaContentMatch.OtherMedia, "ari"), "ARRI header under .jpg");

    var oraHead = new byte[54];
    oraHead[0] = 0x50; oraHead[1] = 0x4B; oraHead[2] = 0x03; oraHead[3] = 0x04;
    oraHead[26] = 8; // filename length = 8 ("mimetype")
    Encoding.ASCII.GetBytes("mimetype").CopyTo(oraHead, 30);
    Encoding.ASCII.GetBytes("image/openraster").CopyTo(oraHead, 38);
    RequireVerdict(catalog.Identify(".ora", oraHead), new(MediaContentMatch.Agrees, null), "OpenRaster ZIP header under .ora");
    RequireVerdict(catalog.Identify(".ora", text), new(MediaContentMatch.NotMedia, null), "Plain text under .ora");

    var eipHead = new byte[44];
    eipHead[0] = 0x50; eipHead[1] = 0x4B; eipHead[2] = 0x03; eipHead[3] = 0x04;
    eipHead[26] = 10; // filename length = 10 ("sample.iiq")
    Encoding.ASCII.GetBytes("sample.iiq").CopyTo(eipHead, 30);
    RequireVerdict(catalog.Identify(".eip", eipHead), new(MediaContentMatch.Agrees, null), "Capture One EIP ZIP header under .eip");
    RequireVerdict(catalog.Identify(".eip", text), new(MediaContentMatch.NotMedia, null), "Plain text under .eip");

    var dcmWithTiffPreamble = new byte[140];
    dcmWithTiffPreamble[0] = 0x49; dcmWithTiffPreamble[1] = 0x49; dcmWithTiffPreamble[2] = 0x2A; dcmWithTiffPreamble[3] = 0x00;
    Encoding.ASCII.GetBytes("DICM").CopyTo(dcmWithTiffPreamble, 128);
    RequireVerdict(catalog.Identify(".dcm", dcmWithTiffPreamble), new(MediaContentMatch.Agrees, null), "DICOM header with TIFF-like preamble under .dcm");
    RequireVerdict(catalog.Identify(".tif", dcmWithTiffPreamble), new(MediaContentMatch.OtherMedia, "dcm"), "DICOM matches before TIFF");

    RequireVerdict(catalog.Identify(".exr", new byte[] { 0x76, 0x2F, 0x31, 0x01, 0x02, 0x00, 0x00, 0x00 }), new(MediaContentMatch.Agrees, null), "OpenEXR magic under .exr");
    RequireVerdict(catalog.Identify(".exr", text), new(MediaContentMatch.NotMedia, null), "Plain text under .exr");
    RequireVerdict(catalog.Identify(".qoi", Encoding.ASCII.GetBytes("qoif\x00\x00\x00\x10\x00\x00\x00\x10\x03\x00")), new(MediaContentMatch.Agrees, null), "QOI magic under .qoi");
    RequireVerdict(catalog.Identify(".qoi", text), new(MediaContentMatch.NotMedia, null), "Plain text under .qoi");
    RequireVerdict(catalog.Identify(".dpx", Encoding.ASCII.GetBytes("SDPX\x00\x00\x08\x00")), new(MediaContentMatch.Agrees, null), "DPX SDPX magic under .dpx");
    RequireVerdict(catalog.Identify(".dpx", Encoding.ASCII.GetBytes("XPDS\x00\x00\x08\x00")), new(MediaContentMatch.Agrees, null), "DPX XPDS magic under .dpx");
    RequireVerdict(catalog.Identify(".cin", new byte[] { 0x80, 0x2A, 0x5F, 0xD7, 0, 0, 0, 0 }), new(MediaContentMatch.Agrees, null), "Cineon magic under .cin");
    RequireVerdict(catalog.Identify(".farbfeld", Encoding.ASCII.GetBytes("farbfeld\x00\x00\x00\x01\x00\x00\x00\x01")), new(MediaContentMatch.Agrees, null), "Farbfeld magic under .farbfeld");
    RequireVerdict(catalog.Identify(".ff", Encoding.ASCII.GetBytes("farbfeld\x00\x00\x00\x01\x00\x00\x00\x01")), new(MediaContentMatch.Agrees, null), "Farbfeld magic under .ff");
    RequireVerdict(catalog.Identify(".ff", text), new(MediaContentMatch.NotMedia, null), "Plain text under .ff");
    RequireVerdict(catalog.Identify(".j2c", new byte[] { 0xFF, 0x4F, 0xFF, 0x51, 0, 0, 0, 0 }), new(MediaContentMatch.Agrees, null), "JPEG 2000 codestream magic under .j2c");
    RequireVerdict(catalog.Identify(".x3f", Encoding.ASCII.GetBytes("FOVb\x00\x00\x02\x00")), new(MediaContentMatch.Agrees, null), "Sigma X3F magic under .x3f");
    RequireVerdict(catalog.Identify(".ori", Encoding.ASCII.GetBytes("IIRO\x08\x00\x00\x00")), new(MediaContentMatch.Agrees, null), "Olympus ORI magic under .ori");
    RequireVerdict(catalog.Identify(".wtv", new byte[] { 0xB7, 0xD8, 0x00, 0x20, 0x37, 0x49, 0xDA, 0x11, 0xA6, 0x4E, 0x00, 0x07, 0xE9, 0x5E, 0xAD, 0x8D }), new(MediaContentMatch.Agrees, null), "WTV GUID under .wtv");
    RequireVerdict(catalog.Identify(".dvr-ms", new byte[] { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C }), new(MediaContentMatch.Agrees, null), "ASF GUID under .dvr-ms");
    RequireVerdict(catalog.Identify(".ismv", new byte[] { 0x00, 0x00, 0x00, 0x14, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'m', (byte)'l', 0, 0, 0, 0, (byte)'p', (byte)'i', (byte)'f', (byte)'f' }), new(MediaContentMatch.Agrees, null), "ISMV ftyp header under .ismv");
    RequireVerdict(catalog.Identify(".ogm", Encoding.ASCII.GetBytes("OggS\x00\x02\x00\x00")), new(MediaContentMatch.Agrees, null), "OggS magic under .ogm");
    RequireVerdict(catalog.Identify(".pcd", text), new(MediaContentMatch.NoSignature, null), "Plain text under .pcd");
    RequireVerdict(catalog.Identify(".mdc", text), new(MediaContentMatch.NoSignature, null), "Plain text under .mdc");
    Console.WriteLine("  Cross-OS format parity signatures match and distinguish media from plain text.");
  }

  private static void DatAndModCorpusSamplesAgreeWithTheirNames(string repoRoot)
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var checks = new (string CorpusName, string RelativePath, string TestExtension, MediaContentVerdict Expected, string Label)[]
    {
      ("negative", "photos/minnex_fixtures/negative/plain_text.jpg", ".dat", new(MediaContentMatch.NotMedia, null), "Corpus plain_text.jpg under .dat"),
      ("negative", "photos/minnex_fixtures/negative/plain_text.jpg", ".mod", new(MediaContentMatch.NotMedia, null), "Corpus plain_text.jpg under .mod"),
      ("negative", "photos/minnex_fixtures/negative/plain_text.jpg", ".mpeg", new(MediaContentMatch.NoSignature, null), "Corpus plain_text.jpg under .mpeg"),
      ("extended-formats", "photos/wikimedia_commons/video/sintel_webm_extract.dat", ".dat", new(MediaContentMatch.Agrees, null), "Corpus .dat sample under .dat"),
      ("extended-formats", "photos/wikimedia_commons/video/sintel_webm_extract.mod", ".mod", new(MediaContentMatch.Agrees, null), "Corpus .mod sample under .mod"),
      ("extended-formats", "photos/burkardt_data/jpg/underwater_bmx.jfif", ".dat", new(MediaContentMatch.OtherMedia, "jpg"), "Corpus .jfif sample under .dat"),
    };

    var missing = new List<string>();
    var seenMissing = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (corpusName, relativePath, testExtension, expected, label) in checks)
    {
      var path = Corpus(repoRoot, corpusName, relativePath);
      if (!File.Exists(path))
      {
        var display = $"{corpusName}/{relativePath}";
        if (seenMissing.Add(display))
        {
          missing.Add(display);
        }

        continue;
      }

      RequireVerdict(catalog.Identify(testExtension, Head(path, MediaContentSignatures.HeadLength)), expected, label);
    }

    if (missing.Count > 0)
    {
      throw new GroupSkippedException(
          $"the .dat/.mod corpus samples in testdata/corpora; {missing.Count} not there: {string.Join(", ", missing)} (see scripts/testdata/setup-testdata.py)");
    }

    Console.WriteLine("  Corpus .dat, .mod, .jfif, and plain_text.jpg samples match their expected signature verdicts.");
  }

  private static void MissingCorpusReportsExplicitSkips(string repoRoot)
  {
    var scratchRoot = Path.Combine(Path.GetTempPath(), $"minnex-sig-skip-{Guid.NewGuid():N}");
    try
    {
      var manifestsDir = Path.Combine(scratchRoot, "testdata", "manifests");
      Directory.CreateDirectory(manifestsDir);
      foreach (var corpus in new[] { "negative", "standard", "extended-formats" })
      {
        File.Copy(
            Path.Combine(repoRoot, "testdata", "manifests", $"{corpus}.manifest.json"),
            Path.Combine(manifestsDir, $"{corpus}.manifest.json"));
      }

      var datSkip = ExpectSkip(() => DatAndModCorpusSamplesAgreeWithTheirNames(scratchRoot), "missing .dat/.mod corpus samples");
      Require(
          datSkip.Needs.Contains("sintel_webm_extract.dat", StringComparison.Ordinal),
          $"Expected missing .dat corpus sample path in skip reason; got '{datSkip.Needs}'.");

      var emptyCorpusSkip = ExpectSkip(() => ExtendedFormatFilesAgreeWithTheirNames(scratchRoot), "missing extended-formats corpus folders");
      Require(
          emptyCorpusSkip.Needs.Contains("testdata/corpora/", StringComparison.Ordinal),
          $"Expected missing corpus folder in skip reason; got '{emptyCorpusSkip.Needs}'.");

      foreach (var corpus in new[] { "negative", "standard", "extended-formats" })
      {
        var corpusDir = Path.Combine(scratchRoot, "testdata", "corpora", corpus);
        Directory.CreateDirectory(corpusDir);
        File.WriteAllText(Path.Combine(corpusDir, ".placeholder"), "placeholder");
      }

      var partialCorpusSkip = ExpectSkip(() => ExtendedFormatFilesAgreeWithTheirNames(scratchRoot), "partially materialized corpus folders");
      Require(
          partialCorpusSkip.Needs.Contains("not there:", StringComparison.Ordinal),
          $"Expected missing manifest files count in skip reason; got '{partialCorpusSkip.Needs}'.");

      Console.WriteLine("  Missing or partial optional corpora report explicit GroupSkippedException skips.");
    }
    finally
    {
      if (Directory.Exists(scratchRoot))
      {
        Directory.Delete(scratchRoot, recursive: true);
      }
    }
  }

  private static void ExtendedFormatFilesAgreeWithTheirNames(string repoRoot)
  {
    foreach (var corpus in new[] { "negative", "standard", "extended-formats" })
    {
      TestResources.RequireCorpus(repoRoot, corpus);
    }

    var catalog = MediaFormatCatalog.CreateDefault();
    var counts = new SortedDictionary<MediaContentMatch, int>();
    var newSigned = new[]
    {
      "jfif", "hif", "mpo", "jps", "crm", "mef", "arq",
      "mp4v", "mpeg", "m2t", "tod", "mod", "dat", "lrf", "insv", "360",
      "ari", "eip", "iiq", "kdc", "nrw", "ori", "sr2", "srf", "sti", "x3f",
      "cin", "dcm", "dpx", "exr", "farbfeld", "ff", "j2c", "qoi", "ora",
      "dvr-ms", "ismv", "ogm", "wtv",
    }.ToHashSet(StringComparer.Ordinal);
    var newNoSignature = new[] { "pspimage", "dv", "dif", "pcd", "mdc" }.ToHashSet(StringComparer.Ordinal);
    var seenNew = new Dictionary<string, MediaContentMatch>(StringComparer.Ordinal);
    var absent = new List<string>();

    foreach (var corpus in new[] { "negative", "standard", "extended-formats" })
    {
      using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "manifests", $"{corpus}.manifest.json")));
      var corpusFolder = Path.Combine(repoRoot, "testdata", "corpora", corpus);
      foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
      {
        var id = item.GetProperty("id").GetString()!;
        var relativePath = item.GetProperty("relative_path").GetString()!;
        if (!catalog.IsDiscoverableMedia(relativePath))
        {
          continue;
        }

        var path = Path.GetFullPath(Path.Combine(corpusFolder, relativePath));
        if (!File.Exists(path))
        {
          absent.Add($"{corpus}/{relativePath}");
          continue;
        }

        var verdict = catalog.Identify(relativePath, Head(path, MediaContentSignatures.HeadLength));
        counts[verdict.Match] = counts.GetValueOrDefault(verdict.Match) + 1;
        if (Exceptions.TryGetValue(id, out var expected))
        {
          Require(verdict == expected, $"{id} is {expected.Match} {expected.FileFormat}, got {verdict.Match} {verdict.FileFormat}.");
        }
        else
        {
          Require(
              verdict.Match is MediaContentMatch.Agrees or MediaContentMatch.NoSignature,
              $"{id} ({relativePath}) must agree with its name or have no signature, got {verdict.Match} {verdict.FileFormat}.");
        }

        var ext = MediaFormatCatalog.NormalizeExtension(relativePath);
        if (corpus == "extended-formats" && (newSigned.Contains(ext) || newNoSignature.Contains(ext)))
        {
          seenNew[ext] = verdict.Match;
        }
      }
    }

    if (absent.Count > 0)
    {
      throw new GroupSkippedException(
          $"every file of negative, standard, and extended-formats in testdata/corpora; {absent.Count} not there: " +
          $"{string.Join(", ", absent.Take(5))}{(absent.Count > 5 ? ", ..." : string.Empty)} (see scripts/testdata/setup-testdata.py)");
    }

    foreach (var ext in newSigned)
    {
      Require(seenNew.TryGetValue(ext, out var match) && match == MediaContentMatch.Agrees, $".{ext} sample must give Agrees.");
    }

    foreach (var ext in newNoSignature)
    {
      Require(seenNew.TryGetValue(ext, out var match) && match == MediaContentMatch.NoSignature, $".{ext} sample must give NoSignature.");
    }

    Console.WriteLine($"  Materialized corpus media files (negative, standard, extended-formats) by verdict: {string.Join(", ", counts.Select(entry => $"{entry.Key} {entry.Value}"))}.");
  }

  /// <summary>
  /// Every item of every corpus manifest whose extension is discoverable media and whose corpus is here is read and
  /// identified under its own name: it agrees or has no signature, except the five files whose name and content disagree.
  /// A file that disagrees fails the check. A file of a manifest that is not in its corpus, such as a derived file not
  /// yet made, skips the check after the files that are there: it never passes on part of a corpus.
  /// </summary>
  private static void EveryCorpusFileAgreesWithItsName(string repoRoot)
  {
    foreach (var corpus in new[] { "negative", "standard", "extended-formats", "video", "import-10k" })
    {
      TestResources.RequireCorpus(repoRoot, corpus);
    }

    var catalog = MediaFormatCatalog.CreateDefault();
    var counts = new SortedDictionary<MediaContentMatch, int>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var problems = new List<string>();
    var absent = new List<string>();
    foreach (var manifest in Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "manifests"), "*.manifest.json").Order(StringComparer.Ordinal))
    {
      using var document = JsonDocument.Parse(File.ReadAllText(manifest));
      var corpus = document.RootElement.GetProperty("corpus_id").GetString()!;
      var corpusFolder = Path.Combine(repoRoot, "testdata", "corpora", corpus);
      if (!Directory.Exists(corpusFolder))
      {
        continue;
      }

      foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
      {
        var id = item.GetProperty("id").GetString()!;
        var relativePath = item.GetProperty("relative_path").GetString()!;
        if (!catalog.IsDiscoverableMedia(relativePath))
        {
          continue;
        }

        var path = Path.Combine(corpusFolder, relativePath);
        if (!File.Exists(path))
        {
          absent.Add($"{corpus}/{relativePath}");
          continue;
        }

        var verdict = catalog.Identify(relativePath, Head(path, MediaContentSignatures.HeadLength));
        counts[verdict.Match] = counts.GetValueOrDefault(verdict.Match) + 1;
        seen.Add(id);
        if (Exceptions.TryGetValue(id, out var expected))
        {
          if (verdict != expected)
          {
            problems.Add($"{id} is {expected.Match} {expected.FileFormat}, got {verdict.Match} {verdict.FileFormat}");
          }
        }
        else if (verdict.Match is not (MediaContentMatch.Agrees or MediaContentMatch.NoSignature))
        {
          problems.Add($"{id} ({relativePath}) agrees with its name or has no signature, got {verdict.Match} {verdict.FileFormat}");
        }

        if (Named.TryGetValue(id, out var named) && verdict.Match != named)
        {
          problems.Add($"{id} is {named}, got {verdict.Match}");
        }
      }
    }

    Require(problems.Count == 0, $"Every corpus file agrees with its name: {string.Join("; ", problems.Take(20))}{(problems.Count > 20 ? $"; and {problems.Count - 20} more" : string.Empty)}.");
    if (absent.Count > 0)
    {
      throw new GroupSkippedException($"every file of the corpus manifests in testdata/corpora; {absent.Count} not there: {string.Join(", ", absent.Take(5))}{(absent.Count > 5 ? ", ..." : string.Empty)} (see scripts/testdata/setup-testdata.py)");
    }

    var unseen = Exceptions.Keys.Concat(Named.Keys).Where(id => !seen.Contains(id)).ToArray();
    Require(unseen.Length == 0, $"The named items are read: {string.Join(", ", unseen)}.");
    Console.WriteLine($"  Corpus media files by verdict under their own name: {string.Join(", ", counts.Select(entry => $"{entry.Key} {entry.Value}"))}.");
  }

  private static string Corpus(string repoRoot, string corpus, string relativePath) =>
      Path.Combine(repoRoot, "testdata", "corpora", corpus, relativePath);

  private static byte[] Head(string path, int length)
  {
    using var stream = File.OpenRead(path);
    var head = new byte[length];
    var read = stream.ReadAtLeast(head, length, throwOnEndOfStream: false);
    return head[..read];
  }

  private static GroupSkippedException ExpectSkip(Action action, string what)
  {
    try
    {
      action();
    }
    catch (GroupSkippedException skipped)
    {
      return skipped;
    }

    throw new InvalidOperationException($"Expected {what} to report GroupSkippedException instead of silently passing.");
  }

  private static void RequireVerdict(MediaContentVerdict verdict, MediaContentVerdict expected, string what) =>
      Require(verdict == expected, $"{what} is {expected.Match} {expected.FileFormat}; got {verdict.Match} {verdict.FileFormat}.");

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
