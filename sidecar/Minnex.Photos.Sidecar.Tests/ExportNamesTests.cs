using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// The names of the files of one export plan: a file that would get the name of a file planned before it in its folder
/// takes the numbered suffix of FR-09-008 after its base name, with its own extension; the two files of a pair take one
/// suffix; names are compared in NFC, and without letter case when the target folder's file system ignores it.
/// </summary>
internal static class ExportNamesTests
{
  public static void Run(string repoRoot)
  {
    SuffixForm();
    SameNameOneFolderGetsOneSuffix();
    CaseIgnoredWhenTargetIgnoresCase();
    CaseToldApartWhenTargetTellsCase();
    NfcFormsAreOneName();
    OtherFolderNoSuffix();
    OtherExtensionNoSuffix();
    PairKeepsOneBaseName();
    EditedVersionsTakeSuffixAfterVisualAndPair();
    SuffixedNameAlreadyTaken();
    FirstPlannedKeepsName();
    APhotoWithoutFilesIsGivenBack();
    NamesAreUnique(repoRoot);
  }

  private static void SuffixForm()
  {
    Require(ExportNames.WithSuffix("IMG_0001", 1) == "IMG_0001 (1)" && ExportNames.WithSuffix("IMG_0001", 12) == "IMG_0001 (12)",
        $"The suffix is a number in brackets after a space: {ExportNames.WithSuffix("IMG_0001", 1)}, {ExportNames.WithSuffix("IMG_0001", 12)}.");
    Require(MinnexItemFileName.MarkerOf(ExportNames.WithSuffix("IMG_0001", 1)) == RenameMarker.NumberedSuffix
        && MinnexItemFileName.MarkerOf(ExportNames.WithSuffix("IMG_0001", 12)) == RenameMarker.NumberedSuffix,
        "An import reads the suffix as the numbered suffix of a rename.");
  }

  private static void SameNameOneFolderGetsOneSuffix()
  {
    var names = Apply(true, Photo(0, "2019", "IMG_0001", ".JPG"), Photo(1, "2019", "IMG_0001", ".JPG"));
    Require(names[0] is [{ FileName: "IMG_0001.JPG", Suffixed: false, RelativeFolder: "2019" }]
        && names[1] is [{ FileName: "IMG_0001 (1).JPG", Suffixed: true, RelativeFolder: "2019" }],
        $"The first keeps its name and the second takes the suffix before its extension: {Describe(names)}.");
  }

  private static void CaseIgnoredWhenTargetIgnoresCase()
  {
    var names = Apply(true, Photo(0, "2019", "IMG_0001", ".JPG"), Photo(1, "2019", "img_0001", ".jpg"));
    Require(names[1] is [{ FileName: "img_0001 (1).jpg", Suffixed: true }], $"Names that differ only in letter case are one name: {Describe(names)}.");
    var folders = Apply(true, Photo(0, "Trips", "IMG_0001", ".JPG"), Photo(1, "trips", "IMG_0001", ".JPG"));
    Require(folders[0] is [{ Suffixed: false }] && folders[1] is [{ FileName: "IMG_0001 (1).JPG", Suffixed: true, RelativeFolder: "trips" }],
        $"Folders that differ only in letter case are one folder: {Describe(folders)}.");
  }

  private static void CaseToldApartWhenTargetTellsCase()
  {
    var names = Apply(false, Photo(0, "2019", "IMG_0001", ".JPG"), Photo(1, "2019", "img_0001", ".jpg"));
    Require(names.All(files => !files[0].Suffixed) && names[1][0].FileName == "img_0001.jpg", $"On a file system that tells case apart the names stay: {Describe(names)}.");
    var folders = Apply(false, Photo(0, "Trips", "IMG_0001", ".JPG"), Photo(1, "trips", "IMG_0001", ".JPG"));
    Require(folders.All(files => !files[0].Suffixed), $"On a file system that tells case apart the folders are two: {Describe(folders)}.");
  }

  private static void NfcFormsAreOneName()
  {
    var composed = "Café";
    var decomposed = "Café";
    var names = Apply(false, Photo(0, "2019", composed, ".JPG"), Photo(1, "2019", decomposed, ".JPG"));
    Require(names[0][0] is { Suffixed: false } && names[1][0] is { Suffixed: true } && names[1][0].FileName == decomposed + " (1).JPG",
        $"A name in NFC and in NFD is one name: {Describe(names)}.");
  }

  private static void OtherFolderNoSuffix()
  {
    var names = Apply(true, Photo(0, "2019", "IMG_0001", ".JPG"), Photo(1, "2020", "IMG_0001", ".JPG"), Photo(2, "", "IMG_0001", ".JPG"));
    Require(names.All(files => files[0] is { FileName: "IMG_0001.JPG", Suffixed: false }), $"One name in other folders gets no suffix: {Describe(names)}.");
  }

  private static void OtherExtensionNoSuffix()
  {
    var names = Apply(true, Photo(0, "2019", "IMG_1", ".JPG"), Photo(1, "2019", "IMG_1", ".HEIC"), Photo(2, "2019", "IMG_1", ".MOV"));
    Require(names.All(files => !files[0].Suffixed), $"Whole names are compared: another extension is another name: {Describe(names)}.");
  }

