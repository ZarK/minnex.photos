using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// detect_pets: finds the cats and dogs of each minnex item whose tags name one, on the large tier of the revision it
/// shows, and writes each animal as a face of kind <c>animal</c> with its species and the embedding of the animal model,
/// on the model lane. A minnex item whose tags name no cat or dog costs no model work: no picture is read, no model is
/// opened, and it gets a detection of state <c>none</c>. Every animal face keeps a permanent id: an animal that overlaps
/// an animal face of the same species the minnex item had before (<see cref="FaceIdentity"/>) takes that face's id. A
/// minnex item whose shown revision was detected with the current models is not read again, unless its faces were
/// detected after its animals were found. The faces of kind person that are the heads of its animals are taken out
/// (<see cref="AnimalHeads"/>). The people engine matches the faces and learns which pet each is (match_faces and
/// learn_people).
/// </summary>
public sealed class DetectPetsStageExecutor : IBatchStageExecutor
{
  public const int ItemsPerBatch = 16;

  /// <summary>Items of a batch that run at once; each decodes its picture on its own thread and then waits on the model lane.</summary>
  public const int ItemsInFlight = 4;

  public const string MissingMinnexItemReason = "Missing minnex item";
  public const string MissingTierReason = "Missing thumbnail tier";
  public const string ModelsNotInstalledReason = "Animal models are not installed";
  public const string ModelsFailedReason = "Animal models do not match their pinned files";
  public const string UnreadablePictureWarning = "pet_picture_unreadable";

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, 8);

  private readonly string databasePath;
  private readonly ModelRuntime runtime;
  private readonly Func<DateTimeOffset> utcNow;

  public DetectPetsStageExecutor(string databasePath, ModelRuntime runtime, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(runtime);
    this.databasePath = databasePath;
    this.runtime = runtime;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public StageId StageId => PetStageContracts.DetectPetsStageId;

  public StageLaneProfile LaneProfile => Profile;

  /// <summary>Optional multi-Node compute pool; null or inactive keeps execution 100% local in-process.</summary>
  internal INodeComputePool? ComputePool { get; init; }

  /// <summary>Optional live AI execution policy enforcing Scope 1 library pause and Scope 2 local worker toggle.</summary>
  internal IAiExecutionPolicy? AiPolicy { get; init; }

  /// <summary>The model ids a current detection was made with.</summary>
  public static string DetectorModelId => ModelCatalog.YoloxAnimalDetectorId;

  public static string EmbeddingModelId => ModelCatalog.Dinov2SmallId;

  /// <summary>Whether the animal models are installed, so detection runs for the library; a damaged file counts as not installed.</summary>
  public static bool IsInstalled(ModelRuntime runtime)
  {
    ArgumentNullException.ThrowIfNull(runtime);
    return new[] { DetectorModelId, EmbeddingModelId }.All(model =>
        runtime.Registry.Status(model).State is ModelInstallState.Installed or ModelInstallState.Verifying or ModelInstallState.Ready);
  }

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var priority = ModelWorkPriority.Background(context.StageId.Value, context.Priority ?? PetStageContracts.CreateDetectPetsContract().DefaultPriority);
    var opening = new object();
    AnimalLaneAnalyzer? analyzer = null;
    string? unavailable = null;
    var tried = false;

    // The models are opened for the first photo that shows a cat or a dog, never before: a lane over photos without
    // animals opens nothing.
    (AnimalLaneAnalyzer? Analyzer, string? Unavailable) Models(CancellationToken cancellationToken)
    {
      lock (opening)
      {
        if (!tried)
        {
          tried = true;
          try
          {
            analyzer = AnimalLaneAnalyzer.Open(runtime, cancellationToken);
          }
          catch (ModelUnavailableException ex)
          {
            unavailable = ex.State == ModelInstallState.NotInstalled ? ModelsNotInstalledReason : ModelsFailedReason;
          }
        }

        return (analyzer, unavailable);
      }
    }

    var localLane = new ItemLane((item, cancellationToken) => Detect(item, Models, priority, cancellationToken), ItemsInFlight);
    if (ComputePool is null && AiPolicy is null)
    {
      return localLane;
    }

    return new AiBatchLane((items, cancellationToken) => ExecuteWithPool(items, localLane, cancellationToken));
  }

  private StageBatchCommit ExecuteWithPool(
      IReadOnlyList<PipelineWorkItem> items,
      ItemLane localLane,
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
    var pending = new List<(PipelineWorkItem Item, ItemPlan Plan, (int Width, int Height) Size, byte[] LargeBytes, byte[] MediumBytes)>();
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

        if (plan.Detection is { } detection && IsCurrent(detection, plan.RevisionId, plan.ShowsAnimal, plan.FacesDetectedAt))
        {
          results.Add(new StageItemResult(item.ItemId, Completed(plan.MinnexItemId, detection.CropCount)));
          continue;
        }

        if (!plan.ShowsAnimal)
        {
          writes.Add(new DetectionWrite(plan, PetSchema.StateNone, Array.Empty<Animal>(), null, null, null, Now()));
          results.Add(new StageItemResult(item.ItemId, Completed(plan.MinnexItemId, 0)));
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
          pending.Add((item, plan, (picture.Width, picture.Height), largeBytes, mediumBytes));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          writes.Add(new DetectionWrite(plan, PetSchema.StateFailed, null, null, ex.Message, null, Now())
          {
            DetectorModelOverride = DetectorModelId,
            EmbeddingModelOverride = EmbeddingModelId,
          });
          results.Add(new StageItemResult(
              item.ItemId,
              Completed(plan.MinnexItemId, 0) with
              {
                Warnings = new[] { new StageExecutionWarning(UnreadablePictureWarning, "The picture of a minnex item could not be read for pet detection.", new { minnexItemId = plan.MinnexItemId, error = ex.Message }) },
              }));
        }
      }
    }

    if (pending.Count == 0)
    {
      return CommitPoolWrites(writes, results);
    }

    var poolItems = pending.Select(entry => new PoolAnalyzeItem(entry.Plan.MinnexItemId, entry.MediumBytes, entry.LargeBytes)).ToArray();
    PoolDispatchOutcome outcome;
    try
    {
      outcome = pool.TryAnalyzeBatch(poolItems, new[] { "pets" }, "background", cancellationToken);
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

      return CommitPoolWrites(writes, results);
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
          || PoolOutputParser.ReadPets(res.Outputs) is not { } parsed)
      {
        if (AiPolicy?.IsLocalWorkerEnabled == false)
        {
          return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked("This computer is turned off for AI jobs."))).ToList());
        }

        return localLane.ExecuteBatch(items, cancellationToken);
      }

      var (animals, persons) = parsed;
      writes.Add(new DetectionWrite(
          entry.Plan,
          animals.Count == 0 ? PetSchema.StateNoAnimals : PetSchema.StateDetected,
          animals,
          null,
          null,
          entry.Size,
          Now())
      {
        Persons = persons,
        DetectorModelOverride = DetectorModelId,
        EmbeddingModelOverride = EmbeddingModelId,
      });
      countByItem[entry.Plan.MinnexItemId] = animals.Count;
      results.Add(new StageItemResult(entry.Item.ItemId, Completed(entry.Plan.MinnexItemId, animals.Count)));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      results.Add(new StageItemResult(item.ItemId, Completed(minnexItemId, countByItem.GetValueOrDefault(minnexItemId))));
    }

    return CommitPoolWrites(writes, results);
  }

  private static StageBatchCommit CommitPoolWrites(List<DetectionWrite> writes, List<StageItemResult> results)
  {
    return command =>
    {
      foreach (var write in writes)
      {
        Write(command, write);
      }

      return AiResults.WithAfterCommit(results, null);
    };
  }

  private ItemOutcome Detect(PipelineWorkItem item, Func<CancellationToken, (AnimalLaneAnalyzer? Analyzer, string? Unavailable)> models, ModelWorkPriority priority, CancellationToken cancellationToken)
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

    if (plan.Detection is { } detection && IsCurrent(detection, plan.RevisionId, plan.ShowsAnimal, plan.FacesDetectedAt))
    {
      return new ItemOutcome(Completed(plan.MinnexItemId, detection.CropCount));
    }

    if (!plan.ShowsAnimal)
    {
      return Outcome(Completed(plan.MinnexItemId, 0), new DetectionWrite(plan, PetSchema.StateNone, Array.Empty<Animal>(), null, null, null, Now()));
    }

    if (plan.TierPath is null || plan.RevisionId is null)
    {
      return new ItemOutcome(Blocked(MissingTierReason));
    }

    var (analyzer, unavailable) = models(cancellationToken);
    if (analyzer is null)
    {
      return new ItemOutcome(Blocked(unavailable ?? ModelsNotInstalledReason));
    }

    RgbPixels pixels;
    try
    {
      var picture = PhotoPixels.Face(plan.TierPath, cancellationToken);
      pixels = new RgbPixels(picture.Width, picture.Height, picture.Rgb);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      // A picture that cannot be read has no animals; the job shows it as a warning.
      var failed = new DetectionWrite(plan, PetSchema.StateFailed, null, analyzer, ex.Message, null, Now());
      return Outcome(
          Completed(plan.MinnexItemId, 0) with
          {
            Warnings = new[] { new StageExecutionWarning(UnreadablePictureWarning, "The picture of a minnex item could not be read for pet detection.", new { minnexItemId = plan.MinnexItemId, error = ex.Message }) },
          },
          failed);
    }

    var found = analyzer.Analyze(pixels, priority, cancellationToken);
    var animals = found.Animals;
    var write = new DetectionWrite(plan, animals.Count == 0 ? PetSchema.StateNoAnimals : PetSchema.StateDetected, animals, analyzer, null, (pixels.Width, pixels.Height), Now())
    {
      Persons = found.Persons,
    };
    return Outcome(Completed(plan.MinnexItemId, animals.Count), write);
  }

  private static ItemOutcome Outcome(StageExecutionResult result, DetectionWrite write) =>
      new(result, command => Write(command, write));

  private string Now() => MinnexItems.FormatTimestamp(utcNow());

  private static bool IsCurrent(DetectionRow detection, string? revisionId, bool showsAnimal, string? facesDetectedAt) =>
      detection.RevisionId == revisionId
      && (showsAnimal
          ? detection.State is PetSchema.StateDetected or PetSchema.StateNoAnimals
              && detection.DetectorModel == DetectorModelId
              && detection.EmbeddingModel == EmbeddingModelId
              && !FacesAfterAnimals(detection.State, detection.DetectedAt, facesDetectedAt)
          : detection.State == PetSchema.StateNone);

  /// <summary>
  /// Whether the faces of a minnex item with animals were detected after its animals were found, so its animals are
  /// found again to take out the faces that are their heads (<see cref="AnimalHeads"/>). Both times are written by
  /// <see cref="MinnexItems.FormatTimestamp"/>, which sorts as text.
  /// </summary>
  internal static bool FacesAfterAnimals(string state, string animalsDetectedAt, string? facesDetectedAt) =>
      state == PetSchema.StateDetected && facesDetectedAt is not null && string.CompareOrdinal(facesDetectedAt, animalsDetectedAt) > 0;

  /// <summary>
  /// Writes one minnex item's detection inside the engine write transaction. When another lane wrote a detection of the
  /// minnex item since this one read it, that detection stands and this one is dropped.
  /// </summary>
  private static void Write(SqliteCommand command, DetectionWrite write)
  {
    var plan = write.Plan;
    var stored = FaceRecords.Scalar(command, "SELECT detected_at FROM pet_detections WHERE minnex_item_id = $id;", ("$id", plan.MinnexItemId)) as string;
    if (stored != plan.Detection?.DetectedAt)
    {
      return;
    }

    if (write.Animals is not null)
    {
      WriteFaces(command, write);
      var size = write.Size;
      AnimalHeads.TakeOut(
          command,
          plan.MinnexItemId,
          write.Animals.Select(animal => BoxOf(animal.Box, size)).ToList(),
          write.Persons.Select(person => BoxOf(person, size)).ToList(),
          write.Now);
    }

    FaceRecords.Execute(
        command,
        """
        INSERT INTO pet_detections (minnex_item_id, revision_id, state, crop_count, detector_model, embedding_model, error, detected_at)
        VALUES ($item, $revision, $state, $count, $detector, $embedding, $error, $now)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            revision_id = excluded.revision_id, state = excluded.state, crop_count = excluded.crop_count,
            detector_model = excluded.detector_model, embedding_model = excluded.embedding_model,
            error = excluded.error, detected_at = excluded.detected_at;
        """,
        ("$item", plan.MinnexItemId),
        ("$revision", plan.RevisionId),
        ("$state", write.State),
        ("$count", write.Animals?.Count ?? plan.Detection?.CropCount ?? 0),
        ("$detector", write.State == PetSchema.StateNone ? null : write.Analyzer?.DetectorModel ?? write.DetectorModelOverride ?? plan.Detection?.DetectorModel),
        ("$embedding", write.State == PetSchema.StateNone ? null : write.Analyzer?.EmbeddingModel ?? write.EmbeddingModelOverride ?? plan.Detection?.EmbeddingModel),
        ("$error", write.Error),
        ("$now", write.Now));
  }

  /// <summary>
  /// Writes the animals of a detection as animal faces with their embeddings. An animal that overlaps an animal face of
  /// its species the minnex item had keeps that face's id, as a person's face does (<see cref="FaceIdentity"/>); an
  /// animal face the detection does not find again goes with what was derived from it, or stays as lost while user
  /// intent names it.
  /// </summary>
  private static void WriteFaces(SqliteCommand command, DetectionWrite write)
  {
    var plan = write.Plan;
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var known = FaceRecords.FacesOf(connection, plan.MinnexItemId, command.Transaction, FaceSchema.KindAnimal);
    var named = known.Count == 0 ? new HashSet<string>() : FaceRecords.WithIntent(connection, known.Select(face => face.Id), command.Transaction);
    var animals = write.Animals!;
    var ids = new string[animals.Count];
    foreach (var species in new[] { "cat", "dog" })
    {
      var detected = animals.Select((animal, index) => (animal, index)).Where(entry => SpeciesName(entry.animal.Species) == species).ToList();
      if (detected.Count == 0)
      {
        continue;
      }

      var assigned = FaceIdentity.AssignIds(
          known.Where(face => face.Species == species)
              .Select(face => new KnownFace(face.Id, face.Box, face.RevisionId, named.Contains(face.Id), face.State != FaceSchema.StateCurrent))
              .ToList(),
          detected.Select(entry => BoxOf(entry.animal.Box, write.Size)).ToList(),
          plan.RevisionId);
      for (var index = 0; index < detected.Count; index++)
      {
        ids[detected[index].index] = assigned[index];
      }
    }

    var kept = new HashSet<string>(ids, StringComparer.Ordinal);
    for (var index = 0; index < animals.Count; index++)
    {
      WriteFace(command, write, animals[index], ids[index]);
    }

    foreach (var face in known.Where(face => !kept.Contains(face.Id)))
    {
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
  }

  /// <summary>
  /// Writes one animal as a face with its embedding. Its <c>px</c> is the larger side of its box in pixels of the
  /// detection picture.
  /// </summary>
  private static void WriteFace(SqliteCommand command, DetectionWrite write, Animal animal, string id)
  {
    var plan = write.Plan;
    var (width, height) = write.Size ?? throw new InvalidOperationException("A detection with animals has the size of its picture.");
    var box = BoxOf(animal.Box, write.Size);
    FaceRecords.Execute(
        command,
        """
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, kind, species, box_x, box_y, box_w, box_h,
                           picture_width, picture_height, px, score, detector_model, created_at, updated_at)
        VALUES ($id, $item, NULL, $revision, 'auto', 'current', 'animal', $species, $x, $y, $w, $h,
                $width, $height, $px, $score, $detector, $now, $now)
        ON CONFLICT (id) DO UPDATE SET
            minnex_item_id = excluded.minnex_item_id, revision_id = excluded.revision_id, state = 'current', species = excluded.species,
            box_x = excluded.box_x, box_y = excluded.box_y, box_w = excluded.box_w, box_h = excluded.box_h,
            picture_width = excluded.picture_width, picture_height = excluded.picture_height, px = excluded.px,
            score = excluded.score, detector_model = excluded.detector_model, updated_at = excluded.updated_at;
        """,
        ("$id", id),
        ("$item", plan.MinnexItemId),
        ("$revision", plan.RevisionId),
        ("$species", SpeciesName(animal.Species)),
        ("$x", box.CenterX),
        ("$y", box.CenterY),
        ("$w", box.Width),
        ("$h", box.Height),
        ("$width", width),
        ("$height", height),
        ("$px", Math.Max(1, (int)Math.Round(Math.Max(box.Width * width, box.Height * height), MidpointRounding.ToEven))),
        ("$score", animal.Score),
        ("$detector", write.Analyzer?.DetectorModel ?? write.DetectorModelOverride ?? DetectorModelId),
        ("$now", write.Now));
    var ordinal = Convert.ToInt64(FaceRecords.Scalar(command, "SELECT ordinal FROM faces WHERE id = $id;", ("$id", id)), CultureInfo.InvariantCulture);
    var vector = new sbyte[PetSchema.EmbeddingValues];
    Int8EmbeddingSet.Quantize(animal.Embedding, vector);
    var blob = FaceRecords.EmbeddingBlob(vector);
    var embeddingModel = write.Analyzer?.EmbeddingModel ?? write.EmbeddingModelOverride ?? EmbeddingModelId;

    // An animal found again with another embedding has no nearest faces until matching finds them.
    FaceRecords.Execute(
        command,
        """
        DELETE FROM face_neighbors
        WHERE face_ordinal = $ordinal
          AND NOT EXISTS (SELECT 1 FROM face_embeddings WHERE face_ordinal = $ordinal AND model = $model AND vector = $vector);
        """,
        ("$ordinal", ordinal),
        ("$model", embeddingModel),
        ("$vector", blob));
    FaceRecords.Execute(
        command,
        """
        INSERT INTO face_embeddings (face_ordinal, model, vector) VALUES ($ordinal, $model, $vector)
        ON CONFLICT (face_ordinal) DO UPDATE SET model = excluded.model, vector = excluded.vector;
        """,
        ("$ordinal", ordinal),
        ("$model", embeddingModel),
        ("$vector", blob));
  }

  /// <summary>The box of an animal or a person as fractions of the picture: centre, width and height.</summary>
  private static FaceBox BoxOf(AnimalBox box, (int Width, int Height)? size)
  {
    var (width, height) = size ?? throw new InvalidOperationException("A detection with animals has the size of its picture.");
    return new FaceBox(
        Math.Clamp((box.X + (box.Width / 2)) / width, 0, 1),
        Math.Clamp((box.Y + (box.Height / 2)) / height, 0, 1),
        Math.Clamp(box.Width / width, 1e-6, 1),
        Math.Clamp(box.Height / height, 1e-6, 1));
  }

  public static string SpeciesName(AnimalSpecies species) => species == AnimalSpecies.Cat ? "cat" : "dog";

  /// <summary>What detection needs of a minnex item: its current id, the revision it shows with that revision's large tier, whether its tags name a cat or a dog, its last detection and when its faces were detected.</summary>
  private static ItemPlan? ReadPlan(SqliteConnection connection, string minnexItemId)
  {
    var id = MinnexItems.ResolveId(connection, minnexItemId);
    if (id is null)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.state, m.shown_revision_id, t.file_path,
               {PetDetectionRules.ShowsAnimalSql("m")},
               d.revision_id, d.state, d.detector_model, d.embedding_model, d.detected_at, d.crop_count, f.detected_at
        FROM minnex_items AS m
        LEFT JOIN thumbnail_artifacts AS t ON t.revision_id = m.shown_revision_id AND t.size_tier = 'large'
        LEFT JOIN pet_detections AS d ON d.minnex_item_id = m.id
        LEFT JOIN face_detections AS f ON f.minnex_item_id = m.id
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    if (!reader.Read() || reader.GetString(0) != "active")
    {
      return null;
    }

    var detection = reader.IsDBNull(8)
        ? null
        : new DetectionRow(
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetString(8),
            reader.GetInt32(9));
    return new ItemPlan(
        id,
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(2)),
        reader.GetInt64(3) == 1,
        detection,
        reader.IsDBNull(10) ? null : reader.GetString(10));
  }

  private static StageExecutionResult Completed(string minnexItemId, int crops)
  {
    var count = crops.ToString(CultureInfo.InvariantCulture);
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
        {
          [PetStageContracts.AnimalFacesField.Value] = count,
          [PetStageContracts.AnimalFaceEmbeddingField.Value] = count,
        },
        MinnexItemId: minnexItemId);
  }

  private static StageExecutionResult Blocked(string reason) => new(Success: false, BlockedReason: reason);

  private sealed record ItemPlan(string MinnexItemId, string? RevisionId, string? TierPath, bool ShowsAnimal, DetectionRow? Detection, string? FacesDetectedAt);

  private sealed record DetectionRow(string? RevisionId, string State, string? DetectorModel, string? EmbeddingModel, string DetectedAt, int CropCount);

  /// <param name="Animals">The animals found; none for a photo that shows none or was not read, null when the picture could not be read (the crops it has stay).</param>
  private sealed record DetectionWrite(
      ItemPlan Plan,
      string State,
      IReadOnlyList<Animal>? Animals,
      AnimalLaneAnalyzer? Analyzer,
      string? Error,
      (int Width, int Height)? Size,
      string Now)
  {
    /// <summary>The people the detector found beside the animals, in pixels of the picture.</summary>
    public IReadOnlyList<AnimalBox> Persons { get; init; } = Array.Empty<AnimalBox>();

    public string? DetectorModelOverride { get; init; }

    public string? EmbeddingModelOverride { get; init; }
  }
}
