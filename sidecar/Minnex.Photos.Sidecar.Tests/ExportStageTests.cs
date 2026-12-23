using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The writing of an export's files, one photo per work item: each file byte for byte with the time of its source,
/// whole or not at all, never over another file and never outside the target folder.
/// </summary>
internal static class ExportStageTests
{
  private const string Jpeg = "photos/coco_2017/val2017/000000540502.jpg";
  private const string Png = "photos/burkardt_data/png/underwater_bmx.png";
  private const string Heic = "photos/libheif/examples/example.heic";
  private const string Mov = "photos/wikimedia_commons/video/sintel_webm_extract.mov";

  public static void Run(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    var standard = ExportTestSupport.Manifest(repoRoot, "standard");
    var extended = ExportTestSupport.Manifest(repoRoot, "extended-formats");

    AWrittenFileIsTheSourceByteForByteAndASecondRunWritesNothing(repoRoot, standard);
    BothFilesOfALivePhotoLandInOneFolder(repoRoot, extended);
    ACancelledWriteLeavesNoFileAndRunsAgain(repoRoot);
    AWriterThatRefusesFailsThePhotoAndLeavesNoFile(repoRoot);
    AFolderThatCannotBeReachedFailsAndIsNotMade(repoRoot);
    AFileAlreadyThereIsNeverOverwritten(repoRoot);
    AMissingOriginalFailsThePhoto(repoRoot);
    AFolderOutsideTheExportFolderIsRefused(repoRoot);
    AFolderThatIsALinkIsNeverWrittenThrough(repoRoot);
    AFileWhoseStateWriteWasLostIsKeptByTheNextRun(repoRoot);
    ASecondExportToTheSameFolderKeepsTheFileAndSucceeds(repoRoot);
    APairWhoseStateWriteWasLostIsMadeWholeByTheNextRun(repoRoot, extended);
    APairWhoseSecondNameIsTakenLeavesNoHalfAndRunsAgain(repoRoot, extended);
    ACopyThatCannotBeReadFailsWithASentenceOfItsOwn(repoRoot);
    EachFileGetsItsSidecarBesideIt(repoRoot);
    BothFilesOfALivePhotoGetASidecarEach(repoRoot);
    ASidecarThatCannotBeWrittenFailsThePhotoAndLeavesNoFile(repoRoot);
    ACancelWhileTheSidecarIsWrittenLeavesNoFile(repoRoot);
    ASidecarAlreadyThereIsNeverOverwritten(repoRoot);
    ASidecarAlreadyThereWithTheSameBytesIsKept(repoRoot);
    AFolderWithTheNameOfTheSidecarFailsThePhoto(repoRoot);
    TheSidecarIsAskedForWithTheAlbumsOfItsRow(repoRoot);
    WriteOptionsFlowFromJobParamsToWriter(repoRoot);
    AMissingEditedVersionFailsThePhoto(repoRoot);
    AnEditMadeInPhotosIsCopiedFromTheDerivativesFolder(repoRoot, extended);
    AMarkedFileIsWrittenBesideThePhoto(repoRoot, standard, extended);
  }

  private static void WriteOptionsFlowFromJobParamsToWriter(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var targetDefault = export.Target();
    var defaultWriter = new RecordingOptionsWriter();
    Require(export.Run(targetDefault, item, defaultWriter).Single().Result.Success, "Default write options succeed.");
    Require(defaultWriter.AfterCopyOptions.SequenceEqual([new ExportWriteOptions(EmbedMetadataInFiles: false)])
        && defaultWriter.SidecarOptions.SequenceEqual([new ExportWriteOptions(EmbedMetadataInFiles: false)]),
        "When embedMetadataInFiles is absent from job params, AfterCopy and WriteSidecar receive EmbedMetadataInFiles = false.");

    var targetEmbed = Path.Combine(Path.GetDirectoryName(targetDefault)!, "embed");
    Directory.CreateDirectory(targetEmbed);
    var ordinals = export.Library.Rows("SELECT ordinal FROM minnex_items WHERE state = 'active' ORDER BY ordinal;").Select(int.Parse).ToArray();
    var embedExportId = ExportTestSupport.StoreExport(export.Library.DatabasePath, targetEmbed, ordinals);
    var embedWriter = new RecordingOptionsWriter();
    var results = PipelineEngineTestSupport.RunLaneBatch(
        new WriteExportStageExecutor(export.Library.DatabasePath, embedWriter, export.CreateDerivativeStore()),
        export.Library.DatabasePath,
        CopyStageTestLibrary.JobId,
        "subtask_export",
        ExportStageContracts.WriteExportStageId,
        new[] { new PipelineWorkItem($"item_{item.MinnexItemId}", 0, null, null, item.MinnexItemId) },
        ExportTestSupport.JobParams(embedExportId, targetEmbed, embedMetadataInFiles: true),
        CancellationToken.None);
    Require(results.Single().Result.Success, "Opt-in embed write options succeed.");
    Require(embedWriter.AfterCopyOptions.SequenceEqual([new ExportWriteOptions(EmbedMetadataInFiles: true)])
        && embedWriter.SidecarOptions.SequenceEqual([new ExportWriteOptions(EmbedMetadataInFiles: true)]),
        "When embedMetadataInFiles is true in job params, AfterCopy and WriteSidecar receive EmbedMetadataInFiles = true.");

    var targetCustom = Path.Combine(Path.GetDirectoryName(targetDefault)!, "custom");
    Directory.CreateDirectory(targetCustom);
    var customExportId = ExportTestSupport.StoreExport(export.Library.DatabasePath, targetCustom, ordinals);
    var customWriter = new RecordingOptionsWriter();
    var customResults = PipelineEngineTestSupport.RunLaneBatch(
        new WriteExportStageExecutor(export.Library.DatabasePath, customWriter, export.CreateDerivativeStore()),
        export.Library.DatabasePath,
        CopyStageTestLibrary.JobId,
        "subtask_export",
        ExportStageContracts.WriteExportStageId,
        new[] { new PipelineWorkItem($"item_{item.MinnexItemId}", 0, null, null, item.MinnexItemId) },
        ExportTestSupport.JobParams(customExportId, targetCustom, embedMetadataInFiles: true, aiValues: false, allRegions: true),
        CancellationToken.None);
    var expectedCustom = new ExportWriteOptions(EmbedMetadataInFiles: true, AiValues: false, AllRegions: true);
    Require(customResults.Single().Result.Success
        && customWriter.AfterCopyOptions.SequenceEqual([expectedCustom])
        && customWriter.SidecarOptions.SequenceEqual([expectedCustom]),
        "When aiValues and allRegions are set in job params, AfterCopy and WriteSidecar receive them.");
  }

