using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using static MetadataEvidenceTestSupport;

internal static class MetadataExtractionStageExecutorTests
{
  public static Task RunAsync()
  {
    ExtractsImagesAndVideosInOneExiftoolBatchAndStoresOneDocumentPerFile();
    FailsOnlyTheCrashedImagesOrTheImageWithAnEmbeddedError();
    KeepsAVideoWhoseExiftoolReadFailsWithANote();
    ReadsNothingForARevisionWithEvidenceAndKeepsEarlierEvidenceWhenAChangeFails();
    ReturnsFinishedItemsWhenCancelledMidBatch();
    RejectsExtractionJobsWhenTheStageIsUnavailableWhileDiscoveryOnlyImportsContinue();
    FailsEveryItemWithActionableErrorWhenToolsAreMissing();
    StoresSidecarFilenameFolderAndFilesystemSourcesTogether();
    FailsOnlyTheItemWithAMalformedDeclaredSidecar();
    VideoProbesOnAllLanesShareTheToolGate();
    ACommitAppliedAgainAfterARollbackAddsItsCountersOnce();
    StoredDocumentsMapLikeTheDocumentsTheyWereWrittenFrom();
    return Task.CompletedTask;
  }

  private static void ExtractsImagesAndVideosInOneExiftoolBatchAndStoresOneDocumentPerFile()
  {
    using var root = CreateMediaRoot();
    using var fixtureRoot = CreateFixtureRoot(root.Path);
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path);
    var fixtureStore = new FixtureMetadataToolStore(fixtureRoot.Path);
    var exiftoolCalls = new List<IReadOnlyList<string>>();
    var executor = CreateExecutor(database.Path, slotSource => new MetadataToolAdapterSet(
            new RecordingImageAdapter(new FixtureImageMetadataToolAdapter(fixtureStore, slotSource), exiftoolCalls),
            new FixtureVideoMetadataToolAdapter(fixtureStore, slotSource)));

    Require(executor.LaneProfile == new StageLaneProfile(32, 8), "Extraction lanes should take batches of 32 files with at most 8 lanes.");
    var results = RunBatch(executor, database.Path, items);

    Require(results.Select(result => result.ItemId).SequenceEqual(items.Select(item => item.ItemId)), "Every item should get exactly one result, in item order.");
    Require(results.All(result => result.Result.Success), $"Every item should complete. Errors: {string.Join(" | ", results.Select(result => result.Result.ErrorMessage))}");
    Require(exiftoolCalls.Count == 1 && exiftoolCalls[0].Count == 4, "The three images and the video of a batch should go through one exiftool batch call.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 4, "The batch commit should write one evidence document per completed file.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM file_evidence WHERE extraction_job_id = '{JobId}' AND schema_version = {MetadataEvidenceDocument.SchemaVersion} AND evidence_version = 1 AND extracted_at = '2026-01-01T00:00:02.000Z';") == 4, $"Each document should name the extracting job, schema version {MetadataEvidenceDocument.SchemaVersion}, its first evidence version and the extraction time.");
    foreach (var result in results)
    {
      var discoveredFileId = items.Single(item => item.ItemId == result.ItemId).DiscoveredFileId!;
      var file = ReadFile(database.Path, discoveredFileId);
      var mapped = MapStored(database.Path, discoveredFileId);
      Require(result.Result.OutputFields?[PipelineReferenceStages.RawMetadataRecordField.Value] == $"{file.RevisionId}@1", "Each result should name the evidence it wrote: the revision and its evidence version.");
      Require(result.Result.OutputFields!["metadata_record_file_id"] == file.FileCopyId && result.Result.OutputFields["metadata_record_revision_id"] == file.RevisionId, "Each result should name the file copy and revision whose evidence it wrote.");
      Require(
              result.Result.OutputFields["metadata_field_count"] == mapped.Candidates.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                      && result.Result.OutputFields["metadata_warning_count"] == mapped.Warnings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
              "Each result should report the candidate and warning counts of its stored document.");
    }

    var images = items.Where(item => !IsVideo(item.FilePath!)).Select(item => MapStored(database.Path, item.DiscoveredFileId!)).ToArray();
    Require(images.All(mapped => mapped.Candidates.Any(field => field.Source == "ExifIFD:DateTimeOriginal" && field.NormalizedValue == "2019-06-15T14:32:00" && field.RawValue == "2019:06:15 14:32:00")), "Image dates should map from the precise exiftool key with the raw value kept.");
    Require(images.All(mapped => mapped.Candidates.Count(field => field.NormalizedName == "orientation") == 1), "Only the IFD0 orientation should become a candidate, although the thumbnail orientation is stored.");

    var video = items.Single(item => IsVideo(item.FilePath!));
    var videoEvidence = Stored(database.Path, video.DiscoveredFileId!);
    Require(videoEvidence.Document.MediaOutput("exiftool") is not null && videoEvidence.Document.MediaOutput("ffprobe") is not null, "A video document should store the exiftool and the ffprobe output.");
    Require(videoEvidence.Document.Tools.SequenceEqual(new Dictionary<string, string> { ["exiftool"] = "fixture", ["ffprobe"] = "fixture" }), "A video document should name the version of both tools.");
    var videoMapped = MapStored(database.Path, video.DiscoveredFileId!);
    Require(videoMapped.Candidates.Any(field => field.ExtractedByAdapter == "exiftool" && field.Source == "File:MIMEType" && field.NormalizedValue == "video/x-msvideo"), "A video should get exiftool candidates.");
    Require(videoMapped.Candidates.Any(field => field.ExtractedByAdapter == "ffprobe" && field.NormalizedName == "video_codec" && field.NormalizedValue == "mpeg4"), "A video should keep its ffprobe candidates.");

    foreach (var item in items)
    {
      var text = Scalar<string>(database.Path, $"SELECT json(doc) FROM file_evidence WHERE revision_id = '{RevisionOf(database.Path, item.DiscoveredFileId!)}';");
      using var document = JsonDocument.Parse(text);
      Require(
              !Strings(document.RootElement).Any(value => ContainsFolder(value, root.Path) || ContainsFolder(value, fixtureRoot.Path)),
              $"The document of {item.FilePath} should hold no part of the local folder path.");
    }

    RequireCountersMatchRecount(database.Path, items);
  }

