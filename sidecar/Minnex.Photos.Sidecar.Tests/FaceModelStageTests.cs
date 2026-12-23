using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// The face model stages on public pictures, with the local models: detect_faces through the model
/// lane must find the faces the independent reference found (the faces area's reference of 18
/// public pictures) with the same boxes and embeddings, keep face ids when it detects again, and
/// read_faces must read the attributes and the expression of every readable face.
/// </summary>
internal static class FaceModelStageTests
{
  private const string ReferencePath = "testdata/expected/faces/reference.json";

  public static async Task RunAsync(string repoRoot, bool requireModels)
  {
    // The models are where the app reads them: MINNEX_PACKS_DIR, else the user's application data folder.
    var modelsRoot = PackStoreRoot.Resolve();
    if (!FaceTests.ModelsInstalled(modelsRoot))
    {
      FaceStageTests.Require(!requireModels, $"The face stage tests with models need the face models in {modelsRoot}.");
      TestGroups.Skip("FaceModelStageTests", "the face model packs");
      return;
    }

    // Reading faces gives each face its attributes with the image model, so the group needs that pack as well.
    if (!TestResources.HasPacks(ModelCatalog.SiglipBaseId))
    {
      FaceStageTests.Require(!requireModels, $"The face stage tests with models need the image model {ModelCatalog.SiglipBaseId} in {modelsRoot}.");
      TestGroups.Skip("FaceModelStageTests", $"the model pack {ModelCatalog.SiglipBaseId}");
      return;
    }

    var reference = LoadReference(repoRoot);
    using (var cpu = Runtime("cpu"))
    {
      // The CPU gives the reference's landmarks to the last digit, so sharpness differs only by rounding.
      DetectionMatchesTheReference(repoRoot, reference, cpu, "CPU", expected => 0.5 + 1e-6, cosineFloor: 0.999);
      DetectingAgainKeepsFaceIdsAndAnswers(repoRoot, reference, cpu);
      AnAnswerThatMovesWhileThePictureIsReadStaysWithItsFace(repoRoot, reference, cpu);
    }

    using (var gpu = Runtime("auto"))
    {
      if (gpu.DeviceChoice.Device.IsGpu)
      {
        // The graphics adapter's landmarks differ in the fifth digit, which moves the crop's sampling a little.
        DetectionMatchesTheReference(repoRoot, reference, gpu, $"{gpu.DeviceChoice.Device.Kind} on {gpu.DeviceChoice.Device.Name}", expected => 1 + (0.02 * expected), cosineFloor: 0.999);
        ReadingFacesGivesEveryReadableFaceItsAttributes(repoRoot, reference, gpu);
      }
      else
      {
        TestGroups.Skip("FaceModelStageTests: on a graphics adapter", $"a graphics adapter ({gpu.DeviceChoice.Note})");
      }
    }

    await Task.CompletedTask;
    Console.WriteLine("Face model stage tests passed.");
  }

  private static ModelRuntime Runtime(string device) => new(new ModelRuntimeOptions(
      PackStoreRoot.Resolve(),
      device,
      ModelCatalog.DefaultImageModelId,
      TimeSpan.FromMinutes(1),
      0));