  private static void EachFileGetsItsSidecarBesideIt(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();

    var result = export.Run(target, item, new SidecarWriter()).Single();
    var names = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(target, file).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
    Require(result.Result.Success && result.Result.OutputFields!["exported_files"] == "1", $"The photo is written and counts one file: {result.Result.ErrorMessage}.");
    Require(names.SequenceEqual(new[] { "2019/540502.jpg", "2019/540502.jpg.xmp" }), $"The file and its sidecar <file name>.xmp are beside each other, and no staged file stays: {string.Join(", ", names)}.");
    Require(File.ReadAllText(Path.Combine(target, "2019", "540502.jpg.xmp")) == SidecarWriter.TextOf("540502.jpg"), "The sidecar holds what the writer made.");
  }

  private static void BothFilesOfALivePhotoGetASidecarEach(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = LivePhoto(export);
    var target = export.Target();

    var result = export.Run(target, item, new SidecarWriter()).Single();
    var names = Directory.EnumerateFiles(Path.Combine(target, "phone")).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
    Require(result.Result.Success && result.Result.OutputFields!["exported_files"] == "2", $"Both files of the Live Photo are written: {result.Result.ErrorMessage}.");
    Require(names.SequenceEqual(new[] { "IMG_0003.HEIC", "IMG_0003.HEIC.xmp", "IMG_0003.MOV", "IMG_0003.MOV.xmp" }), $"Each half of the pair has a sidecar of its own: {string.Join(", ", names)}.");
  }

