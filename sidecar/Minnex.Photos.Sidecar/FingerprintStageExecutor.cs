using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Fingerprints revisions by their exact bytes: SHA-256 and xxHash64, counting the zero bytes at
/// the end while hashing. The stage reads the source path while a read lease keeps writers out, and
/// the item fails when the source size or modification time changed while it was read. A revision
/// that already has a fingerprint is not read again. For a pending revision the write runs the byte
/// checks. A failed read never deletes a stored fingerprint. It decodes nothing;
/// the perceptual hash comes from the thumbnail stage's decode. A lane claims up to
/// <see cref="FilesPerBatch"/> files, reads them one at a time and commits them together.
/// </summary>
public sealed class FingerprintStageExecutor : ItemStageExecutor
{
  /// <summary>The most files a lane claims at once. The engine claims fewer while its writer keeps up.</summary>
  public const int FilesPerBatch = 16;

  private static readonly StageLaneProfile Profile = new(FilesPerBatch, int.MaxValue);

  private readonly ContentHashOptions defaultOptions;
  private readonly IContentReadStreamFactory streamFactory;
  private readonly ImportDiscoveryRepository discoveryRepository;
  private readonly FingerprintRepository fingerprintRepository;
  private readonly Func<DateTimeOffset> clock;

  public FingerprintStageExecutor(
          string databasePath,
          ContentHashOptions? options = null,
          IContentReadStreamFactory? streamFactory = null,
          Func<DateTimeOffset>? utcNow = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    defaultOptions = (options ?? new ContentHashOptions()).Validate();
    this.streamFactory = streamFactory ?? new FileContentReadStreamFactory();
    discoveryRepository = new ImportDiscoveryRepository(databasePath, clock);
    fingerprintRepository = new FingerprintRepository(databasePath, clock);
  }

  public override StageId StageId => PipelineReferenceStages.FingerprintStageId;

  public override StageLaneProfile LaneProfile => Profile;