  private static void PairKeepsOneBaseName()
  {
    var names = Apply(true, Photo(0, "phone", "IMG_0003", ".MOV"), Photo(1, "phone", "IMG_0003", ".HEIC", ".MOV"));
    Require(names[0] is [{ FileName: "IMG_0003.MOV", Suffixed: false }]
        && names[1] is [{ FileName: "IMG_0003 (1).HEIC", Suffixed: true, Seq: 0 }, { FileName: "IMG_0003 (1).MOV", Suffixed: true, Seq: 1 }],
        $"Both files of the Live Photo take the suffix, though only its clip has a name taken: {Describe(names)}.");
    var raw = Apply(true, Photo(0, "camera", "DSC04126", ".JPG"), Photo(1, "camera", "DSC04126", ".ARW", ".JPG"), Photo(2, "camera", "DSC04126", ".JPG"), Photo(3, "camera", "DSC04126", ".ARW"));
    Require(raw[1] is [{ FileName: "DSC04126 (1).ARW", Suffixed: true }, { FileName: "DSC04126 (1).JPG", Suffixed: true }]
        && raw[2] is [{ FileName: "DSC04126 (2).JPG", Suffixed: true }] && raw[3] is [{ FileName: "DSC04126.ARW", Suffixed: false }],
        $"The RAW and JPEG of a pair take one suffix, a later JPEG the next one, and a RAW whose name no file has keeps it: {Describe(raw)}.");
  }

  private static void EditedVersionsTakeSuffixAfterVisualAndPair()
  {
    var editedPlan = new ExportPlannedItem(
        0,
        "minnex_item_0",
        true,
        new[]
        {
          new ExportFileRow(string.Empty, 0, 0, "minnex_item_0", ExportPlanner.VisualRole, "file_copy_visual", "Trips", "IMG_1.JPG", 1_000),
          new ExportFileRow(string.Empty, 0, 2, "minnex_item_0", ExportPlanner.EditedRole, "file_copy_marked_png", "Trips", "IMG_1.png", 1_000),
          new ExportFileRow(string.Empty, 0, 3, "minnex_item_0", ExportPlanner.EditedRole, "file_copy_stated_jpg", "Trips", "IMG_1.JPG", 1_000),
          new ExportFileRow(string.Empty, 0, 4, "minnex_item_0", ExportPlanner.EditedRole, null, "Trips", "IMG_1.png", 1_000, DerivativeId: "derivative_1"),
        },
        0,
        null,
        null,
        "IMG_1");
    var named = Apply(true, editedPlan)[0];
    Require(named is
        [
        { FileName: "IMG_1.JPG", Suffixed: false, Role: ExportPlanner.VisualRole },
        { FileName: "IMG_1.png", Suffixed: false, Role: ExportPlanner.EditedRole },
        { FileName: "IMG_1 (1).JPG", Suffixed: true, Role: ExportPlanner.EditedRole },
        { FileName: "IMG_1 (1).png", Suffixed: true, Role: ExportPlanner.EditedRole },
        ],
        $"Visual and first non-colliding edited extension keep base name; colliding edited versions take the suffix: {Describe(new[] { named })}.");

    var liveWithEdit = new ExportPlannedItem(
        1,
        "minnex_item_1",
        true,
        new[]
        {
          new ExportFileRow(string.Empty, 1, 0, "minnex_item_1", ExportPlanner.VisualRole, "file_copy_still", "phone", "IMG_0003.HEIC", 1_000),
          new ExportFileRow(string.Empty, 1, 1, "minnex_item_1", ExportPlanner.PairRole, "file_copy_clip", "phone", "IMG_0003.MOV", 1_000),
          new ExportFileRow(string.Empty, 1, 2, "minnex_item_1", ExportPlanner.EditedRole, "file_copy_edit", "phone", "IMG_0003.HEIC", 1_000),
        },
        1,
        ExportPlanner.LivePair,
        null,
        "IMG_0003");
    var liveNamed = Apply(true, liveWithEdit)[0];
    Require(liveNamed is
        [
        { FileName: "IMG_0003.HEIC", Suffixed: false, Role: ExportPlanner.VisualRole },
        { FileName: "IMG_0003.MOV", Suffixed: false, Role: ExportPlanner.PairRole },
        { FileName: "IMG_0003 (1).HEIC", Suffixed: true, Role: ExportPlanner.EditedRole },
        ],
        $"A Live Photo still and clip keep one base name and only the colliding edited copy takes the suffix: {Describe(new[] { liveNamed })}.");
  }

  private static void SuffixedNameAlreadyTaken()
  {
    var names = Apply(true, Photo(0, "2019", "IMG_1 (1)", ".JPG"), Photo(1, "2019", "IMG_1", ".JPG"), Photo(2, "2019", "IMG_1", ".JPG"));
    Require(names[0] is [{ FileName: "IMG_1 (1).JPG", Suffixed: false }] && names[1] is [{ FileName: "IMG_1.JPG", Suffixed: false }] && names[2] is [{ FileName: "IMG_1 (2).JPG", Suffixed: true }],
        $"A suffix whose name a file has already is skipped: {Describe(names)}.");
  }