  private static void DetectionMatchesTheReference(string repoRoot, IReadOnlyList<ReferencePicture> reference, ModelRuntime runtime, string device, Func<double, double> sharpnessTolerance, double cosineFloor)
  {
    using var library = new FaceTestLibrary();
    var items = Seed(repoRoot, library, reference);
    var watch = Stopwatch.StartNew();
    var results = Detect(library, runtime, items.Select(entry => entry.MinnexItemId).ToArray());
    watch.Stop();
    FaceStageTests.Require(results.All(result => result.Result.Success), $"{device}: detection completes every minnex item.");
    var faces = 0;
    var lowest = 1.0;
    foreach (var (picture, minnexItemId) in items)
    {
      var stored = library.Rows("""
          SELECT f.box_x, f.box_y, f.box_w, f.box_h, f.picture_width, f.picture_height, f.px, f.score, f.sharpness, f.yaw, hex(e.vector)
          FROM faces AS f JOIN face_embeddings AS e ON e.face_ordinal = f.ordinal
          WHERE f.minnex_item_id = $id ORDER BY f.box_x - f.box_w / 2, f.box_y - f.box_h / 2;
          """, ("$id", minnexItemId));
      FaceStageTests.Require(stored.Count == picture.Faces.Count, $"{device}: {picture.Source} has {picture.Faces.Count} faces like the reference; the stage found {stored.Count}.");
      FaceStageTests.Require(library.Scalar<string>("SELECT state FROM face_detections WHERE minnex_item_id = $id;", ("$id", minnexItemId)) == (picture.Faces.Count == 0 ? "no_faces" : "detected"), $"{device}: the detection state of {picture.Source} says what was found.");
      for (var index = 0; index < stored.Count; index++)
      {
        var values = stored[index].Split('|');
        double Value(int column) => double.Parse(values[column], System.Globalization.CultureInfo.InvariantCulture);
        var expected = picture.Faces[index];
        var width = Value(4);
        var height = Value(5);
        var context = $"{device}: face {index} of {picture.Source}";
        FaceStageTests.Require(
            Math.Abs(((Value(0) - (Value(2) / 2)) * width) - expected.Rect[0]) <= 0.05
            && Math.Abs(((Value(1) - (Value(3) / 2)) * height) - expected.Rect[1]) <= 0.05
            && Math.Abs((Value(2) * width) - expected.Rect[2]) <= 0.05
            && Math.Abs((Value(3) * height) - expected.Rect[3]) <= 0.05,
            $"{context}: the stored box equals the reference.");
        FaceStageTests.Require((int)Value(6) == expected.Px, $"{context}: px equals the reference.");
        FaceStageTests.Require(Math.Abs(Value(7) - expected.Score) <= 1e-4, $"{context}: the score equals the reference.");
        FaceStageTests.Require(Math.Abs(Value(8) - expected.Sharpness) <= sharpnessTolerance(expected.Sharpness), $"{context}: sharpness {Value(8)} equals the reference {expected.Sharpness}.");
        FaceStageTests.Require(Math.Abs(Value(9) - expected.Yaw) <= 1e-4, $"{context}: yaw equals the reference.");
        var embedding = Convert.FromHexString(values[10]).Select(value => unchecked((sbyte)value)).ToArray();
        var cosine = FaceEmbedder.Cosine(embedding, expected.Embedding);
        lowest = Math.Min(lowest, cosine);
        FaceStageTests.Require(cosine >= cosineFloor, $"{context}: the stored embedding's cosine to the reference is {cosine:F5}.");
        faces++;
      }
    }

    Console.WriteLine($"detect_faces on {device} through the model lane: {items.Count} public pictures, {faces} faces equal to the reference (lowest embedding cosine {lowest:F5}), {watch.Elapsed.TotalSeconds:F1} s.");
  }

