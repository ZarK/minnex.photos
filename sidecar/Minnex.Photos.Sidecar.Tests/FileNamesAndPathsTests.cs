using System.Text;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// Metadata extraction and the decode cascade with the real tools (exiftool, ffprobe, ffmpeg,
/// ImageMagick, libvips) on file names outside the system code page and on paths longer than the
/// Windows MAX_PATH. Each file is a copy of a corpus fixture in a temporary folder.
/// </summary>
internal static class FileNamesAndPathsTests
{
  private static readonly (string Profile, string RelativePath, string Format, FingerprintDecodePath Path)[] Fixtures =
  {
    ("standard", "photos/coco_2017/val2017/000000540502.jpg", "jpg", FingerprintDecodePath.LibvipsStill),
    ("extended-formats", "photos/libheif/examples/example.heic", "heic", FingerprintDecodePath.FfmpegHeif),
    ("extended-formats", "photos/imagemagick/PerlMagick/t/png/input.mng", "mng", FingerprintDecodePath.ImagePrep),
    ("extended-formats", "photos/raw_pixls_us/Canon/EOS 40D/_MG_0154.CR2", "cr2", FingerprintDecodePath.RawPreview),
    ("video", "videos/ucf101/CuttingInKitchen/v_CuttingInKitchen_g01_c01.avi", "avi", FingerprintDecodePath.FfmpegKeyframe),
  };

  // "Blåbærsyltetøy på Ørland ÆØÅ": Norwegian letters, composed.
  private const string NorwegianName = "Blåbærsyltetøy på Ørland ÆØÅ";

  // Greek and Japanese: letters outside every Western code page.
  private const string GreekJapaneseName = "Ελληνικά 日本";

  public static void Run(string repoRoot)
  {
    DeepFoldersAreListedWithTheirIds();
    NamesOutsideTheCodePageAreExtractedAndDecoded(repoRoot);
    PathsLongerThanMaxPathAreExtractedAndDecoded(repoRoot);
  }

