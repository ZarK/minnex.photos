using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static class MediaFormatCatalogTests
{
  public static void Run(string repoRoot)
  {
    ClassifiesExtensionsCaseInsensitively();
    ClassifiesTheExtensionsTheFormatTableAdded();
    ClassifiesCrossOsParityAdditions();
    KeepsSidecarsOutOfDiscoverableMedia();
    CoversFormatCoverageManifest(repoRoot);
    CoversExtendedFormatsManifest(repoRoot);
    DiscoversEveryManifestMediaItemExceptUnknownFormats(repoRoot);
  }

  private static void ClassifiesExtensionsCaseInsensitively()
  {
    var catalog = MediaFormatCatalog.CreateDefault();

    var jpeg = RequireClassification(catalog, "C:/photos/Family/IMG_0001.JpEg", "Catalog should classify mixed-case JPEG paths.");
    Require(jpeg.FileFormat == "jpeg", "Catalog should normalize mixed-case extensions to lower-case file_format values.");
    Require(jpeg.Entry.Family == "images_raster", "JPEG should classify as raster intake.");
    Require(jpeg.IsDiscoverableMedia, "JPEG should be discoverable media.");

    var raw = RequireClassification(catalog, ".3FR", "Catalog should classify numeric RAW extensions case-insensitively.");
    Require(raw.FileFormat == "3fr", "Catalog should normalize numeric RAW extensions to lower-case file_format values.");
    Require(raw.Entry.Family == "images_raw", "3FR should classify as RAW intake.");
    var goProRaw = RequireClassification(catalog, "GPBK7066.GPR", "Catalog should classify GoPro RAW.");
    Require(goProRaw.Entry.Family == "images_raw", "GoPro RAW is DNG-based and should classify as RAW, so its embedded preview is tried first.");
    Require(catalog.DecodeGap("GPBK7066.GPR")?.Contains("VC-5", StringComparison.Ordinal) == true, "The catalog must note that the installed tools cannot decode the VC-5 codec of GoPro RAW.");
    Require(catalog.DecodeGap("shot.dng") is null && catalog.DecodeGap("photo.jpg") is null, "Formats the tools decode must have no decode gap.");

    var video = RequireClassification(catalog, "clip.MP4", "MP4 should classify as video intake.");
    Require(video.Entry.Kind == MediaFormatKind.Video, "MP4 should classify as video intake.");
    Require(video.IsDiscoverableMedia, "MP4 should be discoverable media.");
  }

  private static void ClassifiesTheExtensionsTheFormatTableAdded()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var expected = new (string Extension, string Family, MediaFormatKind Kind)[]
    {
      ("jfif", "images_raster", MediaFormatKind.Image),
      ("hif", "images_raster", MediaFormatKind.Image),
      ("mpo", "images_raster", MediaFormatKind.Image),
      ("jps", "images_raster", MediaFormatKind.Image),
      ("crm", "images_raw", MediaFormatKind.Image),
      ("mef", "images_raw", MediaFormatKind.Image),
      ("arq", "images_raw", MediaFormatKind.Image),
      ("pspimage", "images_editor_authoring", MediaFormatKind.Image),
      ("mp4v", "videos", MediaFormatKind.Video),
      ("mpeg", "videos", MediaFormatKind.Video),
      ("m2t", "videos", MediaFormatKind.Video),
      ("tod", "videos", MediaFormatKind.Video),
      ("mod", "videos", MediaFormatKind.Video),
      ("dat", "videos", MediaFormatKind.Video),
      ("dv", "videos", MediaFormatKind.Video),
      ("dif", "videos", MediaFormatKind.Video),
      ("lrf", "videos", MediaFormatKind.Video),
      ("insv", "videos", MediaFormatKind.Video),
      ("360", "videos", MediaFormatKind.Video),
    };

    foreach (var (extension, family, kind) in expected)
    {
      foreach (var path in new[] { $".{extension}", $".{extension.ToUpperInvariant()}", $"C:/photos/sample.{extension}", $"C:/photos/SAMPLE.{extension.ToUpperInvariant()}" })
      {
        var classification = RequireClassification(catalog, path, $"Catalog should classify {path}.");
        Require(classification.Entry.Family == family, $"{path} should classify under {family}; got {classification.Entry.Family}.");
        Require(classification.Entry.Kind == kind, $"{path} should have kind {kind}; got {classification.Entry.Kind}.");
        Require(classification.FileFormat == extension, $"{path} should normalize file_format to {extension}; got {classification.FileFormat}.");
        Require(classification.IsDiscoverableMedia && !classification.IsCompanionSidecar, $"{path} should be discoverable media.");
      }
    }

    Require(catalog.DecodeGap("shot.crm") is null && catalog.DecodeGap("shot.mef") is null, "CRM and MEF samples decode cleanly and must carry no decode gap.");
    Require(catalog.DecodeGap("shot.ARQ")?.Contains("ImageLength", StringComparison.Ordinal) == true, "ARQ must record ImageMagick's missing ImageLength TIFF directory error.");
  }

  private static void ClassifiesCrossOsParityAdditions()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var totalExtensions = catalog.Entries
        .SelectMany(entry => entry.IntakeExtensions)
        .Distinct(StringComparer.Ordinal)
        .Count();
    Require(totalExtensions == 168, $"MediaFormatCatalog should contain 168 extensions after cross-OS format parity additions; got {totalExtensions}.");

    var expected = new (string Extension, string Family, MediaFormatKind Kind)[]
    {
      ("ari", "images_raw", MediaFormatKind.Image),
      ("eip", "images_raw", MediaFormatKind.Image),
      ("iiq", "images_raw", MediaFormatKind.Image),
      ("kdc", "images_raw", MediaFormatKind.Image),
      ("mdc", "images_raw", MediaFormatKind.Image),
      ("nrw", "images_raw", MediaFormatKind.Image),
      ("ori", "images_raw", MediaFormatKind.Image),
      ("sr2", "images_raw", MediaFormatKind.Image),
      ("srf", "images_raw", MediaFormatKind.Image),
      ("sti", "images_raw", MediaFormatKind.Image),
      ("x3f", "images_raw", MediaFormatKind.Image),
      ("cin", "images_raster", MediaFormatKind.Image),
      ("dcm", "images_raster", MediaFormatKind.Image),
      ("dpx", "images_raster", MediaFormatKind.Image),
      ("exr", "images_raster", MediaFormatKind.Image),
      ("farbfeld", "images_raster", MediaFormatKind.Image),
      ("ff", "images_raster", MediaFormatKind.Image),
      ("j2c", "images_raster", MediaFormatKind.Image),
      ("pcd", "images_raster", MediaFormatKind.Image),
      ("qoi", "images_raster", MediaFormatKind.Image),
      ("ora", "images_editor_authoring", MediaFormatKind.Image),
      ("dvr-ms", "videos", MediaFormatKind.Video),
      ("ismv", "videos", MediaFormatKind.Video),
      ("ogm", "videos", MediaFormatKind.Video),
      ("wtv", "videos", MediaFormatKind.Video),
    };

    foreach (var (extension, family, kind) in expected)
    {
      foreach (var path in new[] { $".{extension}", $".{extension.ToUpperInvariant()}", $"C:/photos/sample.{extension}", $"C:/photos/SAMPLE.{extension.ToUpperInvariant()}" })
      {
        var classification = RequireClassification(catalog, path, $"Catalog should classify {path}.");
        Require(classification.Entry.Family == family, $"{path} should classify under {family}; got {classification.Entry.Family}.");
        Require(classification.Entry.Kind == kind, $"{path} should have kind {kind}; got {classification.Entry.Kind}.");
        Require(classification.FileFormat == extension, $"{path} should normalize file_format to {extension}; got {classification.FileFormat}.");
        Require(classification.IsDiscoverableMedia && !classification.IsCompanionSidecar, $"{path} should be discoverable media.");
        Require(catalog.DecodeGap(path) is null, $"{path} must carry no decode gap.");
      }
    }
  }

  private static void KeepsSidecarsOutOfDiscoverableMedia()
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    foreach (var extension in new[] { ".json", ".xmp", ".thm", ".aae" })
    {
      var classification = RequireClassification(catalog, extension, $"{extension} should have a catalog sidecar entry.");
      Require(classification.IsCompanionSidecar, $"{extension} should classify as companion metadata.");
      Require(!classification.IsDiscoverableMedia, $"{extension} must not be returned as discoverable media.");
      Require(!catalog.IsDiscoverableMedia(extension), $"{extension} should not participate in Discovery media counts.");
    }
  }

  private static void CoversFormatCoverageManifest(string repoRoot)
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "manifests", "format-coverage.json")));
    foreach (var family in document.RootElement.GetProperty("target_matrix").EnumerateArray())
    {
      var expectedKind = family.GetProperty("kind").GetString();
      foreach (var extensionElement in family.GetProperty("extensions").EnumerateArray())
      {
        var extension = extensionElement.GetString() ?? string.Empty;
        var classification = RequireClassification(catalog, extension, $"MediaFormatCatalog should cover target matrix extension {extension}.");
        Require(classification.Entry.Capabilities.ExpectedProbeStages.Count > 0, $"Catalog entry for {extension} should include downstream probe metadata.");
        Require(!string.IsNullOrWhiteSpace(classification.Entry.Capabilities.ContainerFamily), $"Catalog entry for {extension} should include container-family metadata.");

        if (string.Equals(expectedKind, "sidecar", StringComparison.Ordinal))
        {
          Require(classification.IsCompanionSidecar, $"{extension} should be represented as companion metadata.");
          Require(!classification.IsDiscoverableMedia, $"{extension} should not be discoverable media.");
        }
        else
        {
          Require(classification.IsDiscoverableMedia, $"{extension} should be discoverable media.");
          Require(!classification.IsCompanionSidecar, $"{extension} should not be represented as a sidecar.");
        }
      }
    }
  }

  private static void CoversExtendedFormatsManifest(string repoRoot)
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "manifests", "extended-formats.manifest.json")));
    foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
    {
      var relativePath = item.GetProperty("relative_path").GetString() ?? string.Empty;
      var kind = item.GetProperty("kind").GetString();
      var participation = item.TryGetProperty("expected", out var expected) && expected.TryGetProperty("discovery_count_participation", out var participationElement)
          ? participationElement.GetString()
          : null;
      var companionOnly = string.Equals(kind, "sidecar", StringComparison.Ordinal) || string.Equals(participation, "companion_only", StringComparison.Ordinal);
      if (companionOnly && CatalogueReaders.Enclosing(relativePath) is not null)
      {
        continue;
      }

      var extension = Path.GetExtension(relativePath);
      var classification = RequireClassification(catalog, extension, $"MediaFormatCatalog should cover Extended Formats item {relativePath}.");
      Require(classification.IsDiscoverableMedia != companionOnly, $"{relativePath} discovery participation should match catalog discoverability.");
    }
  }

  /// <summary>
  /// Every media item of every corpus manifest is discoverable, except files of an unknown format:
  /// the e2e harness leaves exactly these extensions out of the items it expects Discovery to import.
  /// </summary>
  private static void DiscoversEveryManifestMediaItemExceptUnknownFormats(string repoRoot)
  {
    var catalog = MediaFormatCatalog.CreateDefault();
    var notDiscovered = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var manifest in Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "manifests"), "*.manifest.json"))
    {
      using var document = JsonDocument.Parse(File.ReadAllText(manifest));
      foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
      {
        var participation = item.TryGetProperty("expected", out var expected) && expected.TryGetProperty("discovery_count_participation", out var participationElement)
            ? participationElement.GetString()
            : null;
        var extension = Path.GetExtension(item.GetProperty("relative_path").GetString() ?? string.Empty).ToLowerInvariant();
        if (item.GetProperty("kind").GetString() != "sidecar" && participation != "companion_only" && !catalog.IsDiscoverableMedia(extension))
        {
          notDiscovered.Add(extension);
        }
      }
    }

    Require(notDiscovered.SetEquals(new[] { ".bin" }), $"Only the unknown .bin format of the negative corpus should be left out of Discovery; got {string.Join(", ", notDiscovered)}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static MediaFormatClassification RequireClassification(MediaFormatCatalog catalog, string extensionOrPath, string message) =>
      catalog.Classify(extensionOrPath) ?? throw new InvalidOperationException(message);
}