  private static void DetectingAgainKeepsFaceIdsAndAnswers(string repoRoot, IReadOnlyList<ReferencePicture> reference, ModelRuntime runtime)
  {
    using var library = new FaceTestLibrary();
    var picture = reference.First(entry => entry.Faces.Count >= 5 && entry.Tier is null);
    var items = Seed(repoRoot, library, new[] { picture });
    var item = items[0].MinnexItemId;

    // A face drawn before detection over a face the detector finds becomes that detected face.
    var first = picture.Faces[0];
    var drawnBox = new[] { (first.Rect[0] + (first.Rect[2] / 2)) / picture.Width, (first.Rect[1] + (first.Rect[3] / 2)) / picture.Height, first.Rect[2] / picture.Width, first.Rect[3] / picture.Height };
    var anna = library.Person("Anna");
    var drawn = library.Run("faces.draw", new { box = drawnBox, personId = anna }, new[] { item }, surface: "photo_faces").Created["faceId"]!.GetValue<string>();
    Detect(library, runtime, item);
    FaceStageTests.Require(library.Scalar<string>("SELECT detection_source FROM faces WHERE id = $id;", ("$id", drawn)) == "auto", "A detected face takes the id of the face drawn over it.");
    FaceStageTests.Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", drawn)) == anna, "The drawn face's answer stays with it.");
    var ids = library.Rows("SELECT id FROM faces WHERE minnex_item_id = $id ORDER BY id;", ("$id", item));
    FaceStageTests.Require(ids.Count == picture.Faces.Count, "Detection gives the drawn face no second face.");

    // Detecting the same revision with the same models reads nothing.
    var detectedAt = library.Scalar<string>("SELECT detected_at FROM face_detections WHERE minnex_item_id = $id;", ("$id", item));
    Detect(library, runtime, item);
    FaceStageTests.Require(library.Scalar<string>("SELECT detected_at FROM face_detections WHERE minnex_item_id = $id;", ("$id", item)) == detectedAt, "A current detection is not made again.");

    // A detection made again (another revision shows the same picture) keeps every face id.
    var other = library.Rows("SELECT id FROM faces WHERE minnex_item_id = $id AND id <> $drawn ORDER BY id;", ("$id", item), ("$drawn", drawn));
    library.Run("faces.markStranger", new { twins = false }, new[] { other[0] });
    library.Execute(
        "INSERT INTO face_neighbors (face_ordinal, model, neighbors) SELECT ordinal, $model, X'0100000064' FROM faces WHERE id IN ($a, $b);",
        ("$model", DetectFacesStageExecutor.EmbeddingModelId),
        ("$a", other[1]),
        ("$b", other[2]));
    library.Execute("UPDATE face_embeddings SET vector = zeroblob(512) WHERE face_ordinal = (SELECT ordinal FROM faces WHERE id = $id);", ("$id", other[2]));
    library.Execute("UPDATE face_detections SET revision_id = 'file_copy_revision_earlier' WHERE minnex_item_id = $id;", ("$id", item));
    Detect(library, runtime, item);
    FaceStageTests.Require(library.Rows("SELECT id FROM faces WHERE minnex_item_id = $id ORDER BY id;", ("$id", item)).SequenceEqual(ids), "Detecting again keeps every face id.");
    FaceStageTests.Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", other[0])) == "set_aside", "Answers stay with their faces.");
    long StoredLists(string faceId) => library.Scalar<long>("SELECT COUNT(*) FROM face_neighbors AS n JOIN faces AS f ON f.ordinal = n.face_ordinal WHERE f.id = $id;", ("$id", faceId));
    FaceStageTests.Require(StoredLists(other[1]) == 1, "A face detected again with the same embedding keeps its nearest faces.");
    FaceStageTests.Require(StoredLists(other[2]) == 0, "A face detected again with another embedding loses the nearest faces of the embedding it had.");

    // A face that detection no longer finds stays while an answer names it, and goes otherwise.
    library.Execute("UPDATE faces SET box_x = 0.99, box_y = 0.99, box_w = 0.01, box_h = 0.01 WHERE id IN ($a, $b);", ("$a", other[0]), ("$b", other[1]));
    library.Execute("UPDATE face_detections SET revision_id = 'file_copy_revision_earlier' WHERE minnex_item_id = $id;", ("$id", item));
    Detect(library, runtime, item);
    FaceStageTests.Require(library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", other[0])) == "lost", "A face an answer names stays, lost, when detection does not find it again.");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = $id;", ("$id", other[1])) == 0, "A face nothing names goes when detection does not find it again.");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE minnex_item_id = $id AND state = 'current';", ("$id", item)) == picture.Faces.Count, "The faces found again are new faces with new ids.");