  private static void FailsOnlyTheCrashedImagesOrTheImageWithAnEmbeddedError()
  {
    using var root = CreateMediaRoot();
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path);
    var exiftoolBatches = 0;
    var executor = CreateExecutor(database.Path, slotSource => new MetadataToolAdapterSet(
            new FakeImageAdapter(filePaths => ++exiftoolBatches == 1
                    ? filePaths.Select(filePath => MetadataToolInvocationResult.Failure(filePath, MetadataToolInvocationOutcome.ProcessCrashed, "exiftool stay-open process exited unexpectedly.", "Segmentation fault")).ToArray()
                    : filePaths.Select(filePath => filePath.EndsWith("IMG_0002.PNG", StringComparison.OrdinalIgnoreCase)
                            ? ExiftoolErrorJson(filePath, "Unknown file type")
                            : ExiftoolJsonFor(filePath)).ToArray()),
            new FakeVideoAdapter(filePath => MetadataToolInvocationResult.Success(filePath, FfprobeJson()))));

    var crashed = RunBatch(executor, database.Path, items);

    var video = items.Single(item => IsVideo(item.FilePath!));
    Require(crashed.Count == 4, "A crashed exiftool batch should still give every item a result.");
    Require(crashed.Where(result => result.ItemId != video.ItemId).All(result => !result.Result.Success && result.Result.ErrorMessage!.Contains("exited unexpectedly", StringComparison.Ordinal)), "An exiftool crash should fail every image of its batch with the tool error.");
    Require(crashed.Single(result => result.ItemId == video.ItemId).Result.Success, "An exiftool crash should not fail the video, whose required tool is ffprobe.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 1, "Failed items should write no evidence.");

    var images = items.Where(item => item.ItemId != video.ItemId).ToArray();
    var recovered = RunBatch(executor, database.Path, images);

    var failed = recovered.Where(result => !result.Result.Success).ToArray();
    Require(failed.Length == 1 && failed[0].ItemId == images.Single(item => item.FilePath!.EndsWith("IMG_0002.PNG", StringComparison.Ordinal)).ItemId, "An embedded ExifTool:Error should fail only its own image.");
    Require(failed[0].Result.ErrorMessage!.Contains("Unknown file type", StringComparison.Ordinal), "The item error should carry the embedded exiftool error.");
    Require(recovered.Count(result => result.Result.Success) == 2, "The other images of the batch should complete.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 3, "Only completed items should write evidence.");
    RequireCountersMatchRecount(database.Path, items.Where(item => Scalar<int>(database.Path, $"SELECT COUNT(*) FROM file_evidence WHERE revision_id = '{RevisionOf(database.Path, item.DiscoveredFileId!)}';") == 1));
  }

  private static void KeepsAVideoWhoseExiftoolReadFailsWithANote()
  {
    using var root = CreateMediaRoot();
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path);
    var executor = CreateExecutor(database.Path, slotSource => new MetadataToolAdapterSet(
            new FakeImageAdapter(filePaths => filePaths.Select(filePath => IsVideo(filePath) || filePath.EndsWith("IMG_0001.JPG", StringComparison.Ordinal)
                    ? MetadataToolInvocationResult.Failure(filePath, MetadataToolInvocationOutcome.ToolFailed, $"exiftool produced no output for '{filePath}'.")
                    : ExiftoolImageJson(filePath)).ToArray()),
            new FakeVideoAdapter(filePath => MetadataToolInvocationResult.Success(filePath, FfprobeJson()))));

    var results = RunBatch(executor, database.Path, items);

    var video = items.Single(item => IsVideo(item.FilePath!));
    var videoResult = results.Single(result => result.ItemId == video.ItemId).Result;
    Require(videoResult.Success, $"A video whose exiftool read fails should complete from its ffprobe output; error={videoResult.ErrorMessage}");
    Require(videoResult.Warnings?.Any(warning => warning.WarningType == "tool_failed" && warning.Message == "Metadata extraction recorded tool_failed warnings for a file.") == true, "The failed exiftool read should give the video a tool_failed warning.");
    var stored = Stored(database.Path, video.DiscoveredFileId!);
    Require(stored.Document.MediaOutput("exiftool") is null && stored.Document.MediaOutput("ffprobe") is not null, "The video document should keep the ffprobe output only.");
    Require(stored.Document.Tools.Keys.SequenceEqual(new[] { "ffprobe" }), "The video document should name only the tool whose output it holds.");
    Require(
            stored.Document.Notes.Any(note => note.Type == "tool_failed" && note.Adapter == "exiftool" && note.File == "CLIP_0004.AVI" && note.Message.Contains("exiftool produced no output for 'CLIP_0004.AVI'", StringComparison.Ordinal)),
            "The document should keep a tool_failed note that names the file without its folder.");
    var image = results.Single(result => result.ItemId == items.Single(item => item.FilePath!.EndsWith("IMG_0001.JPG", StringComparison.Ordinal)).ItemId).Result;
    Require(!image.Success && image.ErrorMessage!.Contains("exiftool produced no output", StringComparison.Ordinal), "An exiftool failure on an image should fail the image.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 3, "The failed image should write no evidence.");
  }

  /// <summary>
  /// A revision that already has evidence of the current schema completes without being read. A
  /// changed version of a file is a pending revision with evidence of its own; when its read fails,
  /// the earlier revision keeps its evidence.
  /// </summary>
  private static void ReadsNothingForARevisionWithEvidenceAndKeepsEarlierEvidenceWhenAChangeFails()
  {
    using var root = CreateMediaRoot();
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path);
    var crash = false;
    var reads = 0;
    var executor = CreateExecutor(database.Path, slotSource => new MetadataToolAdapterSet(
            new FakeImageAdapter(filePaths =>
            {
              reads += filePaths.Count;
              return filePaths.Select(filePath => crash
                      ? MetadataToolInvocationResult.Failure(filePath, MetadataToolInvocationOutcome.ProcessCrashed, "exiftool stay-open process exited unexpectedly.")
                      : ExiftoolJsonFor(filePath)).ToArray();
            }),
            new FakeVideoAdapter(filePath => MetadataToolInvocationResult.Success(filePath, FfprobeJson()))));

    var first = RunBatch(executor, database.Path, items);
    var readsAfterFirst = reads;
    var second = RunBatch(executor, database.Path, items);

    Require(first.Concat(second).All(result => result.Result.Success), "Both runs should complete every item.");
    Require(readsAfterFirst == 4 && reads == 4, $"A second run should read no file whose revision already has evidence; read {reads - readsAfterFirst}.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence WHERE evidence_version = 1;") == 4, "A second run should keep each revision's evidence.");
    Require(second.All(result => result.Result.OutputFields![PipelineReferenceStages.RawMetadataRecordField.Value].EndsWith("@1", StringComparison.Ordinal)), "The second run's results should name the stored evidence.");