  protected internal override ItemOutcome ExecuteItem(
          PipelineWorkItem item,
          StageLaneContext context,
          CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(item);
    ArgumentNullException.ThrowIfNull(context);
    var settings = ResolveSettings(context.JobParams);
    DiscoveredFileRow? discoveredFile;
    FingerprintRow? stored = null;
    using (var connection = PipelineSqlite.OpenRead(context.DatabasePath))
    {
      discoveredFile = discoveryRepository.LoadDiscoveredFiles(connection, context.JobId, new[] { item }).TryGetValue(item.ItemId, out var row) ? row : null;
      if (discoveredFile is not null)
      {
        stored = FingerprintRepository.Find(connection, discoveredFile.RevisionId);
      }
    }

    if (discoveredFile is null)
    {
      return Failed($"No discovered file was found for fingerprint item '{item.ItemId}'.");
    }

    // A revision that has its fingerprint is not read again: a pending one got it in the write that
    // ran its byte checks. A discarded or damaged revision is left as it is.
    if (discoveredFile.RevisionState is null or FileCopyRevisions.Damaged || stored is not null)
    {
      return new ItemOutcome(new StageExecutionResult(Success: true, OutputFields: stored is null ? UnreadFields(discoveredFile) : OutputFields(stored.ContentHashHex, stored.FastHash, stored.HashStatus)));
    }

    if (discoveredFile.DiscoveredFilePath.Length == 0)
    {
      return Failed("The source folder of this file is not connected on this computer.");
    }

    SourceFileLease? sourceLease = null;
    try
    {
      if (File.Exists(discoveredFile.DiscoveredFilePath)
              || streamFactory is FileContentReadStreamFactory)
      {
        sourceLease = SourceFileLease.Acquire(discoveredFile.DiscoveredFilePath);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
    {
      // The file is busy or gone; its stored fingerprint stays.
      return Failed($"Could not protect '{discoveredFile.DiscoveredFilePath}' from changes during fingerprinting: {ex.Message}");
    }

    using (sourceLease)
    {
      return ComputeLeasedFile(discoveredFile, settings, sourceLease, context, cancellationToken);
    }
  }

  private ItemOutcome ComputeLeasedFile(
          DiscoveredFileRow discoveredFile,
          FingerprintStageSettings settings,
          SourceFileLease? sourceLease,
          StageLaneContext context,
          CancellationToken cancellationToken)
  {
    var worker = new ContentHashWorker(settings.ToContentHashOptions(), streamFactory);
    var hashStarted = Stopwatch.GetTimestamp();
    var result = worker.Compute(discoveredFile.DiscoveredFilePath, cancellationToken);
    context.ReportIoSample(result.BytesHashed, Stopwatch.GetElapsedTime(hashStarted));
    if (result.Cancelled)
    {
      cancellationToken.ThrowIfCancellationRequested();
    }

    if (result.Outcome == ContentHashOutcome.Failed)
    {
      return Failed(result.Message ?? "Fingerprinting failed.");
    }

    if (result.Outcome == ContentHashOutcome.Partial && discoveredFile.RevisionState == FileCopyRevisions.Pending)
    {
      // An access error or a network interruption part-way is busy, not damage: the pending
      // revision keeps waiting for a whole read, and nothing is written.
      return Failed($"Reading '{discoveredFile.DiscoveredFilePath}' stopped part-way; the changed file is read again later: {result.Message}");
    }

    if (sourceLease?.SourceMetadataStillMatches() == false)
    {
      return Failed($"'{discoveredFile.DiscoveredFilePath}' changed during fingerprinting.");
    }

    return Completed(discoveredFile, result, context.SubtaskId);
  }

  private ItemOutcome Completed(DiscoveredFileRow discoveredFile, ContentHashResult result, string subtaskId)
  {
    var hashStatus = result.Outcome == ContentHashOutcome.Partial
            ? FingerprintHashStatus.Partial
            : FingerprintHashStatus.Complete;
    var write = new FingerprintWrite(
            result.ContentHash!,
            result.ContentHashHex!,
            result.FastHash!.Value,
            hashStatus,
            result.BytesHashed,
            result.TrailingZeroBytes);
    var warning = CreateWarning(discoveredFile, result);
    var removedFiles = new List<string>();
    return new ItemOutcome(
            new StageExecutionResult(
                    Success: true,
                    OutputFields: OutputFields(result.ContentHashHex!, result.FastHash.Value, hashStatus),
                    Warnings: warning is null ? null : new[] { warning }),
            command =>
            {
              // A write that is retried in a new transaction starts from an empty list.
              removedFiles.Clear();
              var state = RevisionChecks.Read(command, discoveredFile.RevisionId);
              if (state is null)
              {
                // Discarded while it was read.
                return;
              }

              fingerprintRepository.ReplaceFingerprints(command, new[] { (discoveredFile.RevisionId, write) });
              if (state.State == FileCopyRevisions.Pending)
              {
                var check = RevisionChecks.CheckBytes(
                    command,
                    discoveredFile.RevisionId,
                    discoveredFile.FileFormat,
                    result.BytesHashed,
                    result.BytesHashed < discoveredFile.FileSize,
                    result.TrailingZeroBytes,
                    result.ContentHashHex!,
                    SourceFolders.FormatTimestamp(clock()));
                removedFiles.AddRange(check.ThumbnailFiles);
                RevisionChecks.CountOutcome(command, subtaskId, check.Result);
              }
            },
            () => ThumbnailArtifactFiles.DeleteFiles(removedFiles));
  }

  private static IReadOnlyDictionary<string, string> OutputFields(string contentHashHex, long fastHash, FingerprintHashStatus hashStatus) =>
      new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [PipelineReferenceStages.ContentHashField.Value] = contentHashHex,
        [PipelineReferenceStages.FastHashField.Value] = fastHash.ToString(CultureInfo.InvariantCulture),
        [PipelineReferenceStages.HashStatusField.Value] = FingerprintStorageValues.FormatHashStatus(hashStatus),
      };

  /// <summary>The outputs of a revision that was discarded or damaged before it had a fingerprint: it names the revision.</summary>
  private static IReadOnlyDictionary<string, string> UnreadFields(DiscoveredFileRow file) =>
      new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [PipelineReferenceStages.ContentHashField.Value] = string.Empty,
        [PipelineReferenceStages.FastHashField.Value] = string.Empty,
        [PipelineReferenceStages.HashStatusField.Value] = file.RevisionState ?? "discarded",
      };

  private static ItemOutcome Failed(string message) =>
          new(new StageExecutionResult(Success: false, ErrorMessage: message));

  /// <summary>
  /// The item's warning, if any. Messages are stable so the engine can aggregate them per type and
  /// message; they carry no path or byte count.
  /// </summary>
  private static StageExecutionWarning? CreateWarning(DiscoveredFileRow discoveredFile, ContentHashResult result)
  {
    if (result.Outcome == ContentHashOutcome.Partial)
    {
      return new StageExecutionWarning("partial_hash", "Content hashing stopped before the end of the file; the readable prefix was hashed.");
    }

    return result.BytesHashed != discoveredFile.FileSize
            ? new StageExecutionWarning("file_size_changed", "File size changed since discovery.")
            : null;
  }

  private FingerprintStageSettings ResolveSettings(JsonElement jobParams)
  {
    var settings = FingerprintStageSettings.FromJobParams(jobParams);
    if (jobParams.ValueKind != JsonValueKind.Object
            || !jobParams.TryGetProperty("fingerprint", out var fingerprint)
            || fingerprint.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || !fingerprint.TryGetProperty("chunkSize", out _))
    {
      return settings with { ChunkSize = defaultOptions.ChunkSize };
    }

    return settings;
  }
}