    // A new shown file: an answered face keeps its id even when a face found on another file of the photo
    // overlaps the new box better.
    var answered = library.Rows("SELECT id FROM faces WHERE minnex_item_id = $id AND state = 'current' AND detection_source = 'auto' ORDER BY id;", ("$id", item))
        .First(id => library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE face_id = $id;", ("$id", id)) == 0);
    library.Run("faces.markStranger", new { twins = false }, new[] { answered });
    var boxBefore = library.Scalar<double>("SELECT box_x FROM faces WHERE id = $id;", ("$id", answered));
    library.Execute(
        """
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, picture_width, picture_height,
                           pixel_scale, px, score, sharpness, yaw, detector_model, created_at, updated_at)
        SELECT 'face_found_on_a_copy', minnex_item_id, 'file_copy_copy', 'file_copy_revision_copy', 'auto', 'lost', box_x, box_y, box_w, box_h, picture_width,
               picture_height, pixel_scale, px, score, sharpness, yaw, detector_model, created_at, updated_at
        FROM faces WHERE id = $id;
        UPDATE faces SET box_x = box_x + (0.2 * box_w) WHERE id = $id;
        """,
        ("$id", answered));
    library.Execute("UPDATE face_detections SET revision_id = 'file_copy_revision_earlier' WHERE minnex_item_id = $id;", ("$id", item));
    Detect(library, runtime, item);
    FaceStageTests.Require(
        library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", answered)) == "current"
            && Math.Abs(library.Scalar<double>("SELECT box_x FROM faces WHERE id = $id;", ("$id", answered)) - boxBefore) < 0.01,
        "The answered face takes the new box although the copy's face overlapped it better.");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = 'face_found_on_a_copy';") == 0, "The copy's face without an answer goes.");
    FaceStageTests.Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", answered)) == "set_aside", "The answer stays with the face shown.");
    Console.WriteLine("detect_faces keeps face ids and answers when it detects again.");
  }

  private static void ReadingFacesGivesEveryReadableFaceItsAttributes(string repoRoot, IReadOnlyList<ReferencePicture> reference, ModelRuntime runtime)
  {
    using var library = new FaceTestLibrary();
    var items = Seed(repoRoot, library, reference);
    var ids = items.Select(entry => entry.MinnexItemId).ToArray();
    Detect(library, runtime, ids);
    var workItems = ids.Select((id, index) => new PipelineWorkItem($"item_{index}", index, null, null, id)).ToList();
    var watch = Stopwatch.StartNew();
    var results = PipelineEngineTestSupport.RunLaneBatch(new ReadFacesStageExecutor(library.Path, runtime), library.Path, "job_faces", "subtask_read", FaceStageContracts.ReadFacesStageId, workItems, default);
    watch.Stop();
    FaceStageTests.Require(results.All(result => result.Result.Success), "read_faces completes every minnex item.");
    var readable = library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE detection_source = 'auto' AND state = 'current' AND px >= 40 * pixel_scale;");
    var read = library.Rows("SELECT expression || '|' || age || '|' || eyewear || '|' || expression_p || '|' || age_p || '|' || eyewear_p FROM face_attributes;");
    FaceStageTests.Require(read.Count == readable, $"Every face of 40 px or more is read ({read.Count} of {readable}).");
    foreach (var row in read)
    {
      var parts = row.Split('|');
      FaceStageTests.Require(parts[0] is "smiling" or "neutral" && parts[1] is "baby" or "toddler" or "child" or "teen" or "adult" or "middle" or "senior" && parts[2] is "glasses" or "sunglasses" or "none", "Each attribute is one of its values.");
      FaceStageTests.Require(parts.Skip(3).All(value => double.Parse(value, System.Globalization.CultureInfo.InvariantCulture) is > 0 and <= 1), "Each value comes with its probability.");
    }

    var landmarker = runtime.Registry.Status(ModelCatalog.FaceLandmarkerId).State != ModelInstallState.NotInstalled;
    var expressions = library.Rows("SELECT e.state FROM face_expressions AS e JOIN faces AS f ON f.id = e.face_id WHERE f.px >= 40 * f.pixel_scale;");
    if (landmarker)
    {
      FaceStageTests.Require(library.Rows("SELECT DISTINCT expression_state FROM face_readings;").SequenceEqual(new[] { "read" }), "The landmarker reads the expressions of every minnex item.");
      FaceStageTests.Require(expressions.Count == readable && library.Scalar<long>("SELECT COUNT(*) FROM face_expressions;") == readable, $"Every face of 40 px or more, and no other, has an expression reading or is not fitted ({expressions.Count} of {readable}).");
      // Small and turned faces in these group pictures are not fitted, as MediaPipe fits none of them either.
      FaceStageTests.Require(expressions.Count(state => state == "read") >= readable * 0.5, "Most public faces of 40 px or more are fitted.");
    }
    else
    {
      FaceStageTests.Require(library.Rows("SELECT DISTINCT expression_state FROM face_readings;").SequenceEqual(new[] { "not_enabled" }) && expressions.Count == 0, "Without the landmarker expressions are recorded as not enabled, never guessed.");
    }

    Console.WriteLine($"read_faces: {read.Count} faces read in {watch.Elapsed.TotalSeconds:F1} s ({string.Join(", ", read.Select(row => row.Split('|')[1]).GroupBy(age => age).OrderByDescending(group => group.Count()).Select(group => $"{group.Key} {group.Count()}"))}); expressions {expressions.Count(state => state == "read")} read, {expressions.Count(state => state != "read")} not fitted.");
  }

