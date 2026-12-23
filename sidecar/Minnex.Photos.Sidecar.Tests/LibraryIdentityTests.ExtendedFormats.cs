using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static partial class LibraryIdentityTests
{
  private static readonly string[] ExtendedFormatTableAdditions =
  {
    "jfif", "hif", "mpo", "jps", "crm", "mef", "arq", "pspimage",
    "mp4v", "mpeg", "m2t", "tod", "mod", "dat", "dv", "dif", "lrf", "insv", "360",
    "ari", "eip", "iiq", "kdc", "mdc", "nrw", "ori", "sr2", "srf", "sti", "x3f",
    "cin", "dcm", "dpx", "exr", "farbfeld", "ff", "j2c", "pcd", "qoi", "ora",
    "dvr-ms", "ismv", "ogm", "wtv",
  };

  /// <summary>
  /// Copies every item of extended-formats.manifest.json into a library folder alongside plain text named notes.dat,
  /// and runs ImportForMoves with the default content check. Every primary media item gets one file copy whose format
  /// is its lower-case extension, sidecars and notes.dat get none, and all 19 newly added extensions are imported.
  /// </summary>
  public static void RunExtendedFormatDiscovery(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    TestResources.RequireCorpus(repoRoot, "negative");

    using var library = new Library { ContentCheck = MediaContentCheck.Of(MediaFormatCatalog.CreateDefault()) };
    var folder = library.Folder("extended");

    var expectedMediaPaths = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var sidecarPaths = new List<string>();

    using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "manifests", "extended-formats.manifest.json")));
    var absent = new List<string>();
    var corpusRoot = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats");
    foreach (var item in manifest.RootElement.GetProperty("items").EnumerateArray())
    {
      var relativePath = item.GetProperty("relative_path").GetString()!;
      var fullCorpusPath = Path.GetFullPath(Path.Combine(corpusRoot, relativePath));
      if (!File.Exists(fullCorpusPath))
      {
        absent.Add(relativePath);
      }
    }

    if (absent.Count > 0)
    {
      throw new GroupSkippedException($"every file of extended-formats.manifest.json in testdata/corpora/extended-formats; {absent.Count} not there: {string.Join(", ", absent.Take(5))}{(absent.Count > 5 ? ", ..." : string.Empty)} (see scripts/testdata/setup-testdata.py)");
    }

    foreach (var item in manifest.RootElement.GetProperty("items").EnumerateArray())
    {
      var relativePath = item.GetProperty("relative_path").GetString()!;
      CopyCorpus(repoRoot, "extended-formats", relativePath, folder, relativePath);

      var kind = item.GetProperty("kind").GetString();
      var participation = item.TryGetProperty("expected", out var expected)
          && expected.TryGetProperty("discovery_count_participation", out var participationElement)
              ? participationElement.GetString()
              : null;
      var isSidecarOrCompanion = string.Equals(kind, "sidecar", StringComparison.Ordinal)
          || string.Equals(participation, "companion_only", StringComparison.Ordinal);
      var segments = relativePath.Split('/');
      var inHiddenFolder = segments.Any(segment => segment.StartsWith('.'));
      var inCataloguePreviewStore = Enumerable.Range(1, segments.Length - 1)
          .Any(index => DiscoveryFolderRules.IsPreviewStoreIn(segments[index - 1], segments[index]));
      if (isSidecarOrCompanion || inHiddenFolder || inCataloguePreviewStore)
      {
        sidecarPaths.Add(relativePath);
      }
      else
      {
        var normalizedRelativePath = Path.GetRelativePath(folder, Path.GetFullPath(Path.Combine(folder, relativePath))).Replace('\\', '/');
        expectedMediaPaths.Add(normalizedRelativePath, MediaFormatCatalog.NormalizeExtension(relativePath));
      }
    }

    CopyCorpus(repoRoot, "negative", PlainText, folder, "notes.dat");

    var scan = library.ImportForMoves(folder);

    var copyFormats = library.Rows("SELECT relative_path || '=' || file_format FROM file_copies;").OrderBy(row => row, StringComparer.Ordinal).ToArray();
    var discoveredFormats = library.Rows($"SELECT relative_path || '=' || file_format FROM discovered_files WHERE job_id = '{scan.JobId}';").OrderBy(row => row, StringComparer.Ordinal).ToArray();
    var expectedPairs = expectedMediaPaths.Select(pair => $"{pair.Key}={pair.Value}").ToArray();

    Require(
        copyFormats.SequenceEqual(expectedPairs, StringComparer.Ordinal),
        $"Every primary item of extended-formats gets one file copy with its lower-case extension; expected {expectedPairs.Length}, got {copyFormats.Length}; missing [{string.Join(", ", expectedPairs.Except(copyFormats))}], extra [{string.Join(", ", copyFormats.Except(expectedPairs))}].");
    Require(
        discoveredFormats.SequenceEqual(expectedPairs, StringComparer.Ordinal),
        $"Every primary item of extended-formats gets one discovered_files row with its lower-case extension; expected {expectedPairs.Length}, got {discoveredFormats.Length}; missing [{string.Join(", ", expectedPairs.Except(discoveredFormats))}], extra [{string.Join(", ", discoveredFormats.Except(expectedPairs))}].");

    var importedFormats = library.Rows("SELECT DISTINCT file_format FROM file_copies;").ToHashSet(StringComparer.Ordinal);
    var missingFormats = ExtendedFormatTableAdditions.Where(extension => !importedFormats.Contains(extension)).ToArray();
    Require(
        missingFormats.Length == 0,
        $"File copies must hold all {ExtendedFormatTableAdditions.Length} added extensions; missing {string.Join(", ", missingFormats)}.");

    foreach (var sidecarPath in sidecarPaths)
    {
      Require(
          library.Count($"file_copies WHERE relative_path = '{sidecarPath.Replace("'", "''", StringComparison.Ordinal)}'") == 0,
          $"Companion sidecar {sidecarPath} must have no file copy.");
    }

    Require(
        library.Count("file_copies WHERE relative_path = 'notes.dat'") == 0
        && library.Count($"discovered_files WHERE job_id = '{scan.JobId}' AND relative_path = 'notes.dat'") == 0
        && NotMediaRows(library).Contains("notes.dat", StringComparer.Ordinal),
        "notes.dat with plain-text bytes must get no file copy and be recorded in not_media_files.");
  }
}
