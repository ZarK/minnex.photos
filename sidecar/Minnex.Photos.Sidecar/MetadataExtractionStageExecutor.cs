using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>The counters that metadata extraction adds per subtask; the extraction summary reads them.</summary>
public static class ExtractionCounters
{
  /// <summary>Candidates per source category (label).</summary>
  public const string FieldCategory = "field_category";

  /// <summary>Warnings of the extracted files: stored notes and warnings the mapping derives.</summary>
  public const string Warnings = "warnings";

  /// <summary>Files with at least one technical profile property.</summary>
  public const string TechnicalProfileFiles = "technical_profile_files";

  /// <summary>Technical profile properties of the extracted files.</summary>
  public const string TechnicalProperties = "technical_properties";

  /// <summary>Detected sidecar files per sidecar type (label).</summary>
  public const string SidecarType = "sidecar_type";
}

/// <summary>
/// Extracts metadata evidence in batches and writes one evidence document per revision. A revision
/// that already has a document of the current schema version is not read again, and a revision that
/// was discarded or damaged is left as it is. Each lane owns one tool adapter set, so one stay-open
/// exiftool process reads every file of the lane's batches, images and videos; the lane count bounds
/// the exiftool processes. Videos are also probed one at a time through ffprobe.
/// </summary>
public sealed class MetadataExtractionStageExecutor : IBatchStageExecutor
{
  private const string UnknownToolVersion = "unknown";
  private readonly string databasePath;
  private readonly Func<DateTimeOffset> clock;
  private readonly ImportDiscoveryRepository discoveryRepository;
  private readonly Func<ExternalToolSlotSource, MetadataToolAdapterSet> toolAdapterFactory;
  private readonly Func<CancellationToken, IDisposable>? acquireToolSlot;
  private readonly MediaFormatCatalog formatCatalog;
  private readonly MetadataSidecarExtractor sidecarExtractor = new();
  private readonly CatalogueRecordCache catalogueCache = new();

  /// <param name="acquireToolSlot">
  /// The shared external tool gate. Each ffprobe run holds one slot; the stay-open exiftool
  /// process of a lane takes none. Without a gate, tool runs are not limited here.
  /// </param>
  public MetadataExtractionStageExecutor(
          string databasePath,
          Func<DateTimeOffset>? utcNow = null,
          Func<ExternalToolSlotSource, MetadataToolAdapterSet>? toolAdapterFactory = null,
          Func<CancellationToken, IDisposable>? acquireToolSlot = null,
          MetadataExtractionToolOptions? toolOptions = null,
          MediaFormatCatalog? formatCatalog = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    var options = MetadataExtractionToolOptions.Normalize(toolOptions ?? MetadataExtractionToolOptions.FromEnvironment(Environment.GetEnvironmentVariable));
    this.toolAdapterFactory = toolAdapterFactory ?? (slotSource => CreateProductionAdapterSet(options, slotSource));
    this.acquireToolSlot = acquireToolSlot;
    this.formatCatalog = formatCatalog ?? MediaFormatCatalog.CreateDefault();
    discoveryRepository = new ImportDiscoveryRepository(databasePath, clock);
  }

  public StageId StageId => PipelineReferenceStages.MetadataExtractionStageId;

