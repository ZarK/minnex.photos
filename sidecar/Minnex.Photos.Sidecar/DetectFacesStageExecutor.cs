using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// detect_faces: finds the faces of each minnex item on the large tier of the revision it shows and
/// embeds them on the model lane. Every face keeps a permanent id: a face that overlaps a face the
/// minnex item had before, on any of its files (<see cref="FaceIdentity"/>: above 0.25, the same face
/// at 0.5 or more first, an answered face before another and a face still found before a lost one,
/// each once), takes that face's id, so the
/// user's answers stay with the face shown. The ids are given as the detection is written, from the
/// faces and answers the minnex item has then, so an answer that moved while the picture was read
/// stays with its face. A detected face that the new detection does
/// not find again stays, as lost, while intent names it, and goes otherwise; a face the user drew
/// stays unless a detected face takes its place. The pixel thresholds are those of 1,280 px
/// pictures scaled to the tier (<see cref="FacePixelScale"/>). A minnex item whose shown revision
/// was detected with the current models is not read again. A minnex item assessed before its faces
/// were known is assessed again with them, since its person signal changed. The faces that are the
/// heads of the minnex item's cats and dogs are taken out by detect_pets (<see cref="AnimalHeads"/>),
/// which runs after this stage in a job and is asked for again when faces are found after the animals.
/// </summary>
public sealed class DetectFacesStageExecutor : IBatchStageExecutor
{
  public const int ItemsPerBatch = 16;