  private static void FirstPlannedKeepsName()
  {
    var names = Apply(true, Photo(0, "2019", "photo", ".jpg"), Photo(1, "2019", "photo", ".jpg"), Photo(2, "2019", "photo", ".jpg"));
    Require(names.Select(files => files[0].FileName).SequenceEqual(new[] { "photo.jpg", "photo (1).jpg", "photo (2).jpg" }),
        $"The photos keep the order of the plan: the first keeps the name, the next take 1 and 2: {Describe(names)}.");
  }

  private static void APhotoWithoutFilesIsGivenBack()
  {
    var names = new ExportNames(true);
    var notReady = new ExportPlannedItem(0, "minnex_item_0", false, Array.Empty<ExportFileRow>(), 0);
    Require(ReferenceEquals(names.Apply(notReady), notReady), "A photo that is not ready is given back.");
    var plain = Photo(1, "2019", "IMG_1", ".JPG");
    Require(ReferenceEquals(names.Apply(plain), plain), "A photo whose name no file has yet is given back as it is.");
    var emptyFirst = new ExportPlannedItem(2, "minnex_item_2", true, new[] { new ExportFileRow(string.Empty, 2, 0, "minnex_item_2", ExportPlanner.VisualRole, "file_copy_2", "2019", string.Empty, 100) }, 2, null, null, string.Empty);
    var emptySecond = new ExportPlannedItem(3, "minnex_item_3", true, new[] { new ExportFileRow(string.Empty, 3, 0, "minnex_item_3", ExportPlanner.VisualRole, "file_copy_3", "2019", string.Empty, 100) }, 3, null, null, string.Empty);
    Require(ReferenceEquals(names.Apply(emptyFirst), emptyFirst) && ReferenceEquals(names.Apply(emptySecond), emptySecond),
        "Photos with an empty rendered base name stay unchanged without a suffix so the writer fails each cleanly.");
  }

  /// <summary>2,000 relative paths of the retrieval manifest, each as a photo named photo in one of three folders.</summary>
  private static void NamesAreUnique(string repoRoot)
  {
    using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "manifests", "retrieval.manifest.json")));
    var paths = manifest.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("relative_path").GetString()!).Take(2_000).ToArray();
    Require(paths.Length == 2_000, $"The manifest holds 2,000 paths: {paths.Length}.");
    var folders = new[] { "2019", "Trips/Rome", "trips/rome" };
    foreach (var ignoresCase in new[] { true, false })
    {
      var names = new ExportNames(ignoresCase);
      var keys = new HashSet<string>(StringComparer.Ordinal);
      for (var at = 0; at < paths.Length; at++)
      {
        var extension = ExportPlanner.ExtensionOf(paths[at]);
        var named = names.Apply(Photo(at, folders[at % folders.Length], "photo", extension));
        foreach (var file in named.Files)
        {
          Require(file.FileName.EndsWith(extension, StringComparison.Ordinal) && file.FileName.StartsWith("photo", StringComparison.Ordinal),
              $"{file.FileName} keeps the base name and its own extension {extension}.");
          Require(keys.Add(PathKeys.Key(file.RelativeFolder + "/" + file.FileName, ignoresCase)), $"{file.RelativeFolder}/{file.FileName} is given once (ignores case: {ignoresCase}).");
        }
      }
    }

    Console.WriteLine("  Export names: one suffix per photo and folder, pairs keep one base name, NFC and letter case by the target folder, 2,000 names unique.");
  }

  /// <summary>A ready photo of the plan with one file for each extension, the first its visual file.</summary>
  private static ExportPlannedItem Photo(int itemIndex, string folder, string baseName, params string[] extensions)
  {
    var files = extensions.Select((extension, seq) => new ExportFileRow(
        string.Empty,
        itemIndex,
        seq,
        $"minnex_item_{itemIndex}",
        seq == 0 ? ExportPlanner.VisualRole : ExportPlanner.PairRole,
        $"file_copy_{itemIndex}_{seq}",
        folder,
        baseName + extension,
        1_000)).ToArray();
    var pair = extensions.Length == 2 ? (extensions[0] is ".HEIC" ? ExportPlanner.LivePair : ExportPlanner.RawJpegPair) : null;
    return new ExportPlannedItem(itemIndex, $"minnex_item_{itemIndex}", true, files, itemIndex, pair, null, baseName);
  }

  private static ExportFileRow[][] Apply(bool ignoresCase, params ExportPlannedItem[] items)
  {
    var names = new ExportNames(ignoresCase);
    return items.Select(item => names.Apply(item).Files.ToArray()).ToArray();
  }

  private static string Describe(ExportFileRow[][] names)
  {
    var text = new StringBuilder();
    foreach (var files in names)
    {
      text.Append('[').AppendJoin(", ", files.Select(file => $"{file.RelativeFolder}/{file.FileName}{(file.Suffixed ? " suffixed" : string.Empty)}")).Append("] ");
    }

    return text.ToString().TrimEnd();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