  /// <summary>
  /// A fold moves an answer from a face found on another file to the face shown while detection reads the picture
  /// again: the detection gives the ids from the faces and answers the photo has when it writes, so the answer stays
  /// on the face detection finds, and the other file's face without an answer goes.
  /// </summary>
  private static void AnAnswerThatMovesWhileThePictureIsReadStaysWithItsFace(string repoRoot, IReadOnlyList<ReferencePicture> reference, ModelRuntime runtime)
  {
    using var library = new FaceTestLibrary();
    var picture = reference.First(entry => entry.Faces.Count >= 2 && entry.Tier is null);
    var item = Seed(repoRoot, library, new[] { picture })[0].MinnexItemId;
    Detect(library, runtime, item);
    var shown = library.Rows("SELECT id FROM faces WHERE minnex_item_id = $id AND state = 'current' ORDER BY id;", ("$id", item)).First();

    // The same face found on another file of the photo, answered there; the photo is detected again by other models.
    library.Execute(
        """
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, picture_width, picture_height,
                           pixel_scale, px, score, sharpness, yaw, detector_model, created_at, updated_at)
        SELECT 'face_found_on_a_copy', minnex_item_id, 'file_copy_copy', 'file_copy_revision_copy', 'auto', 'current', box_x, box_y, box_w, box_h, picture_width,
               picture_height, pixel_scale, px, score, sharpness, yaw, detector_model, created_at, updated_at
        FROM faces WHERE id = $id;
        INSERT INTO face_answers (face_id, answer, change_id) VALUES ('face_found_on_a_copy', 'set_aside', 'intent_change_seed');
        UPDATE face_detections SET detector_model = 'an older detector' WHERE minnex_item_id = $item;
        """,
        ("$id", shown),
        ("$item", item));

    var context = new StageLaneContext(library.Path, "job_faces", "subtask_detect", FaceStageContracts.DetectFacesStageId, PipelineExecutionClass.StreamingItemWorker, default, LaneIndex: 0, ReportIoSample: (_, _) => { });
    using var lane = new DetectFacesStageExecutor(library.Path, runtime).OpenLane(context);
    var commit = lane.ExecuteBatch(new[] { new PipelineWorkItem("item_0", 0, null, null, item) }, default);

    // While the picture was read, the fold moved the answer to the face shown.
    FaceCopyFoldTests.Fold(library, item);
    FaceStageTests.Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", shown)) == "set_aside", "The fold moved the answer to the face shown.");

    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      commit(command);
      transaction.Commit();
    }