  /// <summary>
  /// Items of a batch that run at once. Each decodes and tiles its picture on its own thread and
  /// then waits on the model lane, so the lane always has the next picture's tiles ready.
  /// </summary>
  public const int ItemsInFlight = 4;
  public const string MissingMinnexItemReason = "Missing minnex item";
  public const string MissingTierReason = "Missing thumbnail tier";
  public const string ModelsNotInstalledReason = "Face models are not installed";
  public const string ModelsFailedReason = "Face models do not match their pinned files";
  public const string UnreadablePictureWarning = "face_picture_unreadable";

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, 8);

  private readonly string databasePath;
  private readonly ModelRuntime runtime;
  private readonly Func<DateTimeOffset> utcNow;

  public DetectFacesStageExecutor(string databasePath, ModelRuntime runtime, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(runtime);
    this.databasePath = databasePath;
    this.runtime = runtime;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public StageId StageId => FaceStageContracts.DetectFacesStageId;

  public StageLaneProfile LaneProfile => Profile;

  /// <summary>The sensitive assessment, derived again for an assessed minnex item whose face state changed; none leaves it.</summary>
  internal SensitivityDerivation? Sensitivity { get; init; }

  /// <summary>Tells the library what an assessment derived again changed.</summary>
  internal AiChangePublisher? Changes { get; init; }

  /// <summary>Optional multi-Node compute pool; null or inactive keeps execution 100% local in-process.</summary>
  internal INodeComputePool? ComputePool { get; init; }

  /// <summary>Optional live AI execution policy enforcing Scope 1 library pause and Scope 2 local worker toggle.</summary>
  internal IAiExecutionPolicy? AiPolicy { get; init; }

  /// <summary>Whether the face models are installed, so face detection runs for the library; a damaged file counts as not installed.</summary>
  public static bool IsInstalled(ModelRuntime runtime)
  {
    ArgumentNullException.ThrowIfNull(runtime);
    return new[] { DetectorModelId, EmbeddingModelId }.All(model =>
        runtime.Registry.Status(model).State is ModelInstallState.Installed or ModelInstallState.Verifying or ModelInstallState.Ready);
  }

  /// <summary>The model ids a current detection was made with.</summary>
  public static string DetectorModelId => ModelCatalog.YunetFaceDetectorId;

  public static string EmbeddingModelId => ModelCatalog.AuraFaceId;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var priority = ModelWorkPriority.Background(context.StageId.Value, context.Priority ?? FaceStageContracts.CreateDetectFacesContract().DefaultPriority);
    var cause = CopyStageSupport.ChangeCauseOf(databasePath, context.JobId);
    var opening = new object();
    FaceLaneAnalyzer? analyzer = null;
    string? unavailable = null;
    var localLane = new ItemLane(
        (item, cancellationToken) =>
        {
          lock (opening)
          {
            if (analyzer is null && unavailable is null)
            {
              try
              {
                analyzer = FaceLaneAnalyzer.Open(runtime, priority, cancellationToken);
              }
              catch (ModelUnavailableException ex)
              {
                unavailable = ex.State == ModelInstallState.NotInstalled ? ModelsNotInstalledReason : ModelsFailedReason;
              }
            }
          }

          return Detect(item, analyzer, unavailable, cause, cancellationToken);
        },
        ItemsInFlight);

    if (ComputePool is null && AiPolicy is null)
    {
      return localLane;
    }

    return new AiBatchLane((items, cancellationToken) => ExecuteWithPool(items, localLane, cause, cancellationToken));
  }

  private StageBatchCommit ExecuteWithPool(
      IReadOnlyList<PipelineWorkItem> items,
      ItemLane localLane,
      LibraryChangeCause cause,
      CancellationToken cancellationToken)
  {
    if (AiPolicy?.IsLibraryAiPaused == true)
    {
      var pausedReason = AiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.";
      return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked(pausedReason))).ToList());
    }

    var pool = ComputePool;
    if (pool is null || !pool.IsRemotePoolActive(cancellationToken))
    {
      if (AiPolicy?.IsLocalWorkerEnabled == false)
      {
        return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked("This computer is turned off for AI jobs."))).ToList());
      }

      return localLane.ExecuteBatch(items, cancellationToken);
    }

    var results = new List<StageItemResult>(items.Count);
    var writes = new List<DetectionWrite>();
    var pending = new List<(PipelineWorkItem Item, ItemPlan Plan, FacePicture Picture, double Scale, byte[] LargeBytes, byte[] MediumBytes)>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var duplicates = new List<(PipelineWorkItem Item, string MinnexItemId)>();

    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      foreach (var item in items)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(item.MinnexItemId))
        {
          results.Add(new StageItemResult(item.ItemId, Blocked(MissingMinnexItemReason)));
          continue;
        }

        var plan = ReadPlan(connection, item.MinnexItemId);
        if (plan is null)
        {
          results.Add(new StageItemResult(item.ItemId, Blocked(MissingMinnexItemReason)));
          continue;
        }

        if (plan.Detection is { } detection && IsCurrent(detection, plan.RevisionId))
        {
          results.Add(new StageItemResult(item.ItemId, Completed(plan.MinnexItemId, detection.FaceCount)));
          continue;
        }

        if (plan.TierPath is null || plan.RevisionId is null)
        {
          results.Add(new StageItemResult(item.ItemId, Blocked(MissingTierReason)));
          continue;
        }

        if (!seen.Add(plan.MinnexItemId))
        {
          duplicates.Add((item, plan.MinnexItemId));
          continue;
        }

        try
        {
          var largeBytes = NodeComputePool.ReadThumbnailBytes(plan.TierPath);
          var mediumTier = ShownTiers.Find(connection, plan.MinnexItemId, ThumbnailTiers.Medium);
          var mediumBytes = mediumTier?.TierPath is { } mp && File.Exists(mp)
              ? NodeComputePool.ReadThumbnailBytes(mp)
              : largeBytes;
          var picture = PhotoPixels.Face(plan.TierPath, cancellationToken);
          var scale = FacePixelScale.For(picture.LongEdge, plan.OriginalLongEdge, ThumbnailTiers.MaxDimension(ThumbnailTiers.Large));
          pending.Add((item, plan, picture, scale, largeBytes, mediumBytes));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          var failed = new DetectionWrite(plan, "failed", Array.Empty<DetectedFace>(), null, ex.Message, DetectorModelId, EmbeddingModelId, Now());
          writes.Add(failed);
          results.Add(new StageItemResult(
              item.ItemId,
              Completed(plan.MinnexItemId, 0) with
              {
                Warnings = new[] { new StageExecutionWarning(UnreadablePictureWarning, "The picture of a minnex item could not be read for face detection.", new { minnexItemId = plan.MinnexItemId, error = ex.Message }) },
              }));
        }
      }
    }

    if (pending.Count == 0)
    {
      return CommitPoolWrites(writes, results, cause);
    }

    var poolItems = pending.Select(entry => new PoolAnalyzeItem(entry.Plan.MinnexItemId, entry.MediumBytes, entry.LargeBytes)).ToArray();
    PoolDispatchOutcome outcome;
    try
    {
      outcome = pool.TryAnalyzeBatch(poolItems, new[] { "faces" }, "background", cancellationToken);
    }
    catch (ModelPinMismatchException ex)
    {
      foreach (var entry in pending)
      {
        results.Add(new StageItemResult(entry.Item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: ex.Message)));
      }

      foreach (var (item, _) in duplicates)
      {
        results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: ex.Message)));
      }

      return CommitPoolWrites(writes, results, cause);
    }

    if (outcome.Paused || AiPolicy?.IsLibraryAiPaused == true)
    {
      var pausedReason = outcome.FallbackReason ?? AiPolicy?.LibraryAiPauseReason ?? "AI jobs are paused for this library.";
      return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked(pausedReason))).ToList());
    }

    if (outcome.LocalWorkerDisabled || outcome.FallbackToLocal || outcome.Batch is null)
    {
      if (outcome.LocalWorkerDisabled || AiPolicy?.IsLocalWorkerEnabled == false)
      {
        return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked("This computer is turned off for AI jobs."))).ToList());
      }

      return localLane.ExecuteBatch(items, cancellationToken);
    }

    var byId = outcome.Batch.Results.ToDictionary(r => r.Id, StringComparer.Ordinal);
    var countByItem = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var entry in pending)
    {
      if (!byId.TryGetValue(entry.Plan.MinnexItemId, out var res)
          || PoolOutputParser.ReadFaces(res.Outputs, entry.Picture, entry.Scale) is not { } faces)
      {
        if (AiPolicy?.IsLocalWorkerEnabled == false)
        {
          return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked("This computer is turned off for AI jobs."))).ToList());
        }

        return localLane.ExecuteBatch(items, cancellationToken);
      }

      var pictureFaces = new FacePictureFaces(entry.Picture.Width, entry.Picture.Height, entry.Scale, DetectorModelId, EmbeddingModelId, faces);
      writes.Add(new DetectionWrite(
          entry.Plan,
          faces.Count == 0 ? "no_faces" : "detected",
          faces,
          pictureFaces,
          null,
          DetectorModelId,
          EmbeddingModelId,
          Now()));
      countByItem[entry.Plan.MinnexItemId] = faces.Count;
      results.Add(new StageItemResult(entry.Item.ItemId, Completed(entry.Plan.MinnexItemId, faces.Count)));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      results.Add(new StageItemResult(item.ItemId, Completed(minnexItemId, countByItem.GetValueOrDefault(minnexItemId))));
    }

    return CommitPoolWrites(writes, results, cause);
  }

  private StageBatchCommit CommitPoolWrites(List<DetectionWrite> writes, List<StageItemResult> results, LibraryChangeCause cause)
  {
    return command =>
    {
      var derivedAll = new List<SensitivityChanges>();
      foreach (var write in writes)
      {
        if (Write(command, write) && Sensitivity is { } sensitivity && AssessedWithOtherFaces(command, write))
        {
          var derived = sensitivity.Derive(command, new[] { write.Plan.MinnexItemId });
          if (derived.Any)
          {
            derivedAll.Add(derived);
          }
        }
      }

      Action? afterCommit = derivedAll.Count > 0
          ? () =>
          {
            foreach (var derived in derivedAll)
            {
              (Changes ?? AiChangePublisher.None).Publish(derived, cause);
            }
          }
          : null;
      return AiResults.WithAfterCommit(results, afterCommit);
    };
  }

  private ItemOutcome Detect(PipelineWorkItem item, FaceLaneAnalyzer? analyzer, string? unavailable, LibraryChangeCause cause, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(item.MinnexItemId))
    {
      return new ItemOutcome(Blocked(MissingMinnexItemReason));
    }

    ItemPlan? plan;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      plan = ReadPlan(connection, item.MinnexItemId);
    }

    if (plan is null)
    {
      return new ItemOutcome(Blocked(MissingMinnexItemReason));
    }

    if (plan.Detection is { } detection && IsCurrent(detection, plan.RevisionId))
    {
      return new ItemOutcome(Completed(plan.MinnexItemId, detection.FaceCount));
    }

    if (plan.TierPath is null || plan.RevisionId is null)
    {
      return new ItemOutcome(Blocked(MissingTierReason));
    }

    if (analyzer is null)
    {
      return new ItemOutcome(Blocked(unavailable ?? ModelsNotInstalledReason));
    }

    FacePicture picture;
    try
    {
      picture = PhotoPixels.Face(plan.TierPath, cancellationToken);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      // A picture that cannot be read has no faces; the job shows it as a warning.
      var failed = new DetectionWrite(plan, "failed", Array.Empty<DetectedFace>(), null, ex.Message, analyzer.DetectorModel, analyzer.EmbeddingModel, Now());
      return Outcome(
          Completed(plan.MinnexItemId, 0) with
          {
            Warnings = new[] { new StageExecutionWarning(UnreadablePictureWarning, "The picture of a minnex item could not be read for face detection.", new { minnexItemId = plan.MinnexItemId, error = ex.Message }) },
          },
          failed,
          cause);
    }

    var scale = FacePixelScale.For(picture.LongEdge, plan.OriginalLongEdge, ThumbnailTiers.MaxDimension(ThumbnailTiers.Large));
    var found = analyzer.Analyze(picture, scale, cancellationToken);
    var write = new DetectionWrite(
        plan,
        found.Faces.Count == 0 ? "no_faces" : "detected",
        found.Faces,
        found,
        null,
        found.DetectorModel,
        found.EmbeddingModel,
        Now());
    return Outcome(Completed(plan.MinnexItemId, found.Faces.Count), write, cause);
  }

  /// <summary>
  /// The outcome that writes a detection and, when the minnex item was assessed with another face state,
  /// assesses it again with the faces it now has; the change is published after the commit.
  /// </summary>
  private ItemOutcome Outcome(StageExecutionResult result, DetectionWrite write, LibraryChangeCause cause)
  {
    var derived = SensitivityChanges.None;
    return new ItemOutcome(
        result,
        command =>
        {
          if (Write(command, write) && Sensitivity is { } sensitivity && AssessedWithOtherFaces(command, write))
          {
            derived = sensitivity.Derive(command, new[] { write.Plan.MinnexItemId });
          }
        },
        () =>
        {
          if (derived.Any)
          {
            (Changes ?? AiChangePublisher.None).Publish(derived, cause);
          }
        });
  }

  /// <summary>
  /// Whether the minnex item's sensitive assessment was made with another face state than the one this
  /// detection gives it: a minnex item not assessed yet reads its faces when it is assessed.
  /// </summary>
  private static bool AssessedWithOtherFaces(SqliteCommand command, DetectionWrite write)
  {
    var stored = FaceRecords.Scalar(command, "SELECT faces FROM item_sensitivity WHERE minnex_item_id = $id;", ("$id", write.Plan.MinnexItemId)) as string;
    var now = write.State switch
    {
      "detected" when write.Faces.Count > 0 => FaceDetectionState.Faces,
      "detected" or "no_faces" => FaceDetectionState.NoFaces,
      _ => FaceDetectionState.Failed,
    };
    return stored is not null && stored != SensitivityNames.Faces(now);
  }

  private string Now() => MinnexItems.FormatTimestamp(utcNow());

  private static bool IsCurrent(DetectionRow detection, string? revisionId) =>
      detection.State is "detected" or "no_faces"
      && revisionId is not null
      && detection.RevisionId == revisionId
      && detection.DetectorModel == DetectorModelId
      && detection.EmbeddingModel == EmbeddingModelId;

  /// <summary>
  /// Writes one minnex item's detection inside the engine write transaction. When another lane wrote
  /// a detection of the minnex item since this one read it, that detection stands and this one is
  /// dropped, so two work items of one minnex item never give it two sets of faces. The faces the
  /// minnex item has now, with the intent that names them, give the new faces their ids. Returns
  /// whether the detection was written.
  /// </summary>
  private static bool Write(SqliteCommand command, DetectionWrite write)
  {
    var plan = write.Plan;
    var stored = FaceRecords.Scalar(command, "SELECT detected_at FROM face_detections WHERE minnex_item_id = $id;", ("$id", plan.MinnexItemId)) as string;
    if (stored != plan.Detection?.DetectedAt)
    {
      return false;
    }

    if (write.Result is null)
    {
      // An unreadable picture changes nothing about the faces the minnex item has.
      WriteDetectionRow(command, write);
      return true;
    }

    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var known = FaceRecords.FacesOf(connection, plan.MinnexItemId, command.Transaction);
    var named = known.Count == 0 ? new HashSet<string>() : FaceRecords.WithIntent(connection, known.Select(face => face.Id), command.Transaction);
    var ids = FaceIdentity.AssignIds(
        known.Select(face => new KnownFace(
            face.Id,
            face.Box,
            face.DetectionSource == FaceSchema.DetectionSourceManual ? null : face.RevisionId,
            named.Contains(face.Id),
            face.State != FaceSchema.StateCurrent)).ToList(),
        write.Faces.Select(face => face.Box).ToList(),
        plan.RevisionId);
    var kept = new HashSet<string>(ids, StringComparer.Ordinal);
    for (var index = 0; index < write.Faces.Count; index++)
    {
      var face = write.Faces[index];
      FaceRecords.Execute(
          command,
          """
          INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, landmarks,
                             picture_width, picture_height, pixel_scale, px, score, sharpness, yaw, detector_model, change_id, created_at, updated_at)
          VALUES ($id, $item, $fileCopy, $revision, 'auto', 'current', $x, $y, $w, $h, $landmarks,
                  $width, $height, $scale, $px, $score, $sharpness, $yaw, $detector, NULL, $now, $now)
          ON CONFLICT (id) DO UPDATE SET
              minnex_item_id = excluded.minnex_item_id, file_copy_id = excluded.file_copy_id, revision_id = excluded.revision_id,
              detection_source = 'auto', state = 'current', box_x = excluded.box_x, box_y = excluded.box_y, box_w = excluded.box_w,
              box_h = excluded.box_h, landmarks = excluded.landmarks, picture_width = excluded.picture_width,
              picture_height = excluded.picture_height, pixel_scale = excluded.pixel_scale, px = excluded.px, score = excluded.score,
              sharpness = excluded.sharpness, yaw = excluded.yaw, detector_model = excluded.detector_model, change_id = NULL,
              updated_at = excluded.updated_at;
          """,
          ("$id", ids[index]),
          ("$item", plan.MinnexItemId),
          ("$fileCopy", plan.FileCopyId),
          ("$revision", plan.RevisionId),
          ("$x", face.Box.CenterX),
          ("$y", face.Box.CenterY),
          ("$w", face.Box.Width),
          ("$h", face.Box.Height),
          ("$landmarks", FaceRecords.LandmarkBlob(face.Landmarks)),
          ("$width", write.Result!.PictureWidth),
          ("$height", write.Result.PictureHeight),
          ("$scale", write.Result.PixelScale),
          ("$px", face.Px),
          ("$score", face.Score),
          ("$sharpness", face.Sharpness),
          ("$yaw", face.Yaw),
          ("$detector", write.DetectorModel),
          ("$now", write.Now));
      var ordinal = Convert.ToInt64(FaceRecords.Scalar(command, "SELECT ordinal FROM faces WHERE id = $id;", ("$id", ids[index])), CultureInfo.InvariantCulture);
      var vector = FaceRecords.EmbeddingBlob(face.StoredEmbedding());

      // A face detected again with another embedding has no nearest faces until matching finds them;
      // the list it had belongs to the embedding it had.
      FaceRecords.Execute(
          command,
          """
          DELETE FROM face_neighbors
          WHERE face_ordinal = $ordinal
            AND NOT EXISTS (SELECT 1 FROM face_embeddings WHERE face_ordinal = $ordinal AND model = $model AND vector = $vector);
          """,
          ("$ordinal", ordinal),
          ("$model", write.EmbeddingModel),
          ("$vector", vector));
      FaceRecords.Execute(
          command,
          """
          INSERT INTO face_embeddings (face_ordinal, model, vector) VALUES ($ordinal, $model, $vector)
          ON CONFLICT (face_ordinal) DO UPDATE SET model = excluded.model, vector = excluded.vector;
          """,
          ("$ordinal", ordinal),
          ("$model", write.EmbeddingModel),
          ("$vector", vector));
    }

    foreach (var face in known)
    {
      if (kept.Contains(face.Id))
      {
        continue;
      }

      if (face.DetectionSource == FaceSchema.DetectionSourceManual)
      {
        if (face.MinnexItemId != plan.MinnexItemId)
        {
          FaceRecords.Execute(command, "UPDATE faces SET minnex_item_id = $item WHERE ordinal = $ordinal;", ("$item", plan.MinnexItemId), ("$ordinal", face.Ordinal));
        }

        continue;
      }

      if (FaceRecords.HasIntent(command, face.Id))
      {
        // Kept with its box and answers, without taking part in learning.
        FaceRecords.Execute(
            command,
            "UPDATE faces SET state = 'lost', minnex_item_id = $item, updated_at = $now WHERE ordinal = $ordinal;",
            ("$item", plan.MinnexItemId),
            ("$now", write.Now),
            ("$ordinal", face.Ordinal));
        FaceRecords.ForgetDerived(command, face.Ordinal, face.Id);
      }
      else
      {
        FaceRecords.Delete(command, face.Ordinal, face.Id);
      }
    }

    WriteDetectionRow(command, write);

    // Faces found after the photo's animals: its animals are asked for again, to take out the faces that are their heads.
    if (write.Faces.Count > 0
        && FaceRecords.Scalar(command, "SELECT 1 FROM pet_detections WHERE minnex_item_id = $id AND state = 'detected';", ("$id", plan.MinnexItemId)) is not null)
    {
      PetDetectionRules.Changed(command);
    }

    return true;
  }

  private static void WriteDetectionRow(SqliteCommand command, DetectionWrite write)
  {
    var plan = write.Plan;
    FaceRecords.Execute(
        command,
        """
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detector_model, embedding_model, picture_width, picture_height, pixel_scale, error, detected_at)
        VALUES ($item, $revision, $state, $count, $detector, $embedding, $width, $height, $scale, $error, $now)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            revision_id = excluded.revision_id, state = excluded.state, face_count = excluded.face_count,
            detector_model = excluded.detector_model, embedding_model = excluded.embedding_model,
            picture_width = excluded.picture_width, picture_height = excluded.picture_height,
            pixel_scale = excluded.pixel_scale, error = excluded.error, detected_at = excluded.detected_at;
        """,
        ("$item", plan.MinnexItemId),
        ("$revision", plan.RevisionId),
        ("$state", write.State),
        ("$count", write.Faces.Count),
        ("$detector", write.DetectorModel),
        ("$embedding", write.EmbeddingModel),
        ("$width", write.Result?.PictureWidth),
        ("$height", write.Result?.PictureHeight),
        ("$scale", write.Result?.PixelScale),
        ("$error", write.Error),
        ("$now", write.Now));
  }

  /// <summary>
  /// What detection needs of a minnex item: its current id, the revision it shows with that
  /// revision's file copy, large tier and original size, and its last detection.
  /// </summary>
  private static ItemPlan? ReadPlan(SqliteConnection connection, string minnexItemId)
  {
    var id = MinnexItems.ResolveId(connection, minnexItemId);
    if (id is null)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.state, m.shown_revision_id, r.file_copy_id, t.file_path, res.width, res.height,
               d.revision_id, d.state, d.detector_model, d.embedding_model, d.detected_at, d.face_count
        FROM minnex_items AS m
        LEFT JOIN file_copy_revisions AS r ON r.id = m.shown_revision_id
        LEFT JOIN thumbnail_artifacts AS t ON t.revision_id = m.shown_revision_id AND t.size_tier = 'large'
        LEFT JOIN file_copy_resolutions AS res ON res.revision_id = m.shown_revision_id
        LEFT JOIN face_detections AS d ON d.minnex_item_id = m.id
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    if (!reader.Read() || reader.GetString(0) != "active")
    {
      return null;
    }

    int? originalLongEdge = reader.IsDBNull(4) || reader.IsDBNull(5) ? null : Math.Max(reader.GetInt32(4), reader.GetInt32(5));
    var detection = reader.IsDBNull(10)
        ? null
        : new DetectionRow(
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.GetString(10),
            reader.GetInt32(11));
    return new ItemPlan(
        id,
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(3)),
        originalLongEdge,
        detection);
  }

  private static StageExecutionResult Completed(string minnexItemId, int faces)
  {
    var count = faces.ToString(CultureInfo.InvariantCulture);
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
        {
          [FaceStageContracts.FacesField.Value] = count,
          [FaceStageContracts.FaceEmbeddingField.Value] = count,
        },
        MinnexItemId: minnexItemId);
  }

  private static StageExecutionResult Blocked(string reason) => new(Success: false, BlockedReason: reason);

  private sealed record ItemPlan(string MinnexItemId, string? RevisionId, string? FileCopyId, string? TierPath, int? OriginalLongEdge, DetectionRow? Detection);

  private sealed record DetectionRow(string? RevisionId, string State, string? DetectorModel, string? EmbeddingModel, string DetectedAt, int FaceCount);

  private sealed record DetectionWrite(
      ItemPlan Plan,
      string State,
      IReadOnlyList<DetectedFace> Faces,
      FacePictureFaces? Result,
      string? Error,
      string DetectorModel,
      string EmbeddingModel,
      string Now);
}