  /// <summary>The scan lists a folder whose path is longer than MAX_PATH, with the same ids as a short one.</summary>
  private static void DeepFoldersAreListedWithTheirIds()
  {
    var root = CreateTempRoot("minnex-deep-listing");
    try
    {
      var directory = root;
      while (directory.Length < LibvipsRuntime.WindowsMaxPathLength + 20)
      {
        directory = Path.Combine(directory, new string('d', 48));
      }

      Directory.CreateDirectory(Path.Combine(directory, "inner"));
      var file = Path.Combine(directory, "photo.jpg");
      File.WriteAllBytes(file, new byte[] { 1, 2, 3 });

      var listing = FileSystemListing.List(directory);
      Require(listing.Complete, $"A folder longer than MAX_PATH must be listed: {listing.Error}");
      Require(
              listing.Entries.Select(entry => entry.Name).Order(StringComparer.Ordinal).SequenceEqual(new[] { "inner", "photo.jpg" }),
              $"The deep listing must hold the file and the folder; got {string.Join(", ", listing.Entries.Select(entry => entry.Name))}.");
      Require(listing.Entries.Single(entry => entry.Name == "photo.jpg").Size == 3, "The deep listing must give the file's size.");

      var shortListing = FileSystemListing.List(root);
      var volume = FileSystemListing.ReadVolume(directory);
      Require(listing.VolumeId == shortListing.VolumeId && volume.VolumeId == shortListing.VolumeId, "A deep folder must report the volume id of its volume.");
      var fileId = FileSystemListing.ReadFileId(file);
      Require(fileId is { } found && found.FileId == listing.Entries.Single(entry => entry.Name == "photo.jpg").FileId, "The file id read at a deep path must equal the listed one.");
      if (OperatingSystem.IsWindows())
      {
        Require(listing.VolumeId is not null && fileId?.FileId is not null, "An NTFS folder longer than MAX_PATH must keep its volume and file ids.");
        Require(FileSystemListing.ExtendedLengthPath(@"\\server\share\" + new string('s', 300)).StartsWith(@"\\?\UNC\server\share\", StringComparison.Ordinal), "A long network path must take the extended UNC prefix.");
        Require(FileSystemListing.ExtendedLengthPath(@"C:\photos") == @"C:\photos", "A short path must stay as it is.");
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void NamesOutsideTheCodePageAreExtractedAndDecoded(string repoRoot)
  {
    var root = CreateTempRoot("minnex-names");
    try
    {
      var decomposed = NorwegianName.Normalize(NormalizationForm.FormD);
      Require(decomposed != NorwegianName, "The decomposed name must differ from the composed one in its code points.");

      // Each form has its own folder: a macOS volume treats the composed and decomposed names as one file.
      var copies = new List<string>();
      foreach (var (folder, name) in new[] { ("composed", NorwegianName), ("decomposed", decomposed), ("greek-japanese", GreekJapaneseName) })
      {
        var directory = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        copies.AddRange(CopyFixtures(repoRoot, directory, name));
      }

      RequireExtractedAndDecoded(copies);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void PathsLongerThanMaxPathAreExtractedAndDecoded(string repoRoot)
  {
    var root = CreateTempRoot("minnex-long-names");
    try
    {
      var directory = root;
      while (directory.Length < LibvipsRuntime.WindowsMaxPathLength + 20)
      {
        directory = Path.Combine(directory, new string('d', 48));
      }

      Directory.CreateDirectory(directory);
      var copies = CopyFixtures(repoRoot, directory, "long-path-source");
      Require(copies.All(copy => copy.Length > LibvipsRuntime.WindowsMaxPathLength), "Every long-path copy must exceed the Windows MAX_PATH length.");
      RequireExtractedAndDecoded(copies);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static IReadOnlyList<string> CopyFixtures(string repoRoot, string directory, string name)
  {
    var copies = new List<string>();
    foreach (var fixture in Fixtures)
    {
      TestResources.RequireCorpus(repoRoot, fixture.Profile);
      var source = Path.Combine(repoRoot, "testdata", "corpora", fixture.Profile, fixture.RelativePath.Replace('/', Path.DirectorySeparatorChar));
      Require(File.Exists(source), $"Decode fixture must be materialized: {fixture.RelativePath}.");
      var copy = Path.Combine(directory, $"{name}.{fixture.Format}");
      File.Copy(source, copy);
      copies.Add(copy);
    }

    return copies;
  }

  private static void RequireExtractedAndDecoded(IReadOnlyList<string> copies)
  {
    var launcher = new DefaultExternalProcessLauncher();
    var locator = new MetadataToolLocator(launcher);
    var options = MetadataExtractionToolOptions.CreateDefault();
    using var exiftool = new ExiftoolStayOpenAdapter(launcher, locator, options);
    using var ffprobe = new FfprobeAdapter(launcher, locator, options, new ExternalToolSlotSource());
    Require(exiftool.ProbeAvailability().Available && ffprobe.ProbeAvailability().Available, "These tests need exiftool and ffprobe.");

    var extracted = exiftool.ExtractBatch(copies, CancellationToken.None);
    foreach (var (copy, result) in copies.Zip(extracted))
    {
      Require(result.Outcome == MetadataToolInvocationOutcome.Success, $"exiftool must read '{copy}': {result.Outcome} {result.ErrorMessage}");
      Require(
              result.Output?.GetProperty("System:FileName").GetString() == Path.GetFileName(copy),
              $"exiftool must report the file name of '{copy}' exactly; got '{result.Output?.GetProperty("System:FileName").GetString()}'.");
    }

    foreach (var video in copies.Where(copy => copy.EndsWith(".avi", StringComparison.Ordinal)))
    {
      var probe = ffprobe.Probe(video, CancellationToken.None);
      Require(probe.Outcome == MetadataToolInvocationOutcome.Success, $"ffprobe must read '{video}': {probe.ErrorMessage}");
    }

    var adapter = new ProductionMediaDecodeAdapter();
    foreach (var (copy, fixture) in copies.Zip(Fixtures.Concat(Fixtures).Concat(Fixtures)))
    {
      var (decodePath, warningType, width) = adapter.Decode(
              new MediaDecodeRequest(copy, fixture.Format),
              decoded =>
              {
                Require(decoded.Success, $"'{copy}' must decode: {decoded.Message}");
                using var still = LibvipsRuntime.Open(decoded.StillImagePath!, Enums.Access.Sequential);
                return (decoded.DecodePath, decoded.WarningType, still.Width);
              },
              CancellationToken.None);
      Require(
              decodePath == fixture.Path && warningType is null && width > 0,
              $"'{copy}' must decode through {fixture.Path} as its fixture does; got {decodePath} {warningType}.");
    }
  }

  private static string CreateTempRoot(string prefix) =>
          Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}")).FullName;

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