    var image = items.Single(item => item.FilePath!.EndsWith("IMG_0001.JPG", StringComparison.Ordinal));
    var original = ReadFile(database.Path, image.DiscoveredFileId!);
    var earlierDocument = Scalar<string>(database.Path, $"SELECT json(doc) FROM file_evidence WHERE revision_id = '{original.RevisionId}';");
    var changed = LibraryTestRecords.AddPendingRevision(database.Path, "job_metadata_rescan", original.FileCopyId, "img_0001_v2", 5, ExtractedAt.AddHours(1));
    var changedItem = new PipelineWorkItem($"item_{changed.DiscoveredFileId}", 10, changed.DiscoveredFilePath, changed.DiscoveredFileId, null);
    crash = true;
    var failed = RunBatch(executor, database.Path, new[] { changedItem }).Single().Result;

    Require(!failed.Success, "A crashed read of a changed version should fail its item.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM file_evidence WHERE revision_id = '{changed.RevisionId}';") == 0, "A failed read should write no evidence for the pending revision.");
    Require(Scalar<string>(database.Path, $"SELECT json(doc) FROM file_evidence WHERE revision_id = '{original.RevisionId}';") == earlierDocument, "A failed read of a changed version should keep the earlier revision's evidence.");

    crash = false;
    var extracted = RunBatch(executor, database.Path, new[] { changedItem }).Single().Result;
    Require(extracted.Success && extracted.OutputFields![PipelineReferenceStages.RawMetadataRecordField.Value] == $"{changed.RevisionId}@1", "The pending revision should get evidence of its own.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 5, "The earlier revision's evidence should remain next to the new one.");
  }

  private static void ReturnsFinishedItemsWhenCancelledMidBatch()
  {
    using var root = CreateMediaRoot();
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path);
    using var cancellation = new CancellationTokenSource();
    var executor = CreateExecutor(database.Path, slotSource => new MetadataToolAdapterSet(
            FakeTools(slotSource).ImageAdapter,
            new FakeVideoAdapter(_ =>
            {
              cancellation.Cancel();
              throw new OperationCanceledException(cancellation.Token);
            })));

    var results = RunBatch(executor, database.Path, items, cancellation.Token);

    var video = items.Single(item => IsVideo(item.FilePath!));
    Require(results.Count == 3 && results.All(result => result.Result.Success), "Images finished before the cancellation should keep their completed results.");
    Require(results.All(result => result.ItemId != video.ItemId), "The item interrupted by the cancellation should get no result, so the engine releases it.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 3, "Only finished items should write evidence.");
    RequireCountersMatchRecount(database.Path, items.Where(item => item.ItemId != video.ItemId));
  }

  private static void RejectsExtractionJobsWhenTheStageIsUnavailableWhileDiscoveryOnlyImportsContinue()
  {
    using var root = CreateMediaRoot();
    using var database = CreateDatabase();
    using var jobParams = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
      sourceFolders = new[] { root.Path },
    }));
    var creation = new PipelineJobCreationService(
            database.Path,
            PipelineReferenceStages.CreateRegistry(),
            () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
            () => "job_unavailable_stage",
            stageAvailabilityProvider: new PipelineStageAvailabilityProvider(slotSource => new MetadataToolAdapterSet(
                    new UnavailableImageAdapter("exiftool was not found on this system. Install exiftool or set the configured exiftool path."),
                    new FakeVideoAdapter(filePath => MetadataToolInvocationResult.Success(filePath, FfprobeJson())))));

    try
    {
      creation.Create(new PipelineJobCreationRequest(
              PipelineJobType.Import,
              "Extraction with missing tools",
              new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.MetadataExtractionStageId },
              JobParams: jobParams.RootElement));
      Require(false, "Creating an import with an unavailable Extract Metadata stage should fail.");
    }
    catch (PipelineJobCreationException ex)
    {
      Require(ex.Rule == "stage_unavailable", "Unavailable stages should fail job creation with the stage_unavailable rule.");
      Require(ex.Message.Contains("Install exiftool", StringComparison.Ordinal), "Unavailable-stage errors should carry actionable install guidance.");
      Require(ex.StageId == PipelineReferenceStages.MetadataExtractionStageId, "Unavailable-stage errors should name the unavailable stage.");
    }

    var discoveryOnly = creation.Create(new PipelineJobCreationRequest(
            PipelineJobType.Import,
            "Discovery-only import with missing tools",
            new[] { PipelineReferenceStages.DiscoveryStageId },
            JobParams: jobParams.RootElement));
    Require(discoveryOnly.JobId == "job_unavailable_stage", "Discovery-only imports should still be created while Extract Metadata is unavailable.");
  }

  private static void FailsEveryItemWithActionableErrorWhenToolsAreMissing()
  {
    using var root = CreateMediaRoot();
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path);
    var executor = CreateExecutor(database.Path, slotSource => new MetadataToolAdapterSet(
            new UnavailableImageAdapter("exiftool was not found on this system. Install exiftool or set the configured exiftool path."),
            new FakeVideoAdapter(filePath => MetadataToolInvocationResult.Success(filePath, FfprobeJson()))));

    var results = RunBatch(executor, database.Path, items);

    Require(results.Count == items.Count && results.All(result => !result.Result.Success), "Every item of the batch should fail while a tool is missing, the video too.");
    Require(
            results.All(result => result.Result.ErrorMessage is { } message
                    && message.StartsWith("Extract Metadata is unavailable:", StringComparison.Ordinal)
                    && message.Contains("Install exiftool", StringComparison.Ordinal)
                    && message.Contains("Discovery-only imports", StringComparison.Ordinal)),
            "The item error should name the unavailable stage, the install step and the imports that still run.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 0, "Items failed for a missing tool should write no evidence.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM subtask_counts;") == 0, "Items failed for a missing tool should add no counters.");
  }

  private static void StoresSidecarFilenameFolderAndFilesystemSourcesTogether()
  {
    using var root = CreateEmptyRoot();
    var mediaDirectory = Directory.CreateDirectory(Path.Combine(root.Path, "2019", "06")).FullName;
    var mediaPath = Path.Combine(mediaDirectory, "IMG_20190615_143200.JPG");
    File.WriteAllBytes(mediaPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
    File.WriteAllText(Path.Combine(mediaDirectory, "IMG_20190615_143200.JPG.supplemental-metadata.json"), """
            { "photoTakenTime": { "timestamp": "1560609120" }, "title": "Beach day", "people": [ { "name": "Kari" } ] }
            """);
    File.WriteAllText(Path.Combine(mediaDirectory, "IMG_20190615_143200.xmp"), "<x:xmpmeta xmlns:x='adobe:ns:meta/'/>");
    File.WriteAllText(Path.Combine(mediaDirectory, "IMG_20190615_143200.JPG.json"), """{ "unrelated": true }""");
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path, new[] { mediaPath });
    var executor = CreateExecutor(database.Path, slotSource => new MetadataToolAdapterSet(
            new FakeImageAdapter(filePaths => filePaths.Select(filePath => filePath.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) ? XmpSidecarJson(filePath) : ExiftoolImageJson(filePath)).ToArray()),
            new FakeVideoAdapter(filePath => MetadataToolInvocationResult.Success(filePath, FfprobeJson()))));

    var result = RunBatch(executor, database.Path, items).Single().Result;

    Require(result.Success, $"The item should complete despite the unrelated adjacent JSON. error={result.ErrorMessage}");
    Require(result.Warnings?.Any(warning => warning.WarningType == "sidecar_signature_mismatch") == true, "The unrelated adjacent JSON should give a sidecar_signature_mismatch warning.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 1, "One document should exist for the media file.");
    var mapped = MapStored(database.Path, items[0].DiscoveredFileId!);
    Require(mapped.Candidates.Count(field => field.Source == "takeout:photoTakenTime.timestamp" && field.ExtractedByAdapter == "takeout_parser") == 1, "The Takeout capture time should map with Takeout provenance.");
    Require(mapped.Candidates.Count(field => field.NormalizedName == "people_tags" && field.SourceCategory == "takeout") == 1, "The Takeout people tags should map.");
    Require(mapped.Candidates.Any(field => field.SourceCategory == "xmp_sidecar" && field.Source == "XMP-dc:Title" && field.SourceFile == "IMG_20190615_143200.xmp"), "The XMP sidecar candidates should carry the precise key and the sidecar file name.");
    Require(mapped.Candidates.Count(field => field.Source == "filename:compact_datetime" && field.NormalizedValue == "2019-06-15T14:32:00") == 1, "The file name date should be a filename timestamp.");
    Require(mapped.Candidates.Count(field => field.Source == "folder:year_month_nested" && field.SourceCategory == "folder") == 1, "The year and month folders should give a folder timestamp.");
    Require(mapped.Candidates.Count(field => field.Source == "filesystem:modified" && field.SourceCategory == "filesystem") == 1, "The file's modified time should be a date candidate.");
    Require(
            Stored(database.Path, items[0].DiscoveredFileId!).Document.FilesystemCreated is null
                    || mapped.Candidates.Count(field => field.Source == "filesystem:created" && field.SourceCategory == "filesystem") == 1,
            "The file's created time should be a date candidate when the platform reports it.");
    Require(
            string.Join(",", mapped.Sidecars.Select(sidecar => $"{sidecar.SidecarType}={sidecar.Status}").Order(StringComparer.Ordinal)) == "takeout_json=read,takeout_json=warning,xmp=read",
            "The Takeout and XMP sidecars should be read and the unrelated JSON kept with a warning.");
    Require(mapped.Warnings.Count(warning => warning.WarningType == "sidecar_signature_mismatch" && warning.SourceFile == "IMG_20190615_143200.JPG.json") == 1, "The signature mismatch should be kept as a note that names the sidecar file.");
    RequireCountersMatchRecount(database.Path, items);
  }

  private static void FailsOnlyTheItemWithAMalformedDeclaredSidecar()
  {
    using var root = CreateEmptyRoot();
    var jpeg = Path.Combine(root.Path, "IMG_0001.JPG");
    var png = Path.Combine(root.Path, "IMG_0002.PNG");
    File.WriteAllBytes(jpeg, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
    File.WriteAllText(Path.Combine(root.Path, "IMG_0001.JPG.supplemental-metadata.json"), "{ not valid json");
    File.WriteAllBytes(png, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path, new[] { jpeg, png });
    var executor = CreateExecutor(database.Path, FakeTools);

    var results = RunBatch(executor, database.Path, items);

    var failed = results.Single(result => result.ItemId == items[0].ItemId).Result;
    Require(!failed.Success && failed.ErrorMessage!.Contains("not valid JSON", StringComparison.Ordinal), $"A malformed Takeout sidecar should fail its item with a clear error; got {failed.ErrorMessage}.");
    Require(results.Single(result => result.ItemId == items[1].ItemId).Result.Success, "A file without sidecar problems should complete.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 1, "The failed item must write no evidence.");
    RequireCountersMatchRecount(database.Path, items.Skip(1));
  }

  /// <summary>
  /// Four lanes probe videos at the same time through one shared tool gate with a single slot.
  /// Each lane gets its own slot source, so only the shared gate keeps the probes to one at a time.
  /// </summary>
  private static void VideoProbesOnAllLanesShareTheToolGate()
  {
    using var root = CreateEmptyRoot();
    for (var index = 0; index < 8; index++)
    {
      File.WriteAllBytes(Path.Combine(root.Path, $"CLIP_{index:D4}.AVI"), new byte[] { 0x52, 0x49, 0x46, (byte)index });
    }

    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path);
    var governor = new PipelineResourceGovernor(new PipelineResourceGovernorOptions(ExternalToolConcurrencyLimit: 1));
    var probes = new ProbeCounter();
    var executor = new MetadataExtractionStageExecutor(
            database.Path,
            toolAdapterFactory: slotSource => new MetadataToolAdapterSet(
                    FakeTools(slotSource).ImageAdapter,
                    new SlotHoldingVideoAdapter(slotSource, probes)),
            acquireToolSlot: governor.AcquireExternalToolSlot);

    var lanes = Enumerable.Range(0, 4)
            .Select(lane => Task.Run(() => RunBatch(executor, database.Path, items.Skip(lane * 2).Take(2).ToArray())))
            .ToArray();
    Require(Task.WaitAll(lanes, TimeSpan.FromSeconds(30)), "The four lanes should finish.");

    Require(lanes.All(lane => lane.Result.Count == 2 && lane.Result.All(result => result.Result.Success)), "Every video on every lane should complete.");
    Require(probes.Total == 8, $"Every video should be probed once; probed {probes.Total}.");
    Require(probes.Peak == 1, $"Probes on all lanes should share the one-slot gate; at most {probes.Peak} ran at once.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 8, "Every probed video should write its evidence.");
    RequireCountersMatchRecount(database.Path, items);
  }

  /// <summary>
  /// The writer applies a delegate again after a busy rollback. The counters must count the batch
  /// once, and the evidence must keep its first version.
  /// </summary>
  private static void ACommitAppliedAgainAfterARollbackAddsItsCountersOnce()
  {
    using var root = CreateMediaRoot();
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path);
    var executor = CreateExecutor(database.Path, FakeTools);
    var context = new StageLaneContext(database.Path, JobId, SubtaskId, PipelineReferenceStages.MetadataExtractionStageId, PipelineExecutionClass.StreamingItemWorker, EmptyJobParams(), 0, (_, _) => { });
    using var lane = executor.OpenLane(context);
    var commit = lane.ExecuteBatch(items, CancellationToken.None);

    using var connection = PipelineSqlite.OpenReadWrite(database.Path);
    using (var transaction = connection.BeginTransaction(deferred: false))
    {
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      commit(command);
      transaction.Rollback();
    }

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence;") == 0 && Scalar<int>(database.Path, "SELECT COUNT(*) FROM subtask_counts;") == 0, "A rolled-back commit should leave no evidence and no counters.");
    IReadOnlyList<StageItemResult> results;
    using (var transaction = connection.BeginTransaction(deferred: false))
    {
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      results = commit(command);
      transaction.Commit();
    }

    Require(results.All(result => result.Result.Success && result.Result.OutputFields![PipelineReferenceStages.RawMetadataRecordField.Value].EndsWith("@1", StringComparison.Ordinal)), "The applied commit should name the first evidence version of every file.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_evidence WHERE evidence_version = 1;") == 4, "Every file should keep evidence version 1.");
    RequireCountersMatchRecount(database.Path, items);
  }

  /// <summary>
  /// A document read back through json(doc) maps to the same candidates, warnings, technical rows
  /// and sidecar rows as the document it was written from, numbers and non-ASCII text included.
  /// </summary>
  private static void StoredDocumentsMapLikeTheDocumentsTheyWereWrittenFrom()
  {
    using var root = CreateEmptyRoot();
    var mediaPath = Path.Combine(root.Path, "IMG_4521.HEIC");
    var sidecarPath = mediaPath + ".xmp";
    File.WriteAllBytes(mediaPath, new byte[] { 1, 2, 3 });
    File.WriteAllText(sidecarPath, "<x:xmpmeta xmlns:x='adobe:ns:meta/'/>");
    using var database = CreateDatabase();
    var items = SeedDiscoveredFiles(database.Path, root.Path, new[] { mediaPath });
    using var exiftool = JsonDocument.Parse($$"""
            {
              "SourceFile": "{{mediaPath.Replace('\\', '/')}}",
              "ExifTool:ExifToolVersion": 13.590,
              "File:MIMEType": "image/heic",
              "File:ImageWidth": 4032, "File:ImageHeight": 3024,
              "IFD0:Make": "Apple", "IFD0:Model": "iPhone 12 – Ærø 東京",
              "ExifIFD:DateTimeOriginal": "2019:06:15 14:32:00",
              "ExifIFD:ExposureTime": 1e-3, "ExifIFD:FNumber": 1.60, "ExifIFD:ISO": 32, "ExifIFD:FocalLength": 4.2000,
              "Composite:GPSLatitude": 59.9127, "Composite:GPSLongitude": -10.75, "Composite:GPSAltitude": 12.30,
              "XMP-dc:Subject": ["beach", "", "Kari \"K\" Nordmann"],
              "IFD0:Orientation": 6
            }
            """);
    using var sidecar = JsonDocument.Parse("""
            { "SourceFile": "IMG_4521.HEIC.xmp", "XMP-dc:Title": "Strand – dag", "XMP-xmp:Rating": 4, "XMP-exif:GPSLatitude": 59.91, "XMP-exif:GPSLongitude": 10.75 }
            """);
    var captured = new List<CapturedSidecar>
    {
      new(new DetectedSidecarCandidate(sidecarPath, MetadataSidecarDetector.XmpSidecarType, SidecarForm.FullFilename), "read", "exiftool", sidecar.RootElement.Clone()),
    };
    var document = MetadataEvidenceBuilder.Build(
            mediaPath,
            new Dictionary<string, string> { ["exiftool"] = "13.59" },
            exiftool.RootElement.Clone(),
            null,
            captured,
            "2024-01-02T09:10:11Z",
            new[] { new EvidenceNote("tool_stderr_output", "warning", $"exiftool reported diagnostics while reading '{mediaPath}': minor", "exiftool", "tool", "exiftool", mediaPath) });
    var file = ReadFile(database.Path, items[0].DiscoveredFileId!);

    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    {
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      Require(MetadataEvidenceStore.Upsert(command, file.RevisionId, JobId, "2026-01-01T00:00:02.000Z", Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document))) == 1, "A first document should get evidence version 1.");
      transaction.Commit();
    }

    var stored = Stored(database.Path, file.DiscoveredFileId);
    var expected = MetadataEvidenceMapper.Map(document, 1, file);
    var actual = MetadataEvidenceMapper.Map(stored.Document, stored.EvidenceVersion, file);
    Require(expected.Candidates.Count > 10, "The sample document should map to many candidates.");
    Require(actual.Candidates.SequenceEqual(expected.Candidates), $"Candidates read back through json(doc) should equal those of the written document. First difference: {FirstDifference(expected.Candidates, actual.Candidates)}");
    Require(actual.Warnings.SequenceEqual(expected.Warnings), "Warnings read back should equal those of the written document.");
    Require(actual.TechnicalProfile.SequenceEqual(expected.TechnicalProfile), "Technical profile rows read back should equal those of the written document.");
    Require(actual.Sidecars.SequenceEqual(expected.Sidecars), "Sidecar rows read back should equal those of the written document.");
    Require(Scalar<int>(database.Path, $"SELECT json_valid(doc, 4) FROM file_evidence WHERE revision_id = '{file.RevisionId}';") == 1, "The stored document should be JSONB.");

    // A document stored with the arguments of schema version 1 or 2 still maps the same.
    Execute(database.Path, "UPDATE file_evidence SET schema_version = 1;");
    Require(MetadataEvidenceMapper.Map(Stored(database.Path, file.DiscoveredFileId).Document, 1, file).Candidates.SequenceEqual(expected.Candidates), "A schema version 1 document should still be read.");
    Execute(database.Path, "UPDATE file_evidence SET schema_version = 2;");
    var v2 = Stored(database.Path, file.DiscoveredFileId).Document;
    Require(v2.Catalogues.Count == 0 && MetadataEvidenceMapper.Map(v2, 1, file).Candidates.SequenceEqual(expected.Candidates), "A schema version 2 document should still be read with empty catalogues.");
    var unknownVersion = MetadataEvidenceDocument.SchemaVersion + 1;
    Execute(database.Path, $"UPDATE file_evidence SET schema_version = {unknownVersion};");
    try
    {
      Stored(database.Path, file.DiscoveredFileId);
      Require(false, "Reading a document with an unknown schema version should fail.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains($"schema version {unknownVersion}", StringComparison.Ordinal))
    {
    }
  }

  private static void RequireCountersMatchRecount(string databasePath, IEnumerable<PipelineWorkItem> extracted)
  {
    var counters = Counters(databasePath, SubtaskId);
    var recount = Recount(databasePath, extracted.Select(item => item.DiscoveredFileId!));
    Require(
            counters.SequenceEqual(recount),
            $"The subtask counters should equal a recount over the stored documents. counters=[{string.Join(", ", counters)}] recount=[{string.Join(", ", recount)}]");
  }

  private static DiscoveredFileRow ReadFile(string databasePath, string discoveredFileId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return ImportDiscoveryRepository.ReadDiscoveredFile(connection, discoveredFileId)!;
  }

  private static string FirstDifference(IReadOnlyList<RawMetadataFieldRow> expected, IReadOnlyList<RawMetadataFieldRow> actual)
  {
    for (var index = 0; index < Math.Max(expected.Count, actual.Count); index++)
    {
      var left = index < expected.Count ? expected[index] : null;
      var right = index < actual.Count ? actual[index] : null;
      if (left != right)
      {
        return $"#{index}: expected {left}, got {right}";
      }
    }

    return "none";
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static bool ContainsFolder(string value, string folder) =>
          value.Contains(folder, StringComparison.OrdinalIgnoreCase)
          || value.Contains(folder.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

  private static TemporaryDirectory CreateFixtureRoot(string mediaRoot)
  {
    var root = CreateEmptyRoot();
    Directory.CreateDirectory(Path.Combine(root.Path, "exiftool"));
    Directory.CreateDirectory(Path.Combine(root.Path, "ffprobe"));
    foreach (var mediaPath in Directory.EnumerateFiles(mediaRoot))
    {
      var sha256 = Sha256Of(mediaPath);
      var itemId = Path.GetFileNameWithoutExtension(mediaPath).ToLowerInvariant();
      var exiftool = IsVideo(mediaPath) ? ExiftoolVideoJson(mediaPath) : ExiftoolImageJson(mediaPath);
      File.WriteAllText(Path.Combine(root.Path, "exiftool", $"{itemId}.{sha256}.json"), JsonSerializer.Serialize(new
      {
        command = new[] { "exiftool", "-json", "-a", "-G1:4", "-n", mediaPath },
        exit_code = 0,
        stderr = "",
        parsed_json = new[] { exiftool.Output!.Value },
      }));
      if (IsVideo(mediaPath))
      {
        File.WriteAllText(Path.Combine(root.Path, "ffprobe", $"{itemId}.{sha256}.json"), JsonSerializer.Serialize(new
        {
          command = new[] { "ffprobe", "-v", "quiet", "-print_format", "json", "-show_format", "-show_streams", mediaPath },
          exit_code = 0,
          stderr = "",
          parsed_json = FfprobeJson(),
        }));
      }
    }

    return root;
  }

  private static string Sha256Of(string filePath)
  {
    using var stream = File.OpenRead(filePath);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
  }

  private sealed class RecordingImageAdapter : IImageMetadataToolAdapter
  {
    private readonly IImageMetadataToolAdapter inner;
    private readonly List<IReadOnlyList<string>> calls;

    public RecordingImageAdapter(IImageMetadataToolAdapter inner, List<IReadOnlyList<string>> calls)
    {
      this.inner = inner;
      this.calls = calls;
    }

    public string AdapterName => inner.AdapterName;

    public MetadataToolAvailability ProbeAvailability() => inner.ProbeAvailability();

    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken)
    {
      calls.Add(filePaths.ToArray());
      return inner.ExtractBatch(filePaths, cancellationToken);
    }

    public void Dispose() => inner.Dispose();
  }

  private sealed class ProbeCounter
  {
    private readonly object gate = new();
    private int running;

    public int Total { get; private set; }

    public int Peak { get; private set; }

    public void Enter()
    {
      lock (gate)
      {
        running++;
        Total++;
        Peak = Math.Max(Peak, running);
      }
    }

    public void Exit()
    {
      lock (gate)
      {
        running--;
      }
    }
  }

  /// <summary>An ffprobe stand-in that holds one tool slot of its lane's slot source while it runs, like the real adapter.</summary>
  private sealed class SlotHoldingVideoAdapter : IVideoMetadataToolAdapter
  {
    private readonly ExternalToolSlotSource slotSource;
    private readonly ProbeCounter probes;

    public SlotHoldingVideoAdapter(ExternalToolSlotSource slotSource, ProbeCounter probes)
    {
      this.slotSource = slotSource;
      this.probes = probes;
    }

    public string AdapterName => "ffprobe";

    public MetadataToolAvailability ProbeAvailability() => new(true, "ffprobe", "fake://ffprobe", "test", null);

    public MetadataToolInvocationResult Probe(string filePath, CancellationToken cancellationToken)
    {
      using var slot = slotSource.Acquire(cancellationToken);
      probes.Enter();
      try
      {
        Thread.Sleep(20);
        return MetadataToolInvocationResult.Success(filePath, FfprobeJson());
      }
      finally
      {
        probes.Exit();
      }
    }

    public void Dispose()
    {
    }
  }

  private sealed class UnavailableImageAdapter : IImageMetadataToolAdapter
  {
    private readonly string error;

    public UnavailableImageAdapter(string error) => this.error = error;

    public string AdapterName => "exiftool";

    public MetadataToolAvailability ProbeAvailability() => new(false, "exiftool", null, null, error);

    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unavailable adapters must not extract.");

    public void Dispose()
    {
    }
  }
}