    FaceStageTests.Require(
        library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", shown)) == "current"
            && library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", shown)) == "set_aside",
        "The answered face is the face detection found, with its answer.");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = 'face_found_on_a_copy';") == 0, "The other file's face, without an answer now, goes.");
    FaceStageTests.Require(
        library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE minnex_item_id = $id AND state = 'current';", ("$id", item)) == picture.Faces.Count,
        "Every face is found once.");
    Console.WriteLine("detect_faces gives ids from the answers the photo has when it writes.");
  }

  private static IReadOnlyList<StageItemResult> Detect(FaceTestLibrary library, ModelRuntime runtime, params string[] minnexItemIds)
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"item_{index}", index, null, null, id)).ToList();
    return PipelineEngineTestSupport.RunLaneBatch(new DetectFacesStageExecutor(library.Path, runtime), library.Path, "job_faces", "subtask_detect", FaceStageContracts.DetectFacesStageId, items, default);
  }

  /// <summary>
  /// A minnex item per reference picture whose shown revision has the picture as its large tier: the
  /// 1,024 px tier the thumbnail stage stores for a large original, or the original itself when it is
  /// smaller than the tier. Its resolution gives the original's size.
  /// </summary>
  private static List<(ReferencePicture Picture, string MinnexItemId)> Seed(string repoRoot, FaceTestLibrary library, IEnumerable<ReferencePicture> pictures)
  {
    var seeded = new List<(ReferencePicture, string)>();
    var tiers = Path.Combine(library.Root, "tiers");
    Directory.CreateDirectory(tiers);
    var index = 0;
    foreach (var picture in pictures)
    {
      var source = Path.Combine(repoRoot, "testdata", "corpora", picture.Source);
      string tierPath;
      if (picture.Tier is null)
      {
        tierPath = source;
      }
      else
      {
        tierPath = Path.Combine(tiers, $"tier_{index}.jpg");
        File.WriteAllBytes(tierPath, FaceTests.LargeTierJpeg(source));
      }

      FaceStageTests.Require(Convert.ToHexStringLower(MD5.HashData(PhotoPixels.Face(tierPath).Rgb)) == picture.RgbMd5, $"{picture.Source} must decode to the reference's pixels.");

      int originalWidth;
      int originalHeight;
      using (var original = Image.NewFromFile(source))
      using (var upright = original.Autorot())
      {
        originalWidth = upright.Width;
        originalHeight = upright.Height;
      }

      var minnexItemId = library.AddItem($"ref{index}");
      var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));
      library.Execute(
          """
          INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
                                           decode_path, encode_path, quality, settings, source_lineage, content_sha256)
          VALUES ($id, $revision, 'large', $path, $width, $height, $size, 'jpeg', '2026-09-29T10:00:00.000Z', 'derived_thumbnail',
                  'libvips-still', 'libvips-jpeg', 88, '{}', '{}', NULL);
          """,
          ("$id", $"{revision}_large"),
          ("$revision", revision),
          ("$path", tierPath),
          ("$width", picture.Width),
          ("$height", picture.Height),
          ("$size", new FileInfo(tierPath).Length));
      library.Execute(
          """
          INSERT INTO file_copy_resolutions (revision_id, width, height, display_name, resolution_version, resolved_at)
          VALUES ($revision, $width, $height, $name, 'test', '2026-09-29T10:00:00.000Z');
          """,
          ("$revision", revision),
          ("$width", originalWidth),
          ("$height", originalHeight),
          ("$name", Path.GetFileName(source)));
      seeded.Add((picture, minnexItemId));
      index++;
    }

    return seeded;
  }

  internal sealed record ReferenceFace(float[] Rect, double Score, int Px, double Sharpness, double Yaw, sbyte[] Embedding);

  internal sealed record ReferencePicture(string Source, string? Tier, int Width, int Height, string RgbMd5, IReadOnlyList<ReferenceFace> Faces);

  private static IReadOnlyList<ReferencePicture> LoadReference(string repoRoot)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, ReferencePath)));
    return document.RootElement.GetProperty("pictures").EnumerateArray().Select(entry => new ReferencePicture(
        entry.GetProperty("source").GetString()!,
        entry.GetProperty("tier").ValueKind == JsonValueKind.String ? entry.GetProperty("tier").GetString() : null,
        entry.GetProperty("width").GetInt32(),
        entry.GetProperty("height").GetInt32(),
        entry.GetProperty("rgb_md5").GetString()!,
        entry.GetProperty("faces").EnumerateArray().Select(face => new ReferenceFace(
            face.GetProperty("rect").EnumerateArray().Select(value => value.GetSingle()).ToArray(),
            face.GetProperty("score").GetDouble(),
            face.GetProperty("px").GetInt32(),
            face.GetProperty("sharpness").GetDouble(),
            face.GetProperty("yaw").GetDouble(),
            Convert.FromBase64String(face.GetProperty("embedding").GetString()!).Select(value => unchecked((sbyte)value)).ToArray())).ToList())).ToList();
  }
}
