using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The only visual decode of a revision. It decodes the revision's still once and takes two views
/// of the same pixels: the tier view, in the resolved orientation, becomes the thumbnail tiers, and
/// the hash view, in the file's own orientation, becomes the revision's perceptual hash. For a
/// pending revision the write runs the picture checks, and for a new file copy
/// with a rename candidate the same-photo test against the missing file copy of the same name. A revision that already has the tiers the
/// job asks for is not decoded again. A read lease on the source keeps writers out while it is
/// decoded. A lane claims up to <see cref="ItemsPerBatch"/> items and decodes them one at a time;
/// each item's artifact rows and hash commit with its result.
/// </summary>
public sealed class GenerateThumbnailsStageExecutor : ItemStageExecutor
{
  public const string SourceChangedMessage = "Source changed during decode.";

  /// <summary>The most items a lane claims at once. The engine claims fewer while its writer keeps up.</summary>
  public const int ItemsPerBatch = 8;

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, int.MaxValue);

  private readonly string databasePath;
  private readonly string? explicitCacheRoot;
  private readonly IThumbnailArtifactEncoder encoder;
  private readonly IMediaDecodeAdapter mediaDecoder;
  private readonly ThumbnailRepository repository;
  private readonly PerceptualHashRepository perceptualHashes;
  private readonly ImportDiscoveryRepository discoveryRepository;
  private readonly MinnexItemService minnexItems;
  private readonly Func<DateTimeOffset> clock;

  private string ActiveCacheRoot => explicitCacheRoot ?? ThumbnailCacheRoot.Resolve(databasePath);

  // Lane counts and resource pressure are enforced by the engine, and decode
  // processes take tool slots at their spawn sites.
  public GenerateThumbnailsStageExecutor(
          string databasePath,
          string? cacheRoot = null,
          Func<DateTimeOffset>? utcNow = null,
          IThumbnailArtifactEncoder? encoder = null,
          Func<string, string, string>? artifactIdFactory = null,
          IMediaDecodeAdapter? mediaDecoder = null,
          MinnexItemService? minnexItemService = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    explicitCacheRoot = string.IsNullOrWhiteSpace(cacheRoot) ? null : cacheRoot;
    this.encoder = encoder ?? new ThumbnailArtifactFiles();
    this.mediaDecoder = mediaDecoder ?? MediaDecodeComposition.CreateProduction();
    repository = new ThumbnailRepository(databasePath, clock, artifactIdFactory, explicitCacheRoot, dynamicCacheRoot: explicitCacheRoot is null);
    perceptualHashes = new PerceptualHashRepository(clock);
    discoveryRepository = new ImportDiscoveryRepository(databasePath, clock);
    minnexItems = minnexItemService ?? new MinnexItemService(databasePath, clock);
  }

  public override StageId StageId => PipelineReferenceStages.GenerateThumbnailsStageId;

  /// <summary>Receives the minnex item of each rendered revision, and one merged into it, once the tiers committed.</summary>
  internal ILibraryChangeSink? LibraryChanges { get; init; }

  public override StageLaneProfile LaneProfile => Profile;

  /// <summary>
  /// Decodes, hashes and encodes the tier files on the lane thread, and moves them into place once
  /// the source proved unchanged. The artifact rows, the perceptual hash and the checks are written
  /// by the returned item write inside the engine write transaction.
  /// </summary>
  protected internal override ItemOutcome ExecuteItem(
          PipelineWorkItem item,
          StageLaneContext context,
          CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(item);
    ArgumentNullException.ThrowIfNull(context);
    ThumbnailGeneration generation;
    try
    {
      var settings = ThumbnailStageSettings.FromJobParams(context.JobParams);
      ThumbnailSourceContext? source;
      bool current;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        var file = discoveryRepository.LoadDiscoveredFiles(connection, context.JobId, new[] { item }).TryGetValue(item.ItemId, out var row) ? row : null;
        source = file is null ? null : ThumbnailRepository.FindSourceContext(connection, file.RevisionId, file);
        current = source is not null && ThumbnailRepository.HasCurrentTiers(connection, source.RevisionId, settings);
      }

      if (source is null)
      {
        return new ItemOutcome(Blocked(ThumbnailBlockedReasons.MissingRevision));
      }

      if (source.RevisionState is null or FileCopyRevisions.Damaged || (current && source.RevisionState != FileCopyRevisions.Pending && source.RenameCandidateFileCopyId is null))
      {
        // Nothing to decode: the revision was discarded or damaged, or its tiers and hash are
        // current. The outputs name the tiers the minnex item has.
        return new ItemOutcome(Unrendered(source, settings));
      }

      // A cancellation releases the item. Its staged tiers are removed and its committed tier
      // files stay until the item runs again.
      generation = ProcessRevision(source, settings, cancellationToken);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      return new ItemOutcome(Failed(ex.Message));
    }

    return generation.ToOutcome(this, context.SubtaskId);
  }

  private ThumbnailGeneration ProcessRevision(
          ThumbnailSourceContext source,
          ThumbnailStageSettings settings,
          CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (string.IsNullOrWhiteSpace(source.SourcePath))
    {
      return new ThumbnailGeneration(Blocked(ThumbnailBlockedReasons.MissingSourceFileContext));
    }

    SourceFileLease lease;
    try
    {
      lease = SourceFileLease.Acquire(source.SourcePath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
    {
      // The file is gone or another program holds it, for example a sync client writing it. The
      // stored hash and tiers stay; a failed read never removes them.
      return new ThumbnailGeneration(Blocked(ThumbnailBlockedReasons.SourceFileUnreadable));
    }

    // Tiers are encoded next to their final files under names of this render only, because another
    // job can render the same revision at the same time. They move into place only after a
    // successful encode, an unchanged source and no cancellation. A later failure of the item's
    // write, or a lost lease, can leave the new files under the old rows until the revision renders
    // again: the committed content_sha256 can lag the file, but never names bytes newer than the
    // file. The move stays in the lane: on the writer thread it would slow the import's bottleneck,
    // and a move that failed after the commit would leave a content_sha256 that names bytes the file
    // does not hold.
    var stagingToken = Guid.NewGuid().ToString("N")[..12];
    var activeCacheRoot = ActiveCacheRoot;
    var tierFiles = settings.EnabledTiers
            .Select(tier => new TierFile(tier, ThumbnailPaths.AbsoluteFile(activeCacheRoot, source.RevisionId, tier, settings.Format), stagingToken))
            .ToArray();
    using (lease)
    {
      try
      {
        ThumbnailGeneration generation;
        try
        {
          generation = mediaDecoder.Decode(
                  new MediaDecodeRequest(
                          source.SourcePath,
                          source.FileFormat ?? Path.GetExtension(source.SourcePath),
                          MediaDecodeSettings.FromThumbnail(settings),
                          source.RevisionId,
                          source.Width,
                          source.Height),
                  decoded => Render(source, settings, tierFiles, lease, decoded, cancellationToken),
                  cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          // A libvips operation stopped by cancellation surfaces as a decode error; it releases the item.
          cancellationToken.ThrowIfCancellationRequested();

          // A decode timeout, a missing tool or a resource failure keeps the stored hash, and never
          // damages a pending revision; only a still that cannot be decoded is undecodable.
          generation = new ThumbnailGeneration(Failed(ex.Message), Source: source, DecodeFailed: ProductionMediaDecodeAdapter.IsStillDecodeFailure(ex));
        }

        if (!lease.SourceMetadataStillMatches())
        {
          return new ThumbnailGeneration(Failed(SourceChangedMessage));
        }

        return generation.ArtifactSet is null ? generation : MoveTiersIntoPlace(generation, tierFiles, cancellationToken);
      }
      finally
      {
        DeleteStagedFiles(tierFiles);
      }
    }
  }

  private static ThumbnailGeneration MoveTiersIntoPlace(ThumbnailGeneration generation, IReadOnlyList<TierFile> tierFiles, CancellationToken cancellationToken)
  {
    if (tierFiles.FirstOrDefault(file => !File.Exists(file.StagedPath)) is { } missing)
    {
      return new ThumbnailGeneration(Failed($"The encoded {missing.Tier} tier is missing."));
    }

    // A cancellation up to here releases the item and keeps the committed tier files.
    cancellationToken.ThrowIfCancellationRequested();

    try
    {
      foreach (var file in tierFiles)
      {
        File.Move(file.StagedPath, file.FinalPath, overwrite: true);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      // The stored hash stays, as for any other encode failure.
      return new ThumbnailGeneration(Failed($"Could not move the thumbnail tiers into the cache: {ex.Message}"));
    }

    return generation;
  }

  /// <summary>Removes staged tier files that were not moved into place, and their partial writes.</summary>
  private static void DeleteStagedFiles(IReadOnlyList<TierFile> tierFiles)
  {
    foreach (var file in tierFiles)
    {
      try
      {
        ThumbnailArtifactFiles.DeleteFiles(new[] { file.StagedPath });
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
      {
      }
    }
  }

  private ThumbnailGeneration Render(
          ThumbnailSourceContext source,
          ThumbnailStageSettings settings,
          IReadOnlyList<TierFile> tierFiles,
          SourceFileLease lease,
          MediaDecodeResult decoded,
          CancellationToken cancellationToken)
  {
    if (!decoded.Success)
    {
      return new ThumbnailGeneration(Failed(decoded.Message ?? $"Decode failed: {source.FileFormat ?? "unknown"}"), Source: source, DecodeFailed: true);
    }

    var sourceWidth = decoded.Width ?? source.Width;
    var sourceHeight = decoded.Height ?? source.Height;
    if (sourceWidth is null or <= 0 || sourceHeight is null or <= 0)
    {
      // A still whose header cannot be read is a still decode failure, so a primary HEIC still or
      // embedded RAW preview is decoded again through its fallback.
      throw new PerceptualDecodeException($"Decode failed: {source.FileFormat ?? "unknown"} produced no usable dimensions.");
    }

    // Tiers follow the resolved orientation, and a still the decoder already turned upright is not
    // rotated a second time. The hash view always takes the still in its own orientation.
    var orientation = decoded.OrientationApplied ? null : source.Orientation;
    var (correctedWidth, correctedHeight) = ThumbnailGeometry.CorrectDimensions(sourceWidth.Value, sourceHeight.Value, orientation);
    var aspectRatio = ThumbnailGeometry.AspectRatio(correctedWidth, correctedHeight);
    var decodePath = ThumbnailDecodePaths.Format(decoded.DecodePath);
    var format = settings.Format;
    var warnings = new List<StageExecutionWarning>();
    if (!string.IsNullOrWhiteSpace(decoded.WarningType))
    {
      // The decoder message can name the source path, so it goes into the details.
      warnings.Add(new StageExecutionWarning(
              decoded.WarningType,
              $"Thumbnail decoding reported {decoded.WarningType}.",
              new { path = source.SourcePath, reason = decoded.Message }));
    }

    if (ThumbnailGeometry.IsSuspiciouslySmall(correctedWidth, correctedHeight))
    {
      warnings.Add(new StageExecutionWarning(
              "suspiciously_small_decoded_image",
              "Decoded image suspiciously small",
              new { path = source.SourcePath, width = correctedWidth, height = correctedHeight }));
    }

    var lineage = new ThumbnailSourceLineage(
            source.RevisionId,
            source.RelativePath,
            source.SourceSize ?? lease.SourceLength,
            Sha256: null);
    var stillPath = decoded.StillImagePath ?? source.SourcePath!;
    var requests = new List<ThumbnailEncodeRequest>(tierFiles.Count);
    var planned = new List<PlannedTier>(tierFiles.Count);
    foreach (var tierFile in tierFiles)
    {
      var tier = tierFile.Tier;
      var (width, height) = ThumbnailGeometry.Fit(correctedWidth, correctedHeight, ThumbnailTiers.MaxDimension(tier));
      var quality = settings.QualityFor(tier);
      planned.Add(new PlannedTier(tier, tierFile.FinalPath, width, height, quality));
      requests.Add(new ThumbnailEncodeRequest(
              tierFile.StagedPath,
              tier,
              width,
              height,
              quality,
              format,
              stillPath,
              orientation));
    }

    cancellationToken.ThrowIfCancellationRequested();
    var render = encoder.EncodeAll(requests, cancellationToken);
    var hash = PerceptualHash.Compute(render.HashPixels);
    var artifactSet = BuildArtifactSet(
            render.Files,
            requests,
            planned,
            lineage,
            decodePath,
            format,
            decoded.DurationMilliseconds,
            source.RevisionId,
            settings.EnabledTiers,
            aspectRatio);
    var hashWrite = new PerceptualHashWrite(
            source.RevisionId,
            hash.Dhash,
            hash.Phash,
            PerceptualHashVersions.For(decoded.DecodePath),
            decoded.DecodePath,
            decoded.ArtifactClass,
            lease.SourceLength,
            new DateTimeOffset(DateTime.SpecifyKind(lease.SourceLastWriteUtc, DateTimeKind.Utc)));
    return new ThumbnailGeneration(
            new StageExecutionResult(
                    Success: true,
                    OutputFields: OutputFields(source.RevisionId, format, aspectRatio, decodePath, hash.Dhash),
                    Warnings: warnings.Count == 0 ? null : warnings,
                    MinnexItemId: source.MinnexItemId),
            artifactSet,
            hashWrite,
            source,
            TurnPhashes: SamePhotoTest.QuarterTurnPhashes(render.HashPixels.PhashPixels));
  }

  private static IReadOnlyDictionary<string, string> OutputFields(string revisionId, string format, double aspectRatio, string decodePath, long dhash) =>
      new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [PipelineReferenceStages.ThumbnailPathField.Value] = ThumbnailPaths.Template(revisionId, format),
        [PipelineReferenceStages.AspectRatioField.Value] = aspectRatio.ToString(CultureInfo.InvariantCulture),
        [PipelineReferenceStages.DecodePathUsedField.Value] = decodePath,
        [PipelineReferenceStages.PerceptualHashField.Value] = FingerprintHashCodec.SignedIntegerToUInt64Hex(dhash),
      };

  /// <summary>
  /// The result of an item whose revision is not decoded. Its outputs name the stored tiers of the
  /// revision, or of the revision the minnex item shows when this one has none; without any tiers
  /// the item completes without them.
  /// </summary>
  private StageExecutionResult Unrendered(ThumbnailSourceContext source, ThumbnailStageSettings settings)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT artifact.revision_id, artifact.format, artifact.width, artifact.height, artifact.decode_path, hash.dhash
        FROM thumbnail_artifacts AS artifact
        LEFT JOIN perceptual_hashes AS hash ON hash.revision_id = artifact.revision_id
        WHERE artifact.size_tier = $tier
          AND artifact.revision_id IN ($revisionId, (SELECT shown_revision_id FROM minnex_items WHERE id = $minnexItemId))
        ORDER BY artifact.revision_id = $revisionId DESC
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$tier", settings.EnabledTiers.Contains(ThumbnailTiers.Large) ? ThumbnailTiers.Large : settings.EnabledTiers[0]);
    command.Parameters.AddWithValue("$revisionId", source.RevisionId);
    command.Parameters.AddWithValue("$minnexItemId", source.MinnexItemId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string>(StringComparer.Ordinal), MinnexItemId: source.MinnexItemId);
    }

    return new StageExecutionResult(
        Success: true,
        OutputFields: OutputFields(reader.GetString(0), reader.GetString(1), ThumbnailGeometry.AspectRatio(reader.GetInt32(2), reader.GetInt32(3)), reader.GetString(4), reader.IsDBNull(5) ? 0 : reader.GetInt64(5)),
        MinnexItemId: source.MinnexItemId);
  }

  /// <summary>The artifact rows of the encoded tiers, named by the final paths they move to.</summary>
  private static ThumbnailArtifactSet BuildArtifactSet(
          IReadOnlyList<ThumbnailEncodedFile> encodedFiles,
          IReadOnlyList<ThumbnailEncodeRequest> requests,
          IReadOnlyList<PlannedTier> planned,
          ThumbnailSourceLineage lineage,
          string decodePath,
          string format,
          long? decodeDurationMilliseconds,
          string revisionId,
          IReadOnlyList<string> enabledTiers,
          double aspectRatio)
  {
    var plannedByDestination = new Dictionary<string, PlannedTier>(StringComparer.Ordinal);
    for (var index = 0; index < requests.Count; index++)
    {
      plannedByDestination[requests[index].DestinationPath] = planned[index];
    }

    var artifacts = new List<ThumbnailArtifactWrite>(encodedFiles.Count);
    foreach (var encoded in encodedFiles)
    {
      if (!plannedByDestination.TryGetValue(encoded.FilePath, out var meta))
      {
        throw new PipelineSchedulerException(
                PipelineErrorCode.ValidationError,
                "thumbnail_encode_failure",
                $"Encoded thumbnail '{encoded.FilePath}' does not match a planned destination.");
      }

      artifacts.Add(new ThumbnailArtifactWrite(
              meta.Tier,
              meta.FinalPath,
              meta.Width,
              meta.Height,
              encoded.FileSizeBytes,
              format,
              ThumbnailTiers.DerivedThumbnailClass,
              decodePath,
              ThumbnailTiers.EncodePathFor(format),
              meta.Quality,
              ThumbnailPaths.SettingsJson(meta.Tier, meta.Quality, format, decodeDurationMilliseconds),
              lineage,
              encoded.ContentSha256));
    }

    return new ThumbnailArtifactSet(revisionId, artifacts, enabledTiers, aspectRatio);
  }

  private static StageExecutionResult Blocked(string reason) =>
          new(Success: false, BlockedReason: reason);

  private static StageExecutionResult Failed(string message) =>
          new(Success: false, ErrorMessage: message);

  /// <summary>
  /// The write of a pending revision's picture checks: the verdict against the active revision
  /// when the decode succeeded, or damage when it failed while the active revision decoded.
  /// </summary>
  private static RevisionCheckOutcome CheckPicture(SqliteCommand command, ThumbnailSourceContext source, IReadOnlyList<long>? turns, bool decodeFailed, string now)
  {
    var state = RevisionChecks.Read(command, source.RevisionId);
    if (state is not { State: FileCopyRevisions.Pending, ActiveRevisionId: { } activeRevisionId })
    {
      return RevisionCheckOutcome.Of(RevisionCheckResult.NotPending);
    }

    var connection = command.Connection!;
    var active = SamePhotoTest.ReadFacts(connection, activeRevisionId, command.Transaction);
    if (decodeFailed)
    {
      // Undecodable only when the active revision decoded; two undecodable versions compare by their facts.
      var verdict = active.Phash is not null
          ? SamePhotoVerdict.Undecodable
          : SamePhotoTest.Decide(null, SamePhotoTest.ReadFacts(connection, source.RevisionId, command.Transaction), active);
      return RevisionChecks.CheckPicture(command, source.RevisionId, verdict, now);
    }

    var facts = SamePhotoTest.ReadFacts(connection, source.RevisionId, command.Transaction);
    return RevisionChecks.CheckPicture(command, source.RevisionId, SamePhotoTest.Decide(turns, facts, active), now);
  }

  /// <summary>
  /// Rule 6b: a new file copy whose name a file copy that went missing in the same scan had joins
  /// that copy's minnex item when they are the same photo. The two stay separate file copies.
  /// </summary>
  private string? MergeRenameCandidate(SqliteCommand command, ThumbnailSourceContext source, IReadOnlyList<long>? turns, string now)
  {
    if (source.RenameCandidateFileCopyId is not { } missingCopyId)
    {
      return null;
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT minnex_item_id, active_revision_id, state FROM file_copies WHERE id = $id;";
    command.Parameters.AddWithValue("$id", missingCopyId);
    string? minnexItemId = null;
    string? revisionId = null;
    string? state = null;
    using (var reader = command.ExecuteReader())
    {
      if (reader.Read())
      {
        minnexItemId = reader.GetString(0);
        revisionId = reader.IsDBNull(1) ? null : reader.GetString(1);
        state = reader.GetString(2);
      }
    }

    command.Parameters.Clear();
    if (minnexItemId is null || revisionId is null || state != "missing")
    {
      return null;
    }

    var connection = command.Connection!;
    var verdict = SamePhotoTest.Decide(turns, SamePhotoTest.ReadFacts(connection, source.RevisionId, command.Transaction), SamePhotoTest.ReadFacts(connection, revisionId, command.Transaction));
    if (verdict != SamePhotoVerdict.SamePhoto)
    {
      return null;
    }

    minnexItems.Merge(command, minnexItemId, source.MinnexItemId, "rename_candidate", now);
    return minnexItemId;
  }

  private sealed record ThumbnailArtifactSet(
          string RevisionId,
          IReadOnlyList<ThumbnailArtifactWrite> Artifacts,
          IReadOnlyList<string> EnabledTiers,
          double AspectRatio);

  /// <summary>
  /// One enabled tier: its file in the cache and the staged file this render encodes it to first.
  /// The staging token names the render, so concurrent renders of a revision never share a staged file.
  /// </summary>
  private sealed record TierFile(string Tier, string FinalPath, string StagingToken)
  {
    public string StagedPath { get; } = $"{FinalPath}.{StagingToken}.staged";
  }

  private sealed record PlannedTier(string Tier, string FinalPath, int Width, int Height, int Quality);

  /// <summary>
  /// An item result and its writes: the artifact set, perceptual hash and checks of a rendered
  /// revision, or the damage check of a pending revision that did not decode.
  /// </summary>
  private sealed record ThumbnailGeneration(
          StageExecutionResult Result,
          ThumbnailArtifactSet? ArtifactSet = null,
          PerceptualHashWrite? HashWrite = null,
          ThumbnailSourceContext? Source = null,
          IReadOnlyList<long>? TurnPhashes = null,
          bool DecodeFailed = false)
  {
    /// <summary>
    /// The item outcome. Tier files the new artifact set no longer names, and those of a revision
    /// the checks superseded, are deleted only after the write committed.
    /// </summary>
    public ItemOutcome ToOutcome(GenerateThumbnailsStageExecutor stage, string subtaskId)
    {
      if (ArtifactSet is { } set && HashWrite is { } hash && Source is { } source)
      {
        var orphanedFiles = new List<string>();
        var changed = new List<string>();
        return new ItemOutcome(
                Result,
                command =>
                {
                  // A write that is retried in a new transaction starts from empty lists.
                  orphanedFiles.Clear();
                  changed.Clear();
                  if (RevisionChecks.Read(command, source.RevisionId) is null)
                  {
                    // Discarded while it was decoded; the tiers of this render are deleted after the commit.
                    orphanedFiles.AddRange(set.Artifacts.Select(artifact => artifact.FilePath));
                    return;
                  }

                  var now = SourceFolders.FormatTimestamp(stage.clock());
                  stage.repository.ReplaceArtifactSet(command, set.RevisionId, set.Artifacts, set.EnabledTiers, set.AspectRatio, orphanedFiles);
                  stage.perceptualHashes.Upsert(command, hash);
                  var check = CheckPicture(command, source, TurnPhashes, decodeFailed: false, now);
                  orphanedFiles.AddRange(check.ThumbnailFiles);
                  RevisionChecks.CountOutcome(command, subtaskId, check.Result);
                  changed.Add(source.MinnexItemId);
                  if (stage.MergeRenameCandidate(command, source, TurnPhashes, now) is { } merged)
                  {
                    changed.Add(merged);
                  }
                },
                () =>
                {
                  stage.repository.DeleteOrphanedFiles(orphanedFiles);
                  if (changed.Count > 0)
                  {
                    stage.LibraryChanges?.Publish(new LibraryChange(changed.ToArray(), LibraryChangeCause.Import));
                  }
                });
      }

      if (DecodeFailed && Source is { RevisionState: FileCopyRevisions.Pending } pending)
      {
        // A version that no longer decodes damages the pending revision; the item completes.
        return new ItemOutcome(
                new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string>(StringComparer.Ordinal), Warnings: new[] { new StageExecutionWarning("undecodable_revision", "A changed file no longer decodes; the earlier version stays in use.") }, MinnexItemId: pending.MinnexItemId),
                command => RevisionChecks.CountOutcome(
                    command,
                    subtaskId,
                    CheckPicture(command, pending, null, decodeFailed: true, SourceFolders.FormatTimestamp(stage.clock())).Result));
      }

      return new ItemOutcome(Result);
    }
  }
}

public sealed record ThumbnailStageSettings(
        IReadOnlyList<string> EnabledTiers,
        string Format,
        int SmallQuality,
        int MediumQuality,
        int LargeQuality,
        double VideoKeyframeTimeSeconds = MediaDecodeSettings.DefaultVideoKeyframeTimeSeconds,
        bool RawPreferEmbeddedPreview = true)
{
  public static ThumbnailStageSettings CreateDefault() =>
          new(ThumbnailTiers.DefaultEnabled, ThumbnailTiers.JpegFormat, 82, 85, 88);

  public int QualityFor(string sizeTier) => sizeTier switch
  {
    ThumbnailTiers.Small => SmallQuality,
    ThumbnailTiers.Medium => MediumQuality,
    ThumbnailTiers.Large => LargeQuality,
    _ => ThumbnailTiers.DefaultQuality(sizeTier),
  };

  public static ThumbnailStageSettings FromJobParams(JsonElement jobParams)
  {
    var defaults = CreateDefault();
    if (jobParams.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or not JsonValueKind.Object
            || !jobParams.TryGetProperty("thumbnail", out var thumbnail)
            || thumbnail.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return defaults;
    }

    if (thumbnail.ValueKind != JsonValueKind.Object)
    {
      throw new ArgumentException("thumbnail job parameters must be an object.", nameof(jobParams));
    }

    var format = ReadString(thumbnail, "format", defaults.Format);
    if (format is not ThumbnailTiers.JpegFormat and not ThumbnailTiers.WebpFormat)
    {
      throw new ArgumentException("thumbnail.format must be jpeg or webp.", nameof(jobParams));
    }

    return new ThumbnailStageSettings(
            ReadEnabledTiers(thumbnail, defaults.EnabledTiers),
            format,
            ReadQuality(thumbnail, "small", defaults.SmallQuality),
            ReadQuality(thumbnail, "medium", defaults.MediumQuality),
            ReadQuality(thumbnail, "large", defaults.LargeQuality),
            ReadDouble(thumbnail, "videoKeyframeTimeSeconds", defaults.VideoKeyframeTimeSeconds),
            ReadBoolean(thumbnail, "rawPreferEmbeddedPreview", defaults.RawPreferEmbeddedPreview));
  }

  private static IReadOnlyList<string> ReadEnabledTiers(JsonElement thumbnail, IReadOnlyList<string> fallback)
  {
    if (!thumbnail.TryGetProperty("enabledSizes", out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return fallback;
    }

    if (value.ValueKind != JsonValueKind.Array)
    {
      throw new ArgumentException("thumbnail.enabledSizes must be an array.", nameof(thumbnail));
    }

    var tiers = value.EnumerateArray()
            .Select(item => item.GetString())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    if (tiers.Length == 0)
    {
      throw new ArgumentException("thumbnail.enabledSizes must include at least one size tier.", nameof(thumbnail));
    }

    foreach (var tier in tiers)
    {
      _ = ThumbnailTiers.MaxDimension(tier);
    }

    return tiers;
  }

  private static int ReadQuality(JsonElement thumbnail, string sizeTier, int fallback)
  {
    if (!thumbnail.TryGetProperty("quality", out var quality) || quality.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return fallback;
    }

    if (quality.ValueKind != JsonValueKind.Object)
    {
      throw new ArgumentException("thumbnail.quality must be an object.", nameof(thumbnail));
    }

    if (!quality.TryGetProperty(sizeTier, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return fallback;
    }

    if (!value.TryGetInt32(out var parsed) || parsed is < 1 or > 100)
    {
      throw new ArgumentException($"thumbnail.quality.{sizeTier} must be an integer between 1 and 100.", nameof(thumbnail));
    }

    return parsed;
  }

  private static string ReadString(JsonElement thumbnail, string name, string fallback)
  {
    if (!thumbnail.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return fallback;
    }

    if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
    {
      throw new ArgumentException($"thumbnail.{name} must be a non-empty string.", nameof(thumbnail));
    }

    return value.GetString()!.Trim().ToLowerInvariant();
  }

  private static double ReadDouble(JsonElement thumbnail, string name, double fallback)
  {
    if (!thumbnail.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return fallback;
    }

    if (!value.TryGetDouble(out var parsed)
            || !double.IsFinite(parsed)
            || parsed < 0
            || parsed > MediaDecodeSettings.MaximumVideoKeyframeTimeSeconds)
    {
      throw new ArgumentException($"thumbnail.{name} must be a finite number between 0 and 3600.", nameof(thumbnail));
    }

    return parsed;
  }

  private static bool ReadBoolean(JsonElement thumbnail, string name, bool fallback)
  {
    if (!thumbnail.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return fallback;
    }

    if (value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
    {
      throw new ArgumentException($"thumbnail.{name} must be a boolean.", nameof(thumbnail));
    }

    return value.GetBoolean();
  }
}