  private static void ASidecarThatCannotBeWrittenFailsThePhotoAndLeavesNoFile(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = LivePhoto(export);
    var target = export.Target();

    var result = export.Run(target, item, new SidecarWriter(refusal: "The sidecar of IMG_0003.HEIC could not be written: no tool.")).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == "The sidecar of IMG_0003.HEIC could not be written: no tool.", $"The sidecar's message fails the photo: {result.Result.ErrorMessage}.");
    Require(!Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "Neither file nor any sidecar stays.");
    Require(export.States().SequenceEqual(new[] { "planned", "planned" }), "Both rows stay planned.");
  }

  private static void ACancelWhileTheSidecarIsWrittenLeavesNoFile(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    using var stop = new CancellationTokenSource();

    var results = export.Run(target, item, new SidecarWriter(stop: stop), stop.Token);
    Require(results.Count == 0, "A stop while the sidecar is written gives the photo no result, so it runs again.");
    Require(!Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "No staged file, no file and no sidecar stays after the stop.");
    Require(export.States().SequenceEqual(new[] { "planned" }), "The file row stays planned.");
  }

  private static void ASidecarAlreadyThereIsNeverOverwritten(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    var there = Path.Combine(target, "2019", "540502.jpg.xmp");
    Directory.CreateDirectory(Path.GetDirectoryName(there)!);
    File.WriteAllText(there, "another sidecar");

    var result = export.Run(target, item, new SidecarWriter()).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == $"A file named 540502.jpg.xmp is already in {Path.Combine(target, "2019")}.", $"A sidecar name already there fails the photo: {result.Result.ErrorMessage}.");
    Require(File.ReadAllText(there) == "another sidecar" && Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == 1, "The file already there is unchanged, and the media file is not written.");
  }

  private static void ASidecarAlreadyThereWithTheSameBytesIsKept(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    var there = Path.Combine(target, "2019", "540502.jpg.xmp");
    Directory.CreateDirectory(Path.GetDirectoryName(there)!);
    File.WriteAllText(there, SidecarWriter.TextOf("540502.jpg"));
    var time = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(there, time);

    var result = export.Run(target, item, new SidecarWriter()).Single();
    Require(result.Result.Success && File.Exists(Path.Combine(target, "2019", "540502.jpg")), $"A sidecar there with the bytes the export writes lets the photo succeed: {result.Result.ErrorMessage}.");
    Require(File.GetLastWriteTimeUtc(there) == time && Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == 2, "The sidecar there is kept as it was and no staged file stays.");
  }

  private static void AFolderWithTheNameOfTheSidecarFailsThePhoto(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    Directory.CreateDirectory(Path.Combine(target, "2019", "540502.jpg.xmp"));

    var result = export.Run(target, item, new SidecarWriter()).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == $"A file named 540502.jpg.xmp is already in {Path.Combine(target, "2019")}.", $"A folder with the sidecar's name fails the photo: {result.Result.ErrorMessage}.");
    Require(!Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "No file is written.");
  }

  private static void TheSidecarIsAskedForWithTheAlbumsOfItsRow(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var other = export.AddPhoto("other", "standard", Jpeg, "2020/000000540502.jpg", "other", "2020");
    var target = export.Target();
    export.Library.Execute(
        "UPDATE export_files SET albums = $albums WHERE minnex_item_id = $item;",
        ("$albums", """[{"name":"Rome","folders":["Travel","2019"]},{"name":"a/b","folders":[]}]"""),
        ("$item", item.MinnexItemId));

    var writer = new SidecarWriter();
    Require(export.Run(target, item, writer).Single().Result.Success && export.Run(target, other, writer).Single().Result.Success, "Both photos are written.");
    var albums = writer.Asked.Select(asked => string.Join(";", asked.Albums.Select(album => string.Join("/", album.Folders.Append(album.Name))))).ToArray();
    Require(albums.SequenceEqual(new[] { "Travel/2019/Rome;a/b", string.Empty }), $"The sidecar is asked for with the albums of its row in order, and a row without albums gives none: {string.Join(" | ", albums)}.");
  }

  /// <summary>
  /// The engine stops, or the state write fails, after the file got its name: the file is on disk and its row is still
  /// planned. The next run finds the file it wrote, byte for byte its copy, keeps it as it is and marks the row written.
  /// </summary>
  private static void AFileWhoseStateWriteWasLostIsKeptByTheNextRun(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    var written = Path.Combine(target, "2019", "540502.jpg");

    export.RunWithLostStateWrite(target, item);
    Require(File.Exists(written) && export.States().SequenceEqual(new[] { "planned" }), "The file got its name and its row stayed planned.");
    var time = File.GetLastWriteTimeUtc(written);
    var sha = ExportTestSupport.Sha256(written);

    var again = export.Run(target, item).Single();
    Require(again.Result.Success, $"The next run of the photo succeeds: {again.Result.ErrorMessage}.");
    Require(export.States().SequenceEqual(new[] { "written" }), "The row is written.");
    Require(ExportTestSupport.Sha256(written) == sha && File.GetLastWriteTimeUtc(written) == time, "The file is kept as it was.");
    Require(Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == 1, "No staged file and no other file stays.");
  }

  /// <summary>
  /// A second export of the same photo to the same folder finds the file of the first, byte for byte its copy: the photo
  /// succeeds, its row is written, and the file is kept as it is.
  /// </summary>
  private static void ASecondExportToTheSameFolderKeepsTheFileAndSucceeds(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    var written = Path.Combine(target, "2019", "540502.jpg");
    Require(export.Run(target, item).Single().Result.Success && File.Exists(written), "The first export writes the file.");
    var time = File.GetLastWriteTimeUtc(written);
    var sha = ExportTestSupport.Sha256(written);

    Require(export.Target() == target && export.States().SequenceEqual(new[] { "planned" }), "The second export goes to the same folder with its own planned row.");
    var second = export.Run(target, item).Single();
    Require(second.Result.Success, $"The second export of the photo succeeds: {second.Result.ErrorMessage}.");
    Require(export.States().SequenceEqual(new[] { "written" }), "The row of the second export is written.");
    Require(ExportTestSupport.Sha256(written) == sha && File.GetLastWriteTimeUtc(written) == time, "The file of the first export is kept as it was.");
    Require(Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == 1, "No staged file and no other file stays.");
  }

  /// <summary>
  /// Both files of a Live Photo got their names and the state write was lost; then one of them is gone, as when the
  /// removal of a half could not finish. The next run keeps the file that is there and writes the one that is not.
  /// </summary>
  private static void APairWhoseStateWriteWasLostIsMadeWholeByTheNextRun(string repoRoot, IReadOnlyDictionary<string, (string Sha256, long Bytes)> manifest)
  {
    using var export = new StageExport(repoRoot);
    var item = LivePhoto(export);
    var target = export.Target();
    var still = Path.Combine(target, "phone", "IMG_0003.HEIC");
    var clip = Path.Combine(target, "phone", "IMG_0003.MOV");

    export.RunWithLostStateWrite(target, item);
    Require(File.Exists(still) && File.Exists(clip) && export.States().SequenceEqual(new[] { "planned", "planned" }), "Both files got their names and their rows stayed planned.");
    File.Delete(clip);

    var again = export.Run(target, item).Single();
    Require(again.Result.Success, $"The next run of the Live Photo succeeds: {again.Result.ErrorMessage}.");
    Require(ExportTestSupport.Sha256(still) == manifest[Heic].Sha256 && ExportTestSupport.Sha256(clip) == manifest[Mov].Sha256, "Both files are there, each byte for byte.");
    Require(export.States().SequenceEqual(new[] { "written", "written" }) && Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == 2, "Both rows are written and nothing else stays.");
  }

  /// <summary>
  /// The second file of a Live Photo cannot get its name: the first, already named in the same run, is removed again,
  /// so the folder holds no half of the pair. Once the name is free, the next run writes both files.
  /// </summary>
  private static void APairWhoseSecondNameIsTakenLeavesNoHalfAndRunsAgain(string repoRoot, IReadOnlyDictionary<string, (string Sha256, long Bytes)> manifest)
  {
    using var export = new StageExport(repoRoot);
    var item = LivePhoto(export);
    var target = export.Target();
    var clip = Path.Combine(target, "phone", "IMG_0003.MOV");

    var result = export.Run(target, item, new TakingWriter(clip)).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == $"A file named IMG_0003.MOV is already in {Path.Combine(target, "phone")}.", $"The name taken fails the photo: {result.Result.ErrorMessage}.");
    Require(!Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "No file of the pair stays.");
    Require(export.States().SequenceEqual(new[] { "planned", "planned" }), "Both rows stay planned.");

    Directory.Delete(clip);
    var again = export.Run(target, item).Single();
    Require(again.Result.Success && ExportTestSupport.Sha256(Path.Combine(target, "phone", "IMG_0003.HEIC")) == manifest[Heic].Sha256 && ExportTestSupport.Sha256(clip) == manifest[Mov].Sha256,
        $"Once the name is free, the next run writes both files: {again.Result.ErrorMessage}.");
  }

  /// <summary>A copy that fails on the disk fails the photo with a sentence of the export, not the text of the system.</summary>
  private static void ACopyThatCannotBeReadFailsWithASentenceOfItsOwn(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    StageItemResult result;
    using (new FileStream(Path.Combine(export.Library.PhotosRoot, "2019", "000000540502.jpg"), FileMode.Open, FileAccess.Read, FileShare.None))
    {
      result = export.Run(target, item).Single();
    }

    Require(!result.Result.Success && result.Result.ErrorMessage == "The files of this photo could not be copied to the export folder.", $"A copy that fails has the export's sentence: {result.Result.ErrorMessage}.");
    Require(!Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "No file stays.");
    Require(export.Run(target, item).Single().Result.Success, "Once the file can be read, a run writes it.");
  }

  private static PipelineWorkItem LivePhoto(StageExport export)
  {
    var item = export.AddPhoto("live", "extended-formats", Heic, "phone/IMG_0003.HEIC", "IMG_0003", "phone");
    export.AddPhoto("clip", "extended-formats", Mov, "phone/IMG_0003.MOV", "IMG_0003", "phone");
    ExportPlannerTests.Pair(export.Library, "live", ("clip", "motion_clip"));
    export.Library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';");
    return item;
  }

  private static void AWrittenFileIsTheSourceByteForByteAndASecondRunWritesNothing(string repoRoot, IReadOnlyDictionary<string, (string Sha256, long Bytes)> manifest)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    var source = Path.Combine(export.Library.PhotosRoot, "2019", "000000540502.jpg");
    File.SetLastWriteTimeUtc(source, new DateTime(2019, 6, 1, 12, 0, 0, DateTimeKind.Utc));

    var result = export.Run(target, item).Single();
    var written = Path.Combine(target, "2019", "540502.jpg");
    Require(result.Result.Success && result.Result.OutputFields!["exported_files"] == "1", $"The photo is written: {result.Result.ErrorMessage}.");
    Require(ExportTestSupport.Sha256(written) == manifest[Jpeg].Sha256, "The written file is the corpus file byte for byte.");
    Require(File.GetLastWriteTimeUtc(written) == File.GetLastWriteTimeUtc(source), "The written file keeps the last-write time of its source.");
    Require(export.States().SequenceEqual(new[] { "written" }), "The file row is written.");
    Require(!Directory.EnumerateFiles(target, "*.staged", SearchOption.AllDirectories).Any(), "No staged file stays.");

    var again = export.Run(target, item).Single();
    Require(again.Result.Success && again.Result.OutputFields!["exported_files"] == "0" && Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == 1,
        "A second run writes nothing and fails nothing.");
  }

  private static void BothFilesOfALivePhotoLandInOneFolder(string repoRoot, IReadOnlyDictionary<string, (string Sha256, long Bytes)> manifest)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("live", "extended-formats", Heic, "phone/IMG_0003.HEIC", "IMG_0003", "phone");
    export.AddPhoto("clip", "extended-formats", Mov, "phone/IMG_0003.MOV", "IMG_0003", "phone");
    ExportPlannerTests.Pair(export.Library, "live", ("clip", "motion_clip"));
    export.Library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';");
    var target = export.Target();

    var result = export.Run(target, item).Single();
    Require(result.Result.Success && result.Result.OutputFields!["exported_files"] == "2", $"Both files of the Live Photo are written: {result.Result.ErrorMessage}.");
    Require(ExportTestSupport.Sha256(Path.Combine(target, "phone", "IMG_0003.HEIC")) == manifest[Heic].Sha256
        && ExportTestSupport.Sha256(Path.Combine(target, "phone", "IMG_0003.MOV")) == manifest[Mov].Sha256,
        "The still and the motion clip land in one folder under one name, each byte for byte.");
  }

  private static void ACancelledWriteLeavesNoFileAndRunsAgain(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    using var stop = new CancellationTokenSource();

    var results = export.Run(target, item, new CancellingWriter(stop), stop.Token);
    Require(results.Count == 0, "A write stopped by a pause or a cancel gives the photo no result, so it runs again.");
    Require(!Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "No staged file and no target file stays after the stop.");
    Require(export.States().SequenceEqual(new[] { "planned" }), "The file row stays planned.");

    var again = export.Run(target, item).Single();
    Require(again.Result.Success && File.Exists(Path.Combine(target, "2019", "540502.jpg")), "A run with a new token writes the file.");
  }

  private static void AWriterThatRefusesFailsThePhotoAndLeavesNoFile(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();

    var result = export.Run(target, item, new RefusingWriter("The copy could not be finished.")).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == "The copy could not be finished.", $"The writer's message fails the photo: {result.Result.ErrorMessage}.");
    Require(!Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "No file stays.");
  }

  private static void AFolderThatCannotBeReachedFailsAndIsNotMade(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    Directory.Delete(target);

    var result = export.Run(target, item).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == $"The export folder '{target}' cannot be reached.", $"A folder that is gone fails the photo: {result.Result.ErrorMessage}.");
    Require(!Directory.Exists(target), "The export never makes its target folder itself.");

    Directory.CreateDirectory(target);
    Require(export.Run(target, item).Single().Result.Success && File.Exists(Path.Combine(target, "2019", "540502.jpg")), "Once the folder is back, a run writes the file.");
  }

  private static void AFileAlreadyThereIsNeverOverwritten(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var target = export.Target();
    var there = Path.Combine(target, "2019", "540502.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(there)!);
    File.WriteAllText(there, "another file");

    var result = export.Run(target, item).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == $"A file named 540502.jpg is already in {Path.Combine(target, "2019")}.", $"A name already there fails the photo: {result.Result.ErrorMessage}.");
    Require(File.ReadAllText(there) == "another file" && Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == 1, "The file already there is unchanged and nothing else stays.");
  }

  private static void AMissingOriginalFailsThePhoto(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    export.AddPhoto("keeps", "standard", Jpeg, "keeps/000000540502.jpg", "keeps", "keeps");
    var target = export.Target();
    File.Delete(Path.Combine(export.Library.PhotosRoot, "2019", "000000540502.jpg"));

    var result = export.Run(target, item).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == "The original file is missing.", $"A source file gone from disk fails the photo: {result.Result.ErrorMessage}.");
  }

  private static void AFolderOutsideTheExportFolderIsRefused(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "../outside");
    var target = export.Target();
    var outside = Path.GetFullPath(Path.Combine(target, "..", "outside"));

    var result = export.Run(target, item).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == "The folder '../outside' is not inside the export folder.", $"A folder outside the export folder is refused: {result.Result.ErrorMessage}.");
    Require(!Directory.Exists(outside), "No folder is made outside the export folder.");
  }

  private static void AFolderThatIsALinkIsNeverWrittenThrough(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019/june");
    var target = export.Target();
    var outside = Path.Combine(Path.GetDirectoryName(target)!, "outside");
    Directory.CreateDirectory(outside);
    var link = Path.Combine(target, "2019");
    CreateJunction(link, outside);
    try
    {
      var result = export.Run(target, item).Single();
      Require(!result.Result.Success && result.Result.ErrorMessage == "The folder '2019' in the export folder is a link.", $"A folder of the export that is a link fails the photo: {result.Result.ErrorMessage}.");
      Require(!Directory.EnumerateFileSystemEntries(outside).Any(), "Nothing is made or written through the link.");
      Require(export.States().SequenceEqual(new[] { "planned" }), "The file row stays planned.");
    }
    finally
    {
      Directory.Delete(link);
    }

    var again = export.Run(target, item).Single();
    Require(again.Result.Success && File.Exists(Path.Combine(target, "2019", "june", "540502.jpg")), $"Once the link is gone, a run writes the file: {again.Result.ErrorMessage}.");
  }

  private static void AMissingEditedVersionFailsThePhoto(string repoRoot)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    export.AddPhoto("missing_edit", "extended-formats", Png, "2019/underwater_bmx.png", "540502", "2019");
    export.Library.Execute("""
        UPDATE file_copies SET minnex_item_id = 'minnex_item_photo', state = 'missing' WHERE id = 'file_copy_missing_edit';
        DELETE FROM minnex_items WHERE id = 'minnex_item_missing_edit';
        UPDATE minnex_items SET file_copy_count = file_copy_count + 1 WHERE id = 'minnex_item_photo';
        INSERT INTO file_copy_intent (file_copy_id, marked_edit) VALUES ('file_copy_missing_edit', 1);
        """);
    File.Delete(Path.Combine(export.Library.PhotosRoot, "2019", "underwater_bmx.png"));
    var target = export.Target(editedVersions: true);

    var result = export.Run(target, item).Single();
    Require(!result.Result.Success && result.Result.ErrorMessage == "The original file is missing.",
        $"A missing edited version fails the photo with the missing message: {result.Result.ErrorMessage}.");
    Require(!Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "No file of the photo stays written when an edited version is missing.");
    Require(export.States().SequenceEqual(new[] { "planned", "planned" }), "Both planned rows stay planned.");

    // Disconnected source folder for an edited copy also fails the photo cleanly and leaves no file.
    export.Library.Execute("""
        INSERT INTO source_folders (id, name, root_name, ignores_case, parent_folder_names, created_at)
        VALUES ('source_folder_offline', 'OfflineDrive', 'OfflineDrive', 1, '[]', '2026-01-01T00:00:00.000Z');
        UPDATE file_copies SET source_folder_id = 'source_folder_offline', state = 'present' WHERE id = 'file_copy_missing_edit';
        """);
    var offlineTarget = export.Target(editedVersions: true, name: "target-offline");
    var offlineResult = export.Run(offlineTarget, item).Single();
    Require(!offlineResult.Result.Success && offlineResult.Result.ErrorMessage == "The folder of this photo is not connected.",
        $"An edited version on a disconnected source folder fails the photo cleanly: {offlineResult.Result.ErrorMessage}.");
    Require(!Directory.EnumerateFiles(offlineTarget, "*", SearchOption.AllDirectories).Any(), "No file stays written when an edited version's source folder is not connected.");
  }

  private static void AnEditMadeInPhotosIsCopiedFromTheDerivativesFolder(string repoRoot, IReadOnlyDictionary<string, (string Sha256, long Bytes)> extended)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    var derivativeId = $"derivative_{Guid.NewGuid():N}";
    var relativeDerivative = $"{item.MinnexItemId}/{derivativeId}.png";
    var derivativePath = Path.Combine(LibraryFiles.Derivatives(export.Library.DatabasePath), item.MinnexItemId!, $"{derivativeId}.png");
    Directory.CreateDirectory(Path.GetDirectoryName(derivativePath)!);
    File.Copy(ExportTestSupport.CorpusFile(repoRoot, "extended-formats", Png), derivativePath);
    var pngBytes = new FileInfo(derivativePath).Length;
    export.Library.Execute(
        """
        INSERT INTO photo_derivatives (id, minnex_item_id, kind, recipe, generated, file_path, width, height, format, bytes, sha256, state, created_at, updated_at)
        VALUES ($id, $item, 'edit', '{"ops":[{"op":"crop","x":0.1,"y":0.1,"w":0.5,"h":0.5}]}', 0, $file, 100, 100, 'png', $bytes, $sha, 'active', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        """,
        ("$id", derivativeId),
        ("$item", item.MinnexItemId),
        ("$file", relativeDerivative),
        ("$bytes", pngBytes),
        ("$sha", extended[Png].Sha256));

    // 1. Existing derivative file in the derivatives folder is copied byte-for-byte.
    var targetExisting = export.Target(editedVersions: true, name: "target-deriv-existing");
    var existingResult = export.Run(targetExisting, item).Single();
    var writtenExisting = Path.Combine(targetExisting, "2019", "540502.png");
    Require(existingResult.Result.Success && existingResult.Result.OutputFields!["exported_files"] == "2" && File.Exists(writtenExisting) && ExportTestSupport.Sha256(writtenExisting) == extended[Png].Sha256,
        $"An edit made in Photos is copied from the derivatives folder with its SHA-256: {existingResult.Result.ErrorMessage}.");

    // 2. With the cached derivative file deleted and the source photo present, the file is remade from its recipe and written.
    File.Delete(derivativePath);
    var targetRemade = export.Target(editedVersions: true, name: "target-deriv-remade");
    var remadeResult = export.Run(targetRemade, item).Single();
    var writtenRemade = Path.Combine(targetRemade, "2019", "540502.png");
    Require(remadeResult.Result.Success && File.Exists(derivativePath) && File.Exists(writtenRemade) && ExportTestSupport.Sha256(writtenRemade) == ExportTestSupport.Sha256(derivativePath) && new FileInfo(writtenRemade).Length > 0,
        $"With the derivative file deleted, export remakes it from its recipe and writes it: {remadeResult.Result.ErrorMessage}.");

    // 3. With the derivative row deleted after planning, the item fails with the expected message and leaves no file.
    var targetDeleted = export.Target(editedVersions: true, name: "target-deriv-deleted");
    export.Library.Execute("UPDATE photo_derivatives SET state = 'deleted' WHERE id = $id;", ("$id", derivativeId));
    var deletedResult = export.Run(targetDeleted, item).Single();
    Require(!deletedResult.Result.Success && deletedResult.Result.ErrorMessage == "The picture of this edited version cannot be made now.",
        $"A derivative deleted after planning fails cleanly: {deletedResult.Result.ErrorMessage}.");
    Require(!Directory.EnumerateFiles(targetDeleted, "*", SearchOption.AllDirectories).Any(), "No file stays written when a derivative cannot be made.");
  }

  private static void AMarkedFileIsWrittenBesideThePhoto(string repoRoot, IReadOnlyDictionary<string, (string Sha256, long Bytes)> standard, IReadOnlyDictionary<string, (string Sha256, long Bytes)> extended)
  {
    using var export = new StageExport(repoRoot);
    var item = export.AddPhoto("photo", "standard", Jpeg, "2019/000000540502.jpg", "540502", "2019");
    export.AddPhoto("marked", "extended-formats", Png, "2019/underwater_bmx.png", "540502", "2019");
    export.Library.Execute("""
        UPDATE file_copies SET minnex_item_id = 'minnex_item_photo' WHERE id = 'file_copy_marked';
        DELETE FROM minnex_items WHERE id = 'minnex_item_marked';
        UPDATE minnex_items SET file_copy_count = file_copy_count + 1 WHERE id = 'minnex_item_photo';
        INSERT INTO file_copy_intent (file_copy_id, marked_edit) VALUES ('file_copy_marked', 1);
        """);
    var target = export.Target(editedVersions: true);

    var result = export.Run(target, item).Single();
    var jpgOut = Path.Combine(target, "2019", "540502.jpg");
    var pngOut = Path.Combine(target, "2019", "540502.png");
    Require(result.Result.Success && result.Result.OutputFields!["exported_files"] == "2" && File.Exists(jpgOut) && File.Exists(pngOut),
        $"Both the visual JPEG and marked PNG land in one folder: {result.Result.ErrorMessage}.");
    Require(ExportTestSupport.Sha256(jpgOut) == standard[Jpeg].Sha256 && ExportTestSupport.Sha256(pngOut) == extended[Png].Sha256,
        "Both written files match the SHA-256 of their corpus manifests.");
  }

  /// <summary>A junction on Windows, where it needs no rights a symbolic link needs; a symbolic link elsewhere.</summary>
  internal static void CreateJunction(string link, string target)
  {
    if (!OperatingSystem.IsWindows())
    {
      Directory.CreateSymbolicLink(link, target);
      return;
    }

    using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
    {
      ArgumentList = { "/c", "mklink", "/J", link, target },
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
    }) ?? throw new InvalidOperationException("Could not start cmd.exe to make a junction.");
    process.WaitForExit();
    Require(process.ExitCode == 0, $"The junction {link} is made: {process.StandardError.ReadToEnd()}");
  }

  /// <summary>A library with corpus photos in its folder and an export of them stored as a start stores it.</summary>
  private sealed class StageExport : IDisposable
  {
    private readonly string repoRoot;
    private readonly string exports;
    private string? exportId;

    public StageExport(string repoRoot)
    {
      this.repoRoot = repoRoot;
      exports = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-stage-tests", Guid.NewGuid().ToString("N"));
    }

    public CopyStageTestLibrary Library { get; } = new();

    /// <summary>Copies a corpus file into the library's folder as the file of a photo with its resolved name and folder.</summary>
    public PipelineWorkItem AddPhoto(string key, string corpus, string corpusPath, string relativePath, string fileName, string folder)
    {
      var target = Path.Combine(Library.PhotosRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
      Directory.CreateDirectory(Path.GetDirectoryName(target)!);
      File.Copy(ExportTestSupport.CorpusFile(repoRoot, corpus, corpusPath), target);
      var item = Library.AddFile(key, relativePath);
      Library.Execute(
          """
          UPDATE file_copies SET size = $size WHERE id = $copy;
          UPDATE minnex_items SET file_name = $name, folder = $folder WHERE id = $item;
          """,
          ("$size", new FileInfo(target).Length),
          ("$copy", $"file_copy_{key}"),
          ("$name", fileName),
          ("$folder", folder),
          ("$item", item.MinnexItemId));
      return item;
    }

    /// <summary>A new target folder, and the export of the photos added so far to it.</summary>
    public string Target(bool editedVersions = false, string name = "target")
    {
      var target = Path.Combine(exports, name);
      Directory.CreateDirectory(target);
      var ordinals = Library.Rows("SELECT ordinal FROM minnex_items WHERE state = 'active' ORDER BY ordinal;").Select(int.Parse).ToArray();
      exportId = ExportTestSupport.StoreExport(Library.DatabasePath, target, ordinals, editedVersions);
      return target;
    }

    public DerivativeStore CreateDerivativeStore() =>
        new(Library.DatabasePath, new DerivativeEditor(Library.DatabasePath, MediaDecodeComposition.CreateProduction()));

    /// <summary>Runs the stage over one photo, with its work item numbered as the export numbered it.</summary>
    public IReadOnlyList<StageItemResult> Run(string target, PipelineWorkItem photo, IExportFileWriter? writer = null, CancellationToken token = default)
    {
      var index = int.Parse(Library.Rows("SELECT item_index FROM export_files WHERE export_id = $export AND minnex_item_id = $item;", ("$export", exportId), ("$item", photo.MinnexItemId)).First());
      return PipelineEngineTestSupport.RunLaneBatch(
          new WriteExportStageExecutor(Library.DatabasePath, writer ?? new NoExportFileWriter(), CreateDerivativeStore()),
          Library.DatabasePath,
          CopyStageTestLibrary.JobId,
          "subtask_export",
          ExportStageContracts.WriteExportStageId,
          new[] { new PipelineWorkItem($"item_{photo.MinnexItemId}", index, null, null, photo.MinnexItemId) },
          ExportTestSupport.JobParams(exportId!, target),
          token);
    }

    /// <summary>Runs the stage over one photo while every state write of the export's rows fails, as a write that does not commit.</summary>
    public void RunWithLostStateWrite(string target, PipelineWorkItem photo)
    {
      Library.Execute("CREATE TRIGGER lose_export_state BEFORE UPDATE OF state ON export_files BEGIN SELECT RAISE(ABORT, 'The state write is lost.'); END;");
      try
      {
        var results = Run(target, photo);
        Require(results.All(result => !result.Result.Success), "The photo whose state write is lost is not written.");
      }
      catch (Microsoft.Data.Sqlite.SqliteException)
      {
      }
      finally
      {
        Library.Execute("DROP TRIGGER lose_export_state;");
      }
    }

    public IReadOnlyList<string> States() => Library.Rows("SELECT state FROM export_files WHERE export_id = $export ORDER BY item_index, seq;", ("$export", exportId));

    public void Dispose()
    {
      Library.Dispose();
      TestFileSystem.DeleteDirectoryWithRetry(exports);
    }
  }

  /// <summary>Stops the job once the copy is staged, as a pause or a cancel does while a photo is written.</summary>
  private sealed class CancellingWriter(CancellationTokenSource stop) : IExportFileWriter
  {
    public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      Require(File.Exists(stagedPath) && stagedPath.EndsWith(".staged", StringComparison.Ordinal), "The copy is staged under a name of its own before it gets its name.");
      stop.Cancel();
      return null;
    }

    public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => null;
  }

  /// <summary>Takes the name of a file of the photo, with a folder, once that file is staged: its rename then fails.</summary>
  private sealed class TakingWriter(string taken) : IExportFileWriter
  {
    public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      if (stagedPath.StartsWith(taken + ".", StringComparison.Ordinal))
      {
        Directory.CreateDirectory(taken);
      }

      return null;
    }

    public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => null;
  }

  private sealed class RefusingWriter(string message) : IExportFileWriter
  {
    public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => message;

    public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => null;
  }

  /// <summary>Records the <see cref="ExportWriteOptions"/> received on each call.</summary>
  private sealed class RecordingOptionsWriter : IExportFileWriter
  {
    public List<ExportWriteOptions> AfterCopyOptions { get; } = new();

    public List<ExportWriteOptions> SidecarOptions { get; } = new();

    public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      AfterCopyOptions.Add(options);
      return null;
    }

    public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      SidecarOptions.Add(options);
      return null;
    }
  }

  /// <summary>
  /// Writes the text <c>sidecar of &lt;file name&gt;</c> as the sidecar of each file and keeps the albums each sidecar
  /// was asked for; or refuses the sidecar with a message, or cancels the job while the sidecar is written.
  /// </summary>
  private sealed class SidecarWriter(string? refusal = null, CancellationTokenSource? stop = null) : IExportFileWriter
  {
    public List<(string FileName, IReadOnlyList<ExportAlbumName> Albums)> Asked { get; } = new();

    public static string TextOf(string fileName) => $"sidecar of {fileName}";

    public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => null;

    public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      Require(!File.Exists(stagedPath) && stagedPath.EndsWith(".staged", StringComparison.Ordinal) && Path.GetFileName(stagedPath).StartsWith(file.FileName + ".xmp.", StringComparison.Ordinal),
          $"The sidecar is asked for under a new staged name of its own: {stagedPath}.");
      Asked.Add((file.FileName, file.Albums));
      if (refusal is not null)
      {
        return refusal;
      }

      File.WriteAllText(stagedPath, TextOf(file.FileName));
      stop?.Cancel();
      return null;
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