  /// <summary>One exiftool batch of 32 files per lane cycle and at most 8 exiftool processes.</summary>
  public StageLaneProfile LaneProfile { get; } = new(32, 8);

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new ExtractionLane(this, context.JobId, context.SubtaskId);
  }

  private static MetadataToolAdapterSet CreateProductionAdapterSet(MetadataExtractionToolOptions options, ExternalToolSlotSource slotSource)
  {
    var launcher = new DefaultExternalProcessLauncher();
    var locator = new MetadataToolLocator(launcher);
    return new MetadataToolAdapterSet(
            new ExiftoolStayOpenAdapter(launcher, locator, options),
            new FfprobeAdapter(launcher, locator, options, slotSource));
  }

  private ExternalToolSlotSource CreateSlotSource() =>
          acquireToolSlot is null ? new ExternalToolSlotSource() : new ExternalToolSlotSource(acquireToolSlot);

  private bool IsVideo(DiscoveredFileRow discoveredFile) =>
          formatCatalog.Classify(discoveredFile.FileFormat)?.Entry.Kind == MediaFormatKind.Video;

  /// <summary>The serialized document of one extracted file and what its mapping counted.</summary>
  private sealed record ExtractedEvidence(
          string DocumentJson,
          int FieldCount,
          int WarningCount,
          IReadOnlyList<StageExecutionWarning>? Warnings,
          IReadOnlyList<SubtaskCount> Counts,
          IReadOnlyList<EmbeddedPersonName> Names,
          IReadOnlyList<DerivationFact> DerivationFacts,
          ApplePhotosRecords.Row? Apple,
          FilePlaceNames? Places,
          int CatalogueCount);

  /// <summary>The outcome of one item: evidence to write, a result without a write, or a failure.</summary>
  private sealed record ItemBuild(
          DiscoveredFileRow? DiscoveredFile,
          ExtractedEvidence? Evidence,
          StageExecutionResult? Result);

  /// <summary>
  /// The result of an item whose revision needs no extraction: it already has a current document,
  /// or it was discarded or damaged. Its output still names the revision, so the item goes on.
  /// </summary>
  private static StageExecutionResult Unread(DiscoveredFileRow file, int? evidenceVersion) => new(
          Success: true,
          OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
          {
            [PipelineReferenceStages.RawMetadataRecordField.Value] = string.Create(CultureInfo.InvariantCulture, $"{file.RevisionId}@{evidenceVersion ?? 0}"),
            ["metadata_record_file_id"] = file.FileCopyId,
            ["metadata_record_revision_id"] = file.RevisionId,
          });

  private sealed class ExtractionLane : IStageLane
  {
    private readonly MetadataExtractionStageExecutor executor;
    private readonly string jobId;
    private readonly string subtaskId;
    private readonly MetadataToolAdapterSet adapters;
    private string? availabilityError;
    private bool availabilityProbed;
    private string exiftoolVersion = UnknownToolVersion;
    private string ffprobeVersion = UnknownToolVersion;

    public ExtractionLane(MetadataExtractionStageExecutor executor, string jobId, string subtaskId)
    {
      this.executor = executor;
      this.jobId = jobId;
      this.subtaskId = subtaskId;
      adapters = executor.toolAdapterFactory(executor.CreateSlotSource());
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      var extractedAt = executor.clock().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
      var builds = new Dictionary<string, ItemBuild>(StringComparer.Ordinal);
      IReadOnlyDictionary<string, DiscoveredFileRow> files;
      IReadOnlyList<CatalogueLocation> catalogues;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        files = executor.discoveryRepository.LoadDiscoveredFiles(connection, jobId, items);
        catalogues = Catalogues.ListConnected(connection, LibraryHost.Id);
      }

      var found = new List<(PipelineWorkItem Item, DiscoveredFileRow File)>();
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        foreach (var item in items)
        {
          if (!files.TryGetValue(item.ItemId, out var file))
          {
            builds[item.ItemId] = Failed(null, "The discovered file for this item was not found.");
          }
          else if (file.RevisionState is null or FileCopyRevisions.Damaged)
          {
            builds[item.ItemId] = new ItemBuild(file, null, Unread(file, null));
          }
          else if (file.Outcome != "unfinished" && MetadataEvidenceStore.ReadSchemaVersion(connection, file.RevisionId) == MetadataEvidenceDocument.SchemaVersion)
          {
            // The revision's bytes and this stage's output are unchanged: nothing is read. A file that runs again (a step left
            // unfinished, or a file beside it that the reader takes values from added, changed or removed: XMP, Takeout JSON,
            // osxphotos record, plist, AAE or meta/<stem>.json) is read again.
            using var command = connection.CreateCommand();
            builds[item.ItemId] = new ItemBuild(file, null, Unread(file, MetadataEvidenceStore.ReadVersion(command, file.RevisionId)));
          }
          else if (file.DiscoveredFilePath.Length == 0)
          {
            builds[item.ItemId] = Failed(file, "The source folder of this file is not connected on this computer.");
          }
          else
          {
            found.Add((item, file));
          }
        }
      }

      var unavailable = DescribeUnavailability();
      if (unavailable is not null)
      {
        foreach (var (item, file) in found)
        {
          builds[item.ItemId] = Failed(file, unavailable);
        }

        return Commit(items, builds, extractedAt, Array.Empty<(TakeoutFolderLocation, TakeoutMetadataRead)>());
      }

      var batchTakeoutFolders = new Dictionary<(string SourceFolderId, string FolderKey), (TakeoutFolderLocation Location, TakeoutMetadataRead Metadata)>();
      try
      {
        var exiftool = ReadWithExiftool(found, cancellationToken);
        var batchCatalogues = new Dictionary<string, IndexedCatalogueRead>(HostPaths.Comparer);
        foreach (var (item, file) in found.Where(entry => !executor.IsVideo(entry.File)))
        {
          cancellationToken.ThrowIfCancellationRequested();
          builds[item.ItemId] = exiftool.BatchFault is { } fault
                  ? new ItemBuild(file, null, new StageExecutionResult(
                          Success: false,
                          ErrorMessage: $"{adapters.ImageAdapter.AdapterName} batch failed: {fault.Message}",
                          ErrorStack: fault.StackTrace))
                  : Build(file, exiftool.Results[item.ItemId], null, catalogues, batchCatalogues, batchTakeoutFolders, cancellationToken);
        }

        foreach (var (item, file) in found.Where(entry => executor.IsVideo(entry.File)))
        {
          cancellationToken.ThrowIfCancellationRequested();
          var probe = adapters.VideoAdapter.Probe(file.DiscoveredFilePath, cancellationToken);
          builds[item.ItemId] = Build(file, exiftool.Results[item.ItemId], probe, catalogues, batchCatalogues, batchTakeoutFolders, cancellationToken);
        }
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        // Finished items keep their results; the engine releases the rest.
      }

      return Commit(items, builds, extractedAt, batchTakeoutFolders.Values.ToArray());
    }

    public void Dispose() => adapters.Dispose();

    /// <summary>
    /// Reads every file of the batch, images and videos, in one exiftool batch. A tool fault outside
    /// the adapter's own failure reporting becomes a failed result for every file, and the fault.
    /// </summary>
    private (IReadOnlyDictionary<string, MetadataToolInvocationResult> Results, Exception? BatchFault) ReadWithExiftool(
            List<(PipelineWorkItem Item, DiscoveredFileRow File)> found,
            CancellationToken cancellationToken)
    {
      var results = new Dictionary<string, MetadataToolInvocationResult>(StringComparer.Ordinal);
      if (found.Count == 0)
      {
        return (results, null);
      }

      cancellationToken.ThrowIfCancellationRequested();
      var adapterName = adapters.ImageAdapter.AdapterName;
      var tempDirectories = new List<string>();
      var pathsToExtract = new List<string>(found.Count);
      var pathToOriginal = new Dictionary<string, string>(StringComparer.Ordinal);
      try
      {
        foreach (var (item, file) in found)
        {
          if (NarArchive.IsNarExtension(file.FileFormat))
          {
            var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-nar-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            tempDirectories.Add(tempDir);
            var extractedStill = Path.Combine(tempDir, "primary.jpg");
            if (!NarArchive.TryExtractPrimaryStillToFile(file.DiscoveredFilePath, extractedStill, out var narError))
            {
              results[item.ItemId] = MetadataToolInvocationResult.Failure(
                      file.DiscoveredFilePath,
                      MetadataToolInvocationOutcome.MalformedOutput,
                      $"Could not open .nar archive: {narError}");
              continue;
            }

            pathsToExtract.Add(extractedStill);
            pathToOriginal[extractedStill] = file.DiscoveredFilePath;
          }
          else if (OraArchive.IsOraExtension(file.FileFormat))
          {
            var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-ora-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            tempDirectories.Add(tempDir);
            var extractedStill = Path.Combine(tempDir, "mergedimage.png");
            if (!OraArchive.TryExtractMergedPngToFile(file.DiscoveredFilePath, extractedStill, out _, out var oraError))
            {
              results[item.ItemId] = MetadataToolInvocationResult.Failure(
                      file.DiscoveredFilePath,
                      MetadataToolInvocationOutcome.MalformedOutput,
                      $"Could not open .ora archive: {oraError}");
              continue;
            }

            pathsToExtract.Add(extractedStill);
            pathToOriginal[extractedStill] = file.DiscoveredFilePath;
          }
          else if (EipArchive.IsEipExtension(file.FileFormat))
          {
            var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-eip-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            tempDirectories.Add(tempDir);
            if (!EipArchive.TryExtractPrimaryRawToDirectory(file.DiscoveredFilePath, tempDir, out var extractedRaw, out var innerFormat, out var eipError)
                || extractedRaw is null)
            {
              results[item.ItemId] = MetadataToolInvocationResult.Failure(
                      file.DiscoveredFilePath,
                      MetadataToolInvocationOutcome.MalformedOutput,
                      $"Could not open .eip archive: {eipError}");
              continue;
            }

            if (string.Equals(innerFormat, "ari", StringComparison.Ordinal))
            {
              results[item.ItemId] = BuildAriMetadataResult(file.DiscoveredFilePath, extractedRaw);
              continue;
            }

            pathsToExtract.Add(extractedRaw);
            pathToOriginal[extractedRaw] = file.DiscoveredFilePath;
          }
          else if (AriRawDecoder.IsAriExtension(file.FileFormat))
          {
            results[item.ItemId] = BuildAriMetadataResult(file.DiscoveredFilePath, file.DiscoveredFilePath);
          }
          else
          {
            pathsToExtract.Add(file.DiscoveredFilePath);
            pathToOriginal[file.DiscoveredFilePath] = file.DiscoveredFilePath;
          }
        }

        if (pathsToExtract.Count == 0)
        {
          return (results, null);
        }

        IReadOnlyList<MetadataToolInvocationResult> batch;
        try
        {
          batch = adapters.ImageAdapter.ExtractBatch(pathsToExtract, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          foreach (var (item, file) in found)
          {
            if (!results.ContainsKey(item.ItemId))
            {
              results[item.ItemId] = MetadataToolInvocationResult.Failure(
                      file.DiscoveredFilePath,
                      MetadataToolInvocationOutcome.ProcessCrashed,
                      $"{adapterName} batch failed: {ex.Message}");
            }
          }

          return (results, ex);
        }

        var resultsByPath = new Dictionary<string, MetadataToolInvocationResult>(StringComparer.Ordinal);
        foreach (var result in batch)
        {
          var originalPath = pathToOriginal.GetValueOrDefault(result.FilePath, result.FilePath);
          resultsByPath.TryAdd(originalPath, result with { FilePath = originalPath });
        }

        foreach (var (item, file) in found)
        {
          if (results.ContainsKey(item.ItemId))
          {
            continue;
          }

          results[item.ItemId] = resultsByPath.GetValueOrDefault(file.DiscoveredFilePath)
                  ?? MetadataToolInvocationResult.Failure(
                          file.DiscoveredFilePath,
                          MetadataToolInvocationOutcome.MalformedOutput,
                          $"{adapterName} returned no result for '{file.DiscoveredFilePath}'.");
        }

        return (results, null);
      }
      finally
      {
        foreach (var tempDir in tempDirectories)
        {
          try
          {
            Directory.Delete(tempDir, recursive: true);
          }
          catch (IOException)
          {
          }
          catch (UnauthorizedAccessException)
          {
          }
        }
      }
    }

    private static MetadataToolInvocationResult BuildAriMetadataResult(string originalFilePath, string ariSourcePath)
    {
      if (!AriRawDecoder.TryReadHeader(ariSourcePath, out var header, out var error) || header is null)
      {
        return MetadataToolInvocationResult.Failure(
                originalFilePath,
                MetadataToolInvocationOutcome.MalformedOutput,
                $"Could not read .ari header: {error}");
      }

      var payload = new Dictionary<string, object?>
      {
        ["SourceFile"] = originalFilePath,
        ["File:FileType"] = "ARI",
        ["File:FileTypeExtension"] = "ari",
        ["File:MIMEType"] = "image/x-arri-raw",
        ["File:ImageWidth"] = header.Width,
        ["File:ImageHeight"] = header.Height,
        ["File:BitsPerSample"] = 12,
        ["IFD0:Make"] = header.Make,
      };
      if (!string.IsNullOrWhiteSpace(header.Model))
      {
        payload["IFD0:Model"] = header.Model;
      }

      if (!string.IsNullOrWhiteSpace(header.Firmware))
      {
        payload["IFD0:Software"] = header.Firmware;
      }

      if (header.Iso is { } iso)
      {
        payload["ExifIFD:ISO"] = iso;
      }

      if (!string.IsNullOrWhiteSpace(header.CaptureDateTimeIso))
      {
        // ExifTool DateTimeOriginal format: YYYY:MM:DD HH:MM:SS
        var exifDate = header.CaptureDateTimeIso.Replace('T', ' ');
        if (exifDate.Length >= 10)
        {
          exifDate = $"{exifDate[..4]}:{exifDate[5..7]}:{exifDate[8..]}";
        }

        payload["ExifIFD:DateTimeOriginal"] = exifDate;
      }

      using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
      return MetadataToolInvocationResult.Success(originalFilePath, document.RootElement.Clone());
    }

    private string? DescribeUnavailability()
    {
      if (!availabilityProbed)
      {
        availabilityError = MetadataExtractionStageAvailability.DescribeUnavailability(adapters);
        if (availabilityError is null)
        {
          exiftoolVersion = adapters.ImageAdapter.ProbeAvailability().Version ?? UnknownToolVersion;
          ffprobeVersion = adapters.VideoAdapter.ProbeAvailability().Version ?? UnknownToolVersion;
        }

        availabilityProbed = true;
      }

      return availabilityError;
    }

    /// <summary>
    /// Builds, serializes and maps the evidence of one file. An image fails on an exiftool failure
    /// or an embedded exiftool error; a video fails only when ffprobe fails, and an exiftool failure
    /// becomes a note. A fault while reading sidecars or file attributes, or while mapping, fails
    /// only this item.
    /// </summary>
    private ItemBuild Build(
            DiscoveredFileRow discoveredFile,
            MetadataToolInvocationResult exiftool,
            MetadataToolInvocationResult? ffprobe,
            IReadOnlyList<CatalogueLocation> catalogues,
            Dictionary<string, IndexedCatalogueRead> batchCatalogues,
            Dictionary<(string SourceFolderId, string FolderKey), (TakeoutFolderLocation Location, TakeoutMetadataRead Metadata)> batchTakeoutFolders,
            CancellationToken cancellationToken)
    {
      var path = discoveredFile.DiscoveredFilePath;
      var notes = new List<EvidenceNote>();
      JsonElement? exiftoolOutput = null;
      if (ExiftoolError(exiftool, path) is { } exiftoolError)
      {
        if (ffprobe is null)
        {
          return Failed(discoveredFile, exiftoolError);
        }

        notes.Add(new EvidenceNote("tool_failed", "warning", exiftoolError, MetadataEvidenceBuilder.ExiftoolTool, "tool", MetadataEvidenceBuilder.ExiftoolTool, path));
      }
      else
      {
        exiftoolOutput = exiftool.Output;
        AddStdErrNote(notes, exiftool, MetadataEvidenceBuilder.ExiftoolTool, path);
      }

      JsonElement? ffprobeOutput = null;
      if (ffprobe is not null)
      {
        if (ffprobe.Outcome != MetadataToolInvocationOutcome.Success || ffprobe.Output is null)
        {
          return Failed(discoveredFile, ffprobe.ErrorMessage ?? $"{MetadataEvidenceBuilder.FfprobeTool} failed for '{path}'.");
        }

        ffprobeOutput = ffprobe.Output;
        AddStdErrNote(notes, ffprobe, MetadataEvidenceBuilder.FfprobeTool, path);
      }

      try
      {
        var capture = executor.sidecarExtractor.Capture(path, adapters.ImageAdapter, cancellationToken);
        if (capture.FatalError is not null)
        {
          return Failed(discoveredFile, capture.FatalError);
        }

        notes.AddRange(capture.Notes.Select(note => new EvidenceNote(
                note.WarningType, note.Severity, note.Message, note.Source, note.SourceCategory, note.ExtractedByAdapter, note.SourceFile)));
        var created = ReadCreatedTime(path, notes);
        var tools = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (exiftoolOutput is not null || capture.Sidecars.Any(sidecar => sidecar.Reader == MetadataEvidenceBuilder.ExiftoolTool))
        {
          tools[MetadataEvidenceBuilder.ExiftoolTool] = exiftoolVersion;
        }

        if (ffprobeOutput is not null)
        {
          tools[MetadataEvidenceBuilder.FfprobeTool] = ffprobeVersion;
        }

        var catalogueRecords = executor.ReadCatalogueRecords(discoveredFile, catalogues, batchCatalogues, notes, cancellationToken);
        CaptureTakeoutAlbumFolder(discoveredFile, batchTakeoutFolders, notes, cancellationToken);
        var document = MetadataEvidenceBuilder.Build(path, tools, exiftoolOutput, ffprobeOutput, capture.Sidecars, catalogueRecords, created, notes);
        var mapped = MetadataEvidenceMapper.Map(document, 0, discoveredFile);
        var documentJson = Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document));
        return new ItemBuild(discoveredFile, new ExtractedEvidence(
                documentJson,
                mapped.Candidates.Count,
                mapped.Warnings.Count,
                StageWarnings(mapped.Warnings),
                CountsOf(mapped),
                EmbeddedPersonNames.Of(documentJson),
                DerivationFacts.Of(documentJson),
                capture.Sidecars.FirstOrDefault(sidecar => sidecar.Candidate.SidecarType == OsxPhotosJson.SidecarType && sidecar.Payload is not null)?.Payload is { } apple
                    ? ApplePhotosRecords.Of(apple)
                    : null,
                FilePlaceNames.Of(documentJson),
                catalogueRecords.Count), null);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        return Failed(discoveredFile, $"Metadata sources for '{path}' could not be extracted: {ex.Message}");
      }
    }

    private static void CaptureTakeoutAlbumFolder(
            DiscoveredFileRow discoveredFile,
            Dictionary<(string SourceFolderId, string FolderKey), (TakeoutFolderLocation Location, TakeoutMetadataRead Metadata)> batchTakeoutFolders,
            List<EvidenceNote> notes,
            CancellationToken cancellationToken)
    {
      if (string.IsNullOrEmpty(discoveredFile.SourceFolderId))
      {
        return;
      }

      var rootName = discoveredFile.SourceFolderRootName.Length > 0
          ? discoveredFile.SourceFolderRootName
          : Path.GetFileName(Path.TrimEndingDirectorySeparator(discoveredFile.SourceFolderRoot));
      var location = GoogleTakeoutAlbums.Locate(
          discoveredFile.SourceFolderParents ?? Array.Empty<string>(),
          rootName,
          discoveredFile.RelativePath,
          discoveredFile.SourceFolderRoot,
          discoveredFile.SourceFolderId,
          discoveredFile.SourceFolderIgnoresCase);
      if (location is not { MetadataPath: { } metadataPath })
      {
        return;
      }

      var displayPath = $"Google Photos/{location.FolderName}/{GoogleTakeoutAlbums.MetadataFileName}";
      var key = (location.SourceFolderId, location.FolderKey);
      if (!batchTakeoutFolders.TryGetValue(key, out var captured))
      {
        captured = (location, GoogleTakeoutAlbums.ReadMetadataFile(metadataPath, cancellationToken, displayPath: displayPath));
        batchTakeoutFolders[key] = captured;
      }

      if (captured.Metadata.State is not (TakeoutMetadataState.Absent or TakeoutMetadataState.Valid)
          && captured.Metadata.Error is { } error)
      {
        notes.Add(new EvidenceNote(
            "takeout_album_metadata_invalid",
            "warning",
            error,
            "google_takeout_album_metadata",
            "sidecar",
            "takeout_album_metadata",
            displayPath));
      }
    }

    /// <summary>
    /// Writes the evidence of every extracted item in item order, then adds the batch's counters
    /// once. The delegate keeps no state between calls, so a writer that applies it again after a
    /// rollback writes the same rows and adds the same deltas.
    /// </summary>
    private StageBatchCommit Commit(
            IReadOnlyList<PipelineWorkItem> items,
            Dictionary<string, ItemBuild> builds,
            string extractedAt,
            IReadOnlyList<(TakeoutFolderLocation Location, TakeoutMetadataRead Metadata)> takeoutFolders)
    {
      var ordered = items
              .Where(item => builds.ContainsKey(item.ItemId))
              .Select(item => (item.ItemId, Build: builds[item.ItemId]))
              .ToArray();
      var deltas = ordered
              .Where(entry => entry.Build.Evidence is not null)
              .SelectMany(entry => entry.Build.Evidence!.Counts)
              .GroupBy(count => (count.Counter, count.Label))
              .Select(group => new SubtaskCount(group.Key.Counter, group.Key.Label, group.Sum(count => count.Total)))
              .OrderBy(count => count.Counter, StringComparer.Ordinal)
              .ThenBy(count => count.Label, StringComparer.Ordinal)
              .ToArray();
      return command =>
      {
        var results = new List<StageItemResult>(ordered.Length);
        foreach (var (itemId, build) in ordered)
        {
          if (build.Result is not null)
          {
            results.Add(new StageItemResult(itemId, build.Result));
            continue;
          }

          var file = build.DiscoveredFile!;
          if (RevisionChecks.Read(command, file.RevisionId) is null)
          {
            // Discarded while it was read: there is nothing to keep evidence for.
            results.Add(new StageItemResult(itemId, Unread(file, null)));
            continue;
          }

          if (build.Evidence!.CatalogueCount == 0 && SameJobEvidenceHasCatalogues(command, file.RevisionId, jobId, out var existingVersion))
          {
            // A same-job catch-up extraction already committed catalogue records for this revision;
            // do not overwrite them with an earlier in-flight extraction that ran before the catalogue committed.
            results.Add(new StageItemResult(itemId, Unread(file, existingVersion)));
            continue;
          }

          var evidenceVersion = MetadataEvidenceStore.Upsert(command, file.RevisionId, jobId, extractedAt, build.Evidence.DocumentJson);
          EmbeddedPersonNames.Replace(command, file.RevisionId, build.Evidence.Names);
          DerivationFacts.Replace(command, file.RevisionId, build.Evidence.DerivationFacts);
          ApplePhotosRecords.Replace(command, file.RevisionId, build.Evidence.Apple);
          FilePlaceNames.Replace(command, file.RevisionId, build.Evidence.Places);
          ApplePhotosDetails.Replace(command, file.RevisionId, build.Evidence.Apple?.Record);
          results.Add(new StageItemResult(itemId, new StageExecutionResult(
                  Success: true,
                  OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
                  {
                    [PipelineReferenceStages.RawMetadataRecordField.Value] = string.Create(CultureInfo.InvariantCulture, $"{file.RevisionId}@{evidenceVersion}"),
                    ["metadata_record_file_id"] = file.FileCopyId,
                    ["metadata_record_revision_id"] = file.RevisionId,
                    ["metadata_field_count"] = build.Evidence.FieldCount.ToString(CultureInfo.InvariantCulture),
                    ["metadata_warning_count"] = build.Evidence.WarningCount.ToString(CultureInfo.InvariantCulture),
                  },
                  Warnings: build.Evidence.Warnings)));
        }

        foreach (var (location, metadata) in takeoutFolders)
        {
          GoogleTakeoutAlbums.SaveFolderMetadata(command, location, metadata);
        }

        SubtaskCounts.Add(command, subtaskId, deltas);
        return results;
      };
    }
  }

  private static ItemBuild Failed(DiscoveredFileRow? discoveredFile, string message) =>
          new(discoveredFile, null, new StageExecutionResult(Success: false, ErrorMessage: message));

  /// <summary>
  /// The error that makes an exiftool result unusable, or null. exiftool reports unreadable files
  /// inside the JSON payload rather than through the stay-open exit channel, so an embedded error
  /// counts as a failure for production and fixture adapters alike.
  /// </summary>
  private static string? ExiftoolError(MetadataToolInvocationResult result, string path)
  {
    if (result.Outcome != MetadataToolInvocationOutcome.Success || result.Output is null)
    {
      return result.ErrorMessage ?? $"{MetadataEvidenceBuilder.ExiftoolTool} failed for '{path}'.";
    }

    return result.Output.Value.ValueKind == JsonValueKind.Object
            && ExiftoolKeys.TryGetPrimary(result.Output.Value, "ExifTool:Error", out var error)
            && error.ValueKind == JsonValueKind.String
            && error.GetString() is { Length: > 0 } text
            ? $"exiftool could not read '{path}': {text}"
            : null;
  }

  private static void AddStdErrNote(List<EvidenceNote> notes, MetadataToolInvocationResult result, string tool, string path)
  {
    if (!string.IsNullOrWhiteSpace(result.StdErr))
    {
      notes.Add(new EvidenceNote(
              "tool_stderr_output",
              "warning",
              $"{tool} reported diagnostics while reading '{path}': {result.StdErr}",
              tool,
              "tool",
              tool,
              path));
    }
  }

  /// <summary>
  /// The file's created time in UTC, or null when the platform does not report one: platforms
  /// without birth-time support report epoch-adjacent values, which contribute nothing useful.
  /// </summary>
  private static string? ReadCreatedTime(string path, List<EvidenceNote> notes)
  {
    try
    {
      var createdAt = File.GetCreationTimeUtc(path);
      return createdAt.Year >= 1980 ? createdAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : null;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException or ArgumentException)
    {
      notes.Add(new EvidenceNote(
              "filesystem_attribute_unreadable",
              "warning",
              $"Filesystem attributes for '{path}' could not be read: {ex.Message}",
              "filesystem:created",
              "filesystem",
              "filesystem",
              path));
      return null;
    }
  }

  /// <summary>
  /// One stage warning per warning type of the file. The messages are stable; the file names and
  /// values stay in the evidence and the metadata record.
  /// </summary>
  private static IReadOnlyList<StageExecutionWarning>? StageWarnings(IReadOnlyList<RawMetadataWarningWrite> warnings) =>
          warnings.Count == 0
                  ? null
                  : warnings
                          .Select(warning => warning.WarningType)
                          .Distinct(StringComparer.Ordinal)
                          .Select(warningType => new StageExecutionWarning(
                                  warningType,
                                  $"Metadata extraction recorded {warningType} warnings for a file."))
                          .ToArray();

  /// <summary>The counter deltas of one extracted file.</summary>
  private static IReadOnlyList<SubtaskCount> CountsOf(MappedEvidence mapped)
  {
    var counts = new List<SubtaskCount>();
    counts.AddRange(mapped.Candidates
            .GroupBy(candidate => candidate.SourceCategory, StringComparer.Ordinal)
            .Select(group => new SubtaskCount(ExtractionCounters.FieldCategory, group.Key, group.Count())));
    counts.Add(new SubtaskCount(ExtractionCounters.Warnings, string.Empty, mapped.Warnings.Count));
    counts.Add(new SubtaskCount(ExtractionCounters.TechnicalProfileFiles, string.Empty, mapped.TechnicalProfile.Count > 0 ? 1 : 0));
    counts.Add(new SubtaskCount(ExtractionCounters.TechnicalProperties, string.Empty, mapped.TechnicalProfile.Count));
    counts.AddRange(mapped.Sidecars
            .GroupBy(sidecar => sidecar.SidecarType, StringComparer.Ordinal)
            .Select(group => new SubtaskCount(ExtractionCounters.SidecarType, group.Key, group.Count())));
    return counts;
  }

  private IReadOnlyList<EvidenceCatalogueRecord> ReadCatalogueRecords(
      DiscoveredFileRow file,
      IReadOnlyList<CatalogueLocation> catalogues,
      Dictionary<string, IndexedCatalogueRead> batchCatalogues,
      List<EvidenceNote> notes,
      CancellationToken cancellationToken)
  {
    var records = new List<EvidenceCatalogueRecord>();
    string? enclosingKey = null;
    var rootFolderName = string.IsNullOrEmpty(file.SourceFolderRoot)
        ? null
        : CatalogueReaders.FolderName(file.SourceFolderRoot, string.Empty);

    if (CatalogueReaders.Enclosing(file.RelativePath, rootFolderName) is { } enclosing && !string.IsNullOrEmpty(file.SourceFolderRoot))
    {
      var (catalogueRelPath, reader) = enclosing;
      enclosingKey = $"{file.SourceFolderId}|{PathKeys.Key(catalogueRelPath, file.SourceFolderIgnoresCase)}";
      var absoluteCataloguePath = catalogueRelPath.Length == 0
          ? file.SourceFolderRoot
          : PathKeys.ToAbsolute(file.SourceFolderRoot, catalogueRelPath);
      var folderName = CatalogueReaders.FolderName(file.SourceFolderRoot, catalogueRelPath);
      var subPath = catalogueRelPath.Length == 0
          ? file.RelativePath
          : file.RelativePath[(catalogueRelPath.Length + 1)..];

      var read = catalogueCache.Read(reader, absoluteCataloguePath, cancellationToken, batchCatalogues);
      if (read.Problem is not null)
      {
        AddUnreadableCatalogueWarning(records, notes, folderName, reader.Kind, read.Problem);
      }
      else
      {
        foreach (var record in read.FindInside(subPath, file.SourceFolderIgnoresCase))
        {
          records.Add(new EvidenceCatalogueRecord(folderName, reader.Kind, "read", record.RecordId, record.Values));
        }
      }
    }

    foreach (var catalogue in catalogues)
    {
      var sameSourceFolder = string.Equals(catalogue.SourceFolderId, file.SourceFolderId, StringComparison.Ordinal);
      if (sameSourceFolder
          && enclosingKey is not null
          && string.Equals($"{catalogue.SourceFolderId}|{PathKeys.Key(catalogue.RelativePath, file.SourceFolderIgnoresCase)}", enclosingKey, StringComparison.Ordinal))
      {
        continue;
      }

      if (CatalogueReaders.ByKind(catalogue.Kind) is not { } reader)
      {
        continue;
      }

      var read = catalogueCache.Read(reader, catalogue.AbsolutePath, cancellationToken, batchCatalogues);
      if (read.Problem is not null)
      {
        AddUnreadableCatalogueWarning(records, notes, catalogue.FolderName, reader.Kind, read.Problem);
        continue;
      }

      foreach (var record in read.FindOutsideCandidates(file.RelativePath))
      {
        if (record.OutsidePath is not null
            && CatalogueReaders.MatchesOutsidePath(catalogue.RelativePath, record.OutsidePath, file.RelativePath, file.SourceFolderIgnoresCase, sameSourceFolder))
        {
          records.Add(new EvidenceCatalogueRecord(catalogue.FolderName, reader.Kind, "read", record.RecordId, record.Values));
        }
      }
    }

    return records;
  }

  private static void AddUnreadableCatalogueWarning(
      List<EvidenceCatalogueRecord> records,
      List<EvidenceNote> notes,
      string folderName,
      string kind,
      string problem)
  {
    records.Add(new EvidenceCatalogueRecord(folderName, kind, "warning", null, null));
    notes.Add(new EvidenceNote(
        "catalogue_unreadable",
        "warning",
        problem,
        kind,
        ApertureLibraryReader.SourceCategory,
        ApertureLibraryReader.AdapterName,
        folderName));
  }

  private static bool SameJobEvidenceHasCatalogues(Microsoft.Data.Sqlite.SqliteCommand command, string revisionId, string jobId, out int? evidenceVersion)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT evidence_version
        FROM file_evidence
        WHERE revision_id = $revisionId
          AND extraction_job_id = $jobId
          AND COALESCE(json_array_length(doc, '$.catalogues'), 0) > 0;
        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$jobId", jobId);
    var value = command.ExecuteScalar();
    command.Parameters.Clear();
    if (value is null || value == DBNull.Value)
    {
      evidenceVersion = null;
      return false;
    }

    evidenceVersion = Convert.ToInt32(value, CultureInfo.InvariantCulture);
    return true;
  }
}
