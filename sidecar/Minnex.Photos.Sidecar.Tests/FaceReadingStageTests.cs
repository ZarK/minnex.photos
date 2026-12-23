using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The face readings in the library: the stored reading of each face, the pixels and the geometry the
/// reader is built from, stack covers that follow readings as they arrive, the person signal of the
/// sensitive assessment from face detection, and, with the models, the translation refusing what it
/// does not know, read_faces choosing a stack's cover, detection assessing a minnex item again, and one read_faces stage
/// asking the model lane with each job's own priority.
/// </summary>
internal static class FaceReadingStageTests
{
  /// <summary>A public LFW face MediaPipe reads with both eyes closed, and one it reads with open eyes and a smile.</summary>
  private const string ClosedEyesPicture = "faces/photos/lfw/Allison_Searing/Allison_Searing_0001.jpg";
  private const string OpenEyesPicture = "faces/photos/lfw/Adolfo_Rodriguez_Saa/Adolfo_Rodriguez_Saa_0001.jpg";

  public static void Run()
  {
    ReadingsRoundHalfToEven();
    CropsCutAtWholePixelsAndBlackPastThePicture();
    NearestRotationDropsScaleAndReflection();
    StoredFacesFollowTheReadingStage();
    CoversFollowReadingsAsTheyArrive();
    PersonSignalFollowsFaceDetection();
    ReadFacesPersistsContinuousAgePassesLandmarksAndUpgradesV1Rows();
    ReadFacesTier2HeadSingleBatchVisionMergeAndStaleModelSwitching();
    Console.WriteLine("Face reading stage tests passed.");
  }

  /// <summary>The checks that need the pinned face models (the landmarker, and YuNet with AuraFace for detection).</summary>
  public static void RunWithModels(string repoRoot, ModelRuntime runtime)
  {
    var bundle = FaceLandmarkerModel.ReadBundle(runtime.Registry.Verify(ModelCatalog.FaceLandmarkerId));
    TranslationRefusesAnOperationItDoesNotKnow(bundle[FaceLandmarkerModel.DetectorEntry]);
    TranslationRefusesAGraphOffItsPin(bundle[FaceLandmarkerModel.DetectorEntry]);
    ReadingFacesTakesALandmarkerInstalledLater(runtime.Registry.Verify(ModelCatalog.FaceLandmarkerId).PathOf(ModelFileRole.Model));
    if (!DetectFacesStageExecutor.IsInstalled(runtime))
    {
      TestGroups.Skip("FaceReadingStageTests: checks with detection", "the face detector and recognizer model packs");
      return;
    }

    ReadingFacesChoosesTheStackCover(repoRoot, runtime);
    DetectingFacesAssessesAgain(repoRoot, runtime);
    ReadingFacesAsksWithEachJobsPriority(repoRoot, runtime.Registry, runtime.Options.ImageModelId);
    Console.WriteLine("Face reading stage checks with the models passed.");
  }

  /// <summary>Stored readings are whole percents and degrees, rounded half to even as the readings were measured.</summary>
  private static void ReadingsRoundHalfToEven()
  {
    var reading = new FaceExpression(new[] { 2.5, 3.5, -2.5, 49.4999, 50.5, -0.5, 0.51 }).Reading;
    Require(reading == new ExpressionReading(2, 4, -2, 49, 50, 0, 1), $"Readings round half to even: {reading}.");
    Require(FaceExpression.NotFitted.Reading is null && !FaceExpression.NotFitted.Fitted, "A face that was not fitted has no reading.");
  }

  /// <summary>
  /// The crop is cut at whole pixels toward zero, black where it runs past the picture, and resized only
  /// when it is not 320 px: a crop of 320 px is the picture's own pixels.
  /// </summary>
  private static void CropsCutAtWholePixelsAndBlackPastThePicture()
  {
    Require(ExpressionCrop.RectangleOf(new FaceBox(0.103, 0.5, 0.2, 0.1), 100, 50) == new PixelRectangle(-9, 5, 30, 45), "A crop edge is cut toward zero: -9.7 is -9, 30.3 is 30.");
    var rgb = new byte[320 * 320 * 3];
    for (var index = 0; index < rgb.Length; index++)
    {
      rgb[index] = (byte)((index * 7) % 251);
    }

    var picture = new FacePicture(320, 320, rgb);
    Require(ExpressionCrop.Cut(picture, new PixelRectangle(0, 0, 320, 320)).AsSpan().SequenceEqual(rgb), "A 320 px crop inside the picture is its pixels.");
    var shifted = ExpressionCrop.Cut(picture, new PixelRectangle(-160, 0, 160, 320));
    var blackLeft = true;
    var pictureRight = true;
    for (var y = 0; y < 320; y++)
    {
      blackLeft &= shifted.AsSpan(y * 960, 480).IndexOfAnyExcept((byte)0) < 0;
      pictureRight &= shifted.AsSpan((y * 960) + 480, 480).SequenceEqual(rgb.AsSpan(y * 960, 480));
    }

    Require(blackLeft && pictureRight, "Past the picture's left edge the crop is black; the rest is the picture.");
    var gray = new FacePicture(640, 480, Enumerable.Repeat((byte)100, 640 * 480 * 3).ToArray());
    Require(ExpressionCrop.Cut(gray, new PixelRectangle(0, -80, 640, 560)).Skip(320 * 3 * 81).Take(320 * 3 * 150).All(value => value == 100), "Shrinking an even picture keeps its value.");
    Require(ExpressionCrop.Cut(gray, new PixelRectangle(700, 0, 900, 200)).All(value => value == 0), "A crop past the picture is black.");
  }

  /// <summary>The pose's rotation: the SVD gives back the matrix, scale drops out, and a reflection becomes the nearest rotation.</summary>
  private static void NearestRotationDropsScaleAndReflection()
  {
    var rotation = Rotation(20, -35, 50);
    var scaled = rotation.Select(value => value * 2.5).ToArray();
    Require(Max(FaceGeometry.NearestRotation(scaled), rotation) < 1e-12, "The rotation of a scaled rotation is the rotation.");
    var reflected = Multiply(rotation, new double[] { 3, 0, 0, 0, 2, 0, 0, 0, -1 });
    Require(Max(FaceGeometry.NearestRotation(reflected), rotation) < 1e-12, "A reflection loses its least direction's sign.");
    var random = new Random(29);
    for (var trial = 0; trial < 50; trial++)
    {
      var matrix = Enumerable.Range(0, 9).Select(_ => (random.NextDouble() * 2) - 1).ToArray();
      var (u, singular, v) = FaceGeometry.Svd3(matrix);
      var product = Multiply(Multiply(u, new[] { singular[0], 0, 0, 0, singular[1], 0, 0, 0, singular[2] }), Transpose(v));
      Require(Max(product, matrix) < 1e-12 && singular[0] >= singular[1] && singular[1] >= singular[2] && singular[2] >= 0, "U S V^T gives the matrix back, largest singular value first.");
      Require(Max(Multiply(Transpose(u), u), Identity) < 1e-12 && Max(Multiply(Transpose(v), v), Identity) < 1e-12, "U and V are orthonormal.");
    }
  }

  /// <summary>
  /// Stack faces read their state from the reading stage: not processed until the stage read the faces of the
  /// current detection, then read or not fitted; a minnex item without a detection has unknown faces; a face under
  /// 40 px is never read.
  /// </summary>
  private static void StoredFacesFollowTheReadingStage()
  {
    using var library = new FaceTestLibrary();
    var read = library.AddItem("read");
    var none = library.AddItem("none");
    var small = library.AddItem("small");
    var face = library.AddFace(read, new sbyte[512]);
    library.AddFace(small, new sbyte[512], px: 30);
    IReadOnlyDictionary<string, IReadOnlyList<StackFace>> Faces()
    {
      using var connection = library.Open();
      return StoredItemReadings.FacesOf(connection, new[] { read, none, small });
    }

    var before = Faces();
    Require(!before.ContainsKey(none), "A minnex item that was not detected has unknown faces.");
    Require(before[read].Single() is { State: ExpressionReadingState.NotProcessed, Readable: true } && before[read].Single().FaceId == face, "A face is not processed before the reading stage read it.");
    Require(before[small].Single().Readable == false, "A face of 30 px is not read, so it is never a main face.");

    WriteReading(library, read, "2026-09-29T10:00:00.000Z", ReadFacesStageExecutor.ExpressionRead, (face, new ExpressionReading(80, 70, 10, 5, -20, 3, 4)));
    Require(Faces()[read].Single() is { State: ExpressionReadingState.Read, Expression: { BlinkLeft: 80, Tilt: 4 } }, "A read face gives its seven values.");
    library.Execute("UPDATE face_expressions SET state = 'not_fitted', blink_left = NULL, blink_right = NULL, smile = NULL, sideways = NULL, up = NULL, turn = NULL, tilt = NULL;");
    Require(Faces()[read].Single() is { State: ExpressionReadingState.NotFitted, Expression: null }, "A face the landmarker could not fit is processed and not fitted.");
    library.Execute("UPDATE face_readings SET detected_at = '2026-09-28T10:00:00.000Z';");
    Require(Faces()[read].Single().State == ExpressionReadingState.NotProcessed, "Readings of an earlier detection do not count.");
    library.Execute("UPDATE face_readings SET detected_at = '2026-09-29T10:00:00.000Z', expression_state = 'not_enabled';");
    Require(Faces()[read].Single().State == ExpressionReadingState.NotProcessed, "Without the landmarker faces are not processed.");
  }

  /// <summary>
  /// A stack's cover follows the readings of its members as they arrive: without readings the look chooses; once
  /// every main face is read, the frame with open eyes shows the stack and the tallies count the closed eyes.
  /// </summary>
  private static void CoversFollowReadingsAsTheyArrive()
  {
    using var library = new FaceTestLibrary();
    var closed = library.AddItem("a");
    var open = library.AddItem("b");
    var closedFace = library.AddFace(closed, new sbyte[512]);
    var openFace = library.AddFace(open, new sbyte[512]);
    library.Execute(
        """
        INSERT INTO stacks (id, cover_minnex_item_id, cover_by, member_count, device_label, first_captured_at, last_captured_at, found_at)
        VALUES (1, $closed, 'look', 2, 'Camera', '2026-09-29T10:00:00', '2026-09-29T10:00:01', '2026-09-29T10:00:02.000Z');
        INSERT INTO stack_members (minnex_item_id, stack_id, position, cover_score) VALUES ($closed, 1, 0, 2), ($open, 1, 1, 1);
        """,
        ("$closed", closed),
        ("$open", open));
    var readings = new StoredItemReadings(new ReferenceStatisticsStore());
    IReadOnlyList<string> Refresh()
    {
      using var connection = library.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var changed = StackSweep.RefreshCovers(command, new long[] { 1 }, readings);
      transaction.Commit();
      return changed;
    }

    Refresh();
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == $"{closed}|look", "Before the faces are read, the look chooses.");
    Require(library.Rows("SELECT main_faces || read_faces FROM stack_members;").All(tally => tally == "10"), "Each frame has a main face that is not read yet.");
    Require(Refresh().Count == 0, "Choosing again from the same readings changes nothing.");
    WriteReading(library, closed, "2026-09-29T10:00:00.000Z", ReadFacesStageExecutor.ExpressionRead, (closedFace, new ExpressionReading(90, 85, 10, 8, -10, 2, 4)));
    Require(Refresh().SequenceEqual(new[] { closed }) && library.Scalar<string>("SELECT cover_by FROM stacks;") == "look", "One frame read: no face score yet, but its tally counts the closed eyes.");
    WriteReading(library, open, "2026-09-29T10:00:00.000Z", ReadFacesStageExecutor.ExpressionRead, (openFace, new ExpressionReading(5, 6, 70, 8, -10, 2, 4)));
    var changed = Refresh();
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == $"{open}|faces", "With every face read, the frame with open eyes shows the stack.");
    Require(changed.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(new[] { closed, open }.OrderBy(id => id, StringComparer.Ordinal)), "Both frames changed: the cover moved.");
    Require(library.Rows("SELECT minnex_item_id || ':' || main_faces || read_faces || closed_eyes || smiling || at_camera FROM stack_members ORDER BY position;").SequenceEqual(new[] { $"{closed}:11101", $"{open}:11011" }), "The tallies count main faces, read faces, closed eyes, smiles and faces to the camera.");
    using (var connection = library.Open())
    {
      var view = CopiesQueries.StackView(connection, open);
      Require(view["members"]!.AsArray().All(member => member!["tally"]!["processed"]!.GetValue<bool>()), "The stack view says the frames' faces are read.");
      Require(view["mainFaces"]!.AsArray().Select(node => node!.GetValue<string>()).SequenceEqual(new[] { openFace }), "The stack view names the minnex item's main faces.");
    }

    // A member whose faces are not detected yet may hold the best face: the look chooses until they are known.
    var later = library.AddItem("c");
    library.Execute(
        "INSERT INTO stack_members (minnex_item_id, stack_id, position, cover_score) VALUES ($later, 1, 2, 0); UPDATE stacks SET member_count = 3;",
        ("$later", later));
    Refresh();
    Require(library.Scalar<string>("SELECT cover_by FROM stacks;") == "look", "A member whose faces are not detected yet keeps the stack from a face score.");
    library.Execute(
        """
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detector_model, embedding_model, detected_at)
        SELECT id, shown_revision_id, 'no_faces', 0, $detector, $embedding, '2026-09-29T10:00:00.000Z' FROM minnex_items WHERE id = $id;
        """,
        ("$id", later),
        ("$detector", DetectFacesStageExecutor.DetectorModelId),
        ("$embedding", DetectFacesStageExecutor.EmbeddingModelId));
    WriteReading(library, later, "2026-09-29T10:00:00.000Z", ReadFacesStageExecutor.ExpressionRead);
    Refresh();
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == $"{open}|faces", "Once it is known to have no face, the faces choose again.");
  }

  /// <summary>
  /// The person signal reads face detection of the shown revision while face detection is enabled: faces, none,
  /// failed, and pending until the shown revision is detected; the keywords alone when it is not enabled.
  /// </summary>
  private static void PersonSignalFollowsFaceDetection()
  {
    using var library = new FaceTestLibrary();
    var faces = library.AddItem("faces");
    var none = library.AddItem("none");
    var pending = library.AddItem("pending");
    var earlier = library.AddItem("earlier");
    var failed = library.AddItem("failed");
    library.AddFace(faces, new sbyte[512]);
    foreach (var (item, state, revision) in new[] { (none, "no_faces", (string?)null), (earlier, "detected", "file_copy_revision_of_another_picture"), (failed, "failed", null) })
    {
      library.Execute(
          """
          INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at)
          SELECT id, COALESCE($revision, shown_revision_id), $state, $count, '2026-09-29T10:00:00.000Z' FROM minnex_items WHERE id = $id;
          """,
          ("$id", item),
          ("$revision", revision),
          ("$state", state),
          ("$count", state == "detected" ? 1 : 0));
    }

    var ids = new[] { faces, none, pending, earlier, failed };
    using var connection = library.Open();
    var enabled = new CopiesAiItemSignals(() => true).Read(connection, null, ids);
    Require(enabled[faces].Faces == FaceDetectionState.Faces && enabled[none].Faces == FaceDetectionState.NoFaces && enabled[failed].Faces == FaceDetectionState.Failed, "Detected faces, none and a failed detection are the item's face state.");
    Require(enabled[pending].Faces == FaceDetectionState.Pending && enabled[earlier].Faces == FaceDetectionState.Pending, $"An item whose shown revision was not detected is pending: {enabled[pending].Faces}, {enabled[earlier].Faces}.");
    Require(new CopiesAiItemSignals(() => false).Read(connection, null, ids).Values.All(signal => signal.Faces == FaceDetectionState.NotEnabled), "Without face detection the person signal is the keywords alone.");
  }

  /// <summary>
  /// Verifies that <see cref="ReadFacesStageExecutor"/> reads 5-point landmarks from <c>faces</c>, deskews crops via
  /// <see cref="FaceAttributeTarget"/>, persists <c>age_est</c>/<c>age_sd</c>/<c>age_probs</c> and the <c>/v2</c> model
  /// tag, upgrades legacy <c>face_attributes</c> schemas via <c>EnsureColumns</c>, and incrementally re-reads <c>v1</c> rows.
  /// </summary>
  private static void ReadFacesPersistsContinuousAgePassesLandmarksAndUpgradesV1Rows()
  {
    using var library = new FaceTestLibrary();

    // 1. Verify additive EnsureColumns upgrades a legacy face_attributes table lacking v2 columns.
    library.Execute("""
        DROP TABLE face_attributes;
        CREATE TABLE face_attributes (
                face_id TEXT PRIMARY KEY,
                model TEXT NOT NULL,
                expression TEXT NOT NULL,
                expression_p REAL NOT NULL,
                age TEXT NOT NULL,
                age_p REAL NOT NULL,
                eyewear TEXT NOT NULL,
                eyewear_p REAL NOT NULL,
                read_at TEXT NOT NULL
        ) WITHOUT ROWID;
        """);
    DatabaseBootstrap.Run(library.Path, null);
    var cols = library.Rows("SELECT name FROM pragma_table_info('face_attributes') ORDER BY cid;");
    Require(cols.Contains("age_est") && cols.Contains("age_sd") && cols.Contains("age_probs"),
        $"FaceSchema.EnsureColumns must add age_est, age_sd, age_probs; got [{string.Join(", ", cols)}].");

    // 2. Write a synthetic textured JPEG tier so rotated vs unrotated crops differ deterministically.
    var tiersDir = Directory.CreateDirectory(Path.Combine(library.Root, "tiers")).FullName;
    var tierPath = Path.Combine(tiersDir, "textured.jpg");
    var width = 200;
    var height = 200;
    var rgb = new byte[width * height * 3];
    for (var y = 0; y < height; y++)
    {
      for (var x = 0; x < width; x++)
      {
        var i = ((y * width) + x) * 3;
        rgb[i] = (byte)(x < 100 ? 220 : 30);
        rgb[i + 1] = (byte)(y < 100 ? 200 : 40);
        rgb[i + 2] = (byte)((x + y) % 256);
      }
    }

    using (var img = NetVips.Image.NewFromMemory(rgb, width, height, 3, NetVips.Enums.BandFormat.Uchar))
    {
      img.Jpegsave(tierPath, q: 95);
    }

    var item = library.AddItem("tilted");
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));
    library.Execute(
        """
        INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
                                         decode_path, encode_path, quality, settings, source_lineage, content_sha256)
        VALUES ($id, $revision, 'large', $path, $width, $height, $size, 'jpeg', '2026-09-29T10:00:00.000Z', 'derived_thumbnail',
                'libvips-still', 'libvips-jpeg', 95, '{}', '{}', NULL);
        """,
        ("$id", $"{revision}_large"),
        ("$revision", revision),
        ("$path", tierPath),
        ("$width", width),
        ("$height", height),
        ("$size", new FileInfo(tierPath).Length));

    var faceId = library.AddFace(item, new sbyte[512], px: 80);
    var tiltedLandmarks = new float[] { 0.40f, 0.42f, 0.60f, 0.56f, 0.50f, 0.50f, 0.42f, 0.60f, 0.58f, 0.70f };
    library.Execute(
        "UPDATE faces SET box_x = 0.5, box_y = 0.5, box_w = 0.4, box_h = 0.4, landmarks = $lm WHERE id = $fid;",
        ("$lm", FaceRecords.LandmarkBlob(tiltedLandmarks)),
        ("$fid", faceId));

    // Seed an existing v1 face_readings + v1 face_attributes row (NULL age_est/age_sd/age_probs).
    library.Execute(
        """
        INSERT INTO face_readings (minnex_item_id, revision_id, detected_at, attributes_state, attributes_model, expression_state, read_at)
        VALUES ($item, $rev, '2026-09-29T10:00:00.000Z', 'read', 'fake-siglip', 'not_enabled', '2026-09-29T10:01:00.000Z');
        INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, eyewear, eyewear_p, read_at)
        VALUES ($fid, 'fake-siglip', 'neutral', 0.8, 'child', 0.7, 'none', 0.9, '2026-09-29T10:01:00.000Z');
        """,
        ("$item", item),
        ("$rev", revision),
        ("$fid", faceId));

    // Confirm StaleAttributeItems identifies the v1 row cleanly via covering index seek.
    using (var readConn = library.Open())
    {
      var stale = ReadFacesStageExecutor.StaleAttributeItems(readConn, ReadFacesStageExecutor.ExpectedAttributesModel("fake-siglip"));
      Require(stale.SequenceEqual(new[] { item }, StringComparer.Ordinal), $"Expected v1 item in StaleAttributeItems; got [{string.Join(", ", stale)}].");
    }

    // Run ReadFacesStageExecutor with a deterministic fake encoder that records received crops.
    var encoder = new RecordingAgeBandEncoder("fake-siglip", targetBand: "3-5");
    var modelsRoot = Directory.CreateDirectory(Path.Combine(library.Root, "models")).FullName;
    using var runtime = new ModelRuntime(new ModelRuntimeOptions(modelsRoot, "cpu", "fake-siglip", TimeSpan.FromMinutes(1), 0));
    var stage = new ReadFacesStageExecutor(library.Path, runtime)
    {
      AttributeEncoderFactory = () => encoder,
    };

    var results = Run(library, stage, FaceStageContracts.ReadFacesStageId, item);
    Require(results.Single().Result.Success, $"read_faces should upgrade v1 row cleanly: {Failures(results)}");
    Require(encoder.ReceivedCrops.Count == 1, "v1 row must be re-read when reader version advances to /v3.");

    // Prove landmark deskewing ran: received crop matches deskewed crop and differs from unrotated box crop.
    var decoded = PhotoPixels.Face(tierPath);
    var unrotated = FaceAttributeReader.Crop(decoded, new FaceBox(0.5, 0.5, 0.4, 0.4));
    var expectedDeskewed = FaceAttributeReader.Crop(decoded, new FaceBox(0.5, 0.5, 0.4, 0.4), tiltedLandmarks);
    Require(encoder.ReceivedCrops[0].Rgb.SequenceEqual(expectedDeskewed.Rgb), "ReadFacesStageExecutor must pass 5-point landmarks so crops are deskewed.");
    Require(!encoder.ReceivedCrops[0].Rgb.SequenceEqual(unrotated.Rgb), "Tilted synthetic face must yield visibly distinct deskewed crop pixels.");

    // Verify persisted v2 face_attributes and face_readings.
    using (var conn = library.Open())
    using (var cmd = conn.CreateCommand())
    {
      cmd.CommandText = "SELECT model, age, age_p, age_est, age_sd, age_probs FROM face_attributes WHERE face_id = $fid;";
      cmd.Parameters.AddWithValue("$fid", faceId);
      using var r = cmd.ExecuteReader();
      Require(r.Read(), "Upgraded face_attributes row must exist.");
      Require(r.GetString(0) == "fake-siglip/v3", $"Expected model fake-siglip/v3; got {r.GetString(0)}.");
      Require(r.GetString(1) == "child", $"Expected rolled-up coarse age 'child'; got {r.GetString(1)}.");
      Require(r.GetDouble(2) > 0.5, $"Expected strong rolled-up age_p; got {r.GetDouble(2)}.");
      Require(!r.IsDBNull(3) && r.GetDouble(3) is > 3.0 and < 7.0, $"Expected age_est near 4.5 for 3-5 band; got {(r.IsDBNull(3) ? "NULL" : r.GetDouble(3))}.");
      Require(!r.IsDBNull(4) && r.GetDouble(4) > 0.5, $"Expected positive finite age_sd; got {(r.IsDBNull(4) ? "NULL" : r.GetDouble(4))}.");
      Require(!r.IsDBNull(5), "age_probs BLOB must be persisted.");
      var blob = (byte[])r.GetValue(5);
      Require(blob.Length == 13, $"Expected 13-byte quantized age_probs; got {blob.Length}.");
      var dequantized = FaceAttributeReader.DequantizeAgeProbs(blob);
      var peakBand = Array.IndexOf(dequantized, dequantized.Max());
      Require(FaceAttributeLabels.AgeBands[peakBand].Value == "3-5", $"Expected peak band '3-5'; got {FaceAttributeLabels.AgeBands[peakBand].Value}.");
    }

    Require(library.Scalar<string>("SELECT attributes_model FROM face_readings WHERE minnex_item_id = $id;", ("$id", item)) == "fake-siglip/v3",
        "face_readings.attributes_model must record /v3.");

    // Re-running on an already-upgraded v3 item skips inference and StaleAttributeItems returns empty.
    var rerun = Run(library, stage, FaceStageContracts.ReadFacesStageId, item);
    Require(rerun.Single().Result.Success && encoder.ReceivedCrops.Count == 1, "Already-upgraded v3 row must not re-run inference.");
    using (var readConn = library.Open())
    {
      Require(ReadFacesStageExecutor.StaleAttributeItems(readConn, "fake-siglip/v3").Count == 0, "Upgraded v3 row must no longer appear stale.");
    }
  }

  private static void ReadFacesTier2HeadSingleBatchVisionMergeAndStaleModelSwitching()
  {
    using var library = new FaceTestLibrary();
    var tiersDir = Directory.CreateDirectory(Path.Combine(library.Root, "tiers_t2")).FullName;
    var tierPath = Path.Combine(tiersDir, "two_faces.jpg");
    var rgb = new byte[200 * 200 * 3];
    for (var i = 0; i < rgb.Length; i++) rgb[i] = (byte)((i * 37) % 256);
    using (var img = NetVips.Image.NewFromMemory(rgb, 200, 200, 3, NetVips.Enums.BandFormat.Uchar))
    {
      img.Jpegsave(tierPath, q: 95);
    }

    var item = library.AddItem("tier2_item");
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));
    library.Execute(
        """
        INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
                                         decode_path, encode_path, quality, settings, source_lineage, content_sha256)
        VALUES ($id, $revision, 'large', $path, 200, 200, $size, 'jpeg', '2026-09-29T10:00:00.000Z', 'derived_thumbnail',
                'libvips-still', 'libvips-jpeg', 95, '{}', '{}', NULL);
        """,
        ("$id", $"{revision}_large"),
        ("$revision", revision),
        ("$path", tierPath),
        ("$size", new FileInfo(tierPath).Length));

    var auraVec = new sbyte[512];
    auraVec[0] = 127;
    var face1 = library.AddFace(item, auraVec, px: 80, x: 0.3);
    var face2 = library.AddFace(item, new sbyte[512], px: 80, x: 0.7);
    // Delete face2's embedding to prove absent AuraFace embedding passes null cleanly (zero-filled by FaceAgeHeadEstimator).
    library.Execute("DELETE FROM face_embeddings WHERE face_ordinal = (SELECT ordinal FROM faces WHERE id = $fid);", ("$fid", face2));

    var modelsRoot = Directory.CreateDirectory(Path.Combine(library.Root, "models_t2")).FullName;
    using var runtime = new ModelRuntime(new ModelRuntimeOptions(modelsRoot, "cpu", "fake-siglip", TimeSpan.FromMinutes(1), 0));

    // 1. Tier 2 head-v2 mode: single batched SigLIP2 EmbedImages call for 2 faces x 2 scales (4 crops), passes AuraFace embedding for face1 and null for face2.
    var encoder = new BatchCountingEncoder("fake-siglip");
    IReadOnlyList<FaceAgeHeadInput>? capturedHeadInputs = null;
    var headStage = new ReadFacesStageExecutor(library.Path, runtime)
    {
      AttributeEncoderFactory = () => encoder,
      AgeHeadEstimatorOverride = (inputs, _, _) =>
      {
        capturedHeadInputs = inputs;
        return [GaussianBandProjector.Project(0.5f, 0.25f), GaussianBandProjector.Project(34.0f, 2.2f)];
      },
    };
    var headRes = Run(library, headStage, FaceStageContracts.ReadFacesStageId, item);
    Require(headRes.Single().Result.Success, $"head-v2 stage must succeed: {Failures(headRes)}");
    Require(encoder.BatchCallCount == 1 && encoder.TotalCropsEmbedded == 4,
        $"head-v2 must batch 1.25x + 2.20x for 2 faces in 1 EmbedImages call (4 crops); got calls={encoder.BatchCallCount}, crops={encoder.TotalCropsEmbedded}.");
    Require(capturedHeadInputs is not null && capturedHeadInputs.Count == 2, "head-v2 must receive 2 face inputs.");
    Require(capturedHeadInputs![0].AuraFaceEmbedding is { Length: 512 } a0 && Math.Abs(a0[0] - 1.0f) < 0.01f, "face1 must receive L2-normalized AuraFace embedding from LEFT JOIN.");
    Require(capturedHeadInputs[1].AuraFaceEmbedding is null, "face2 without AuraFace row must pass null cleanly.");

    var expectedHeadModel = ReadFacesStageExecutor.ExpectedAttributesModel("fake-siglip", ModelCatalog.FaceAgeHeadId);
    Require(expectedHeadModel == "fake-siglip+minnex-face-age-head-v2/v3", $"Unexpected head model string: {expectedHeadModel}");
    Require(library.Scalar<string>("SELECT attributes_model FROM face_readings WHERE minnex_item_id = $id;", ("$id", item)) == expectedHeadModel,
        "face_readings.attributes_model must record head-v2/v3.");
    Require(library.Scalar<double>("SELECT age_est FROM face_attributes WHERE face_id = $fid;", ("$fid", face1)) is > 0.45 and < 0.55,
        "face1 age_est must persist 0.5 from head-v2.");

    // 2. Tier 2 vision-v2 mode: merges vision age reading while keeping expression/eyewear intact, persists vision-v2/v3.
    var visionEncoder = new BatchCountingEncoder("fake-siglip");
    var visionCalls = 0;
    var visionStage = new ReadFacesStageExecutor(library.Path, runtime)
    {
      AttributeEncoderFactory = () => visionEncoder,
      AgeVisionEstimatorOverride = (_, targets, _, _) =>
      {
        visionCalls++;
        Require(targets.Count == 2, "vision-v2 must receive both readable face targets.");
        return [GaussianBandProjector.Project(0.45f, 0.2f), GaussianBandProjector.Project(33.5f, 1.8f)];
      },
    };
    var visionRes = Run(library, visionStage, FaceStageContracts.ReadFacesStageId, item);
    Require(visionRes.Single().Result.Success && visionCalls == 1, $"vision-v2 must run once and upgrade head-v2 row: {Failures(visionRes)}");
    var expectedVisionModel = ReadFacesStageExecutor.ExpectedAttributesModel("fake-siglip", ModelCatalog.FaceAgeVisionId);
    Require(expectedVisionModel == "fake-siglip+minnex-face-age-vision-v2/v3", $"Unexpected vision model string: {expectedVisionModel}");
    Require(library.Scalar<string>("SELECT attributes_model FROM face_readings WHERE minnex_item_id = $id;", ("$id", item)) == expectedVisionModel,
        "face_readings.attributes_model must upgrade to vision-v2/v3.");
    Require(library.Scalar<string>("SELECT expression FROM face_attributes WHERE face_id = $fid;", ("$fid", face1)) == "smiling",
        "vision-v2 MergeInto must preserve expression reading from SigLIP 2.");

    // 3. Stale check detects mismatch between vision-v2 row and head-v2 expected model (and vice versa).
    using (var readConn = library.Open())
    {
      Require(ReadFacesStageExecutor.HasStaleAttributeItems(readConn, expectedHeadModel), "vision-v2 row must appear stale when expected model switches back to head-v2.");
      Require(!ReadFacesStageExecutor.HasStaleAttributeItems(readConn, expectedVisionModel), "vision-v2 row must not appear stale for vision-v2 expected model.");
    }

    // 4. RequestStaleIfVersionChanged catches leftover stale rows even when persisted rule version + model string already match expectedModel.
    var derivations = new EngineDerivationRequests(library.Path);
    CameraQuirkVersions.WriteRuleVersion(library.Path, ReadFacesStageExecutor.FaceAttributesRuleKey, ReadFacesStageExecutor.AttributesRuleVersion);
    library.Execute(
        """
        INSERT INTO library_settings (key, value, change_id, updated_at)
        VALUES ($key, $val, 'engine', '2026-09-29T10:00:00.000Z')
        ON CONFLICT (key) DO UPDATE SET value = excluded.value;
        """,
        ("$key", ReadFacesStageExecutor.FaceAttributesModelRuleKey),
        ("$val", $"\"{ReadFacesStageExecutor.ExpectedAttributesModel("fake-siglip")}\""));
    ReadFacesStageExecutor.RequestStaleIfVersionChanged(library.Path, "fake-siglip", derivations, registry: null);
    Require(derivations.PendingItems().Contains(item, StringComparer.Ordinal),
        "RequestStaleIfVersionChanged must still queue stale items when HasStaleAttributeItems is true even if stored rule string already matches.");

    // 5. Fusion and intent derivations include the age facet dimension so dating/born changes never leave Age facet stale.
    Require(FuseMetadataStageExecutor.Dimensions.Contains(FaceAgeFacetSource.DimensionKey, StringComparer.Ordinal),
        "FuseMetadataStageExecutor.Dimensions must include 'age' so engine capture-time fusion refreshes Age facets.");
    Require(IntentDerivationPlan.Default.For(IntentWriteKind.CaptureTime).Contains("leaves:age", StringComparer.Ordinal),
        "CaptureTime intent derivations must include leaves:age.");
    Require(IntentDerivationPlan.Default.For(IntentWriteKind.LifeDates).Contains("leaves:age", StringComparer.Ordinal),
        "LifeDates intent derivations must include leaves:age.");
  }

  private sealed class BatchCountingEncoder : IFaceAttributeEncoder
  {
    private readonly List<string> values = FaceAttributeLabels.Groups.SelectMany(group => group.Values.Select(value => value.Value)).ToList();

    public BatchCountingEncoder(string modelVersion) => ModelVersion = modelVersion;

    public string ModelVersion { get; }
    public float LogitScale => 12f;
    public int BatchCallCount { get; private set; }
    public int TotalCropsEmbedded { get; private set; }

    public IReadOnlyList<float[]> EmbedImages(IReadOnlyList<FacePicture> crops, ModelWorkPriority priority)
    {
      BatchCallCount++;
      TotalCropsEmbedded += crops.Count;
      var results = new List<float[]>(crops.Count);
      for (var i = 0; i < crops.Count; i++)
      {
        var vec = new float[values.Count];
        vec[values.IndexOf("smiling")] = 0.8f;
        vec[values.IndexOf("25-34")] = 0.6f;
        vec[values.IndexOf("none")] = 0.7f;
        results.Add(vec);
      }

      return results;
    }

    public IReadOnlyList<float[]> EmbedTexts(IReadOnlyList<string> texts)
    {
      var results = new List<float[]>(texts.Count);
      foreach (var text in texts)
      {
        var vec = new float[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
          var group = FaceAttributeLabels.Groups.First(g => g.Values.Any(v => v.Value == values[i]));
          var val = group.Values.First(v => v.Value == values[i]);
          if (val.Prompts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase)))
          {
            vec[i] = 1f;
          }
        }

        results.Add(vec);
      }

      return results;
    }
  }

  private sealed class RecordingAgeBandEncoder : IFaceAttributeEncoder
  {
    private readonly List<string> values = FaceAttributeLabels.Groups.SelectMany(group => group.Values.Select(value => value.Value)).ToList();
    private readonly string targetBand;

    public RecordingAgeBandEncoder(string modelVersion, string targetBand)
    {
      ModelVersion = modelVersion;
      this.targetBand = targetBand;
    }

    public string ModelVersion { get; }

    public float LogitScale => 12f;

    public List<FacePicture> ReceivedCrops { get; } = new();

    public IReadOnlyList<float[]> EmbedImages(IReadOnlyList<FacePicture> crops, ModelWorkPriority priority)
    {
      var results = new List<float[]>(crops.Count);
      foreach (var crop in crops)
      {
        ReceivedCrops.Add(crop);
        var vec = new float[values.Count];
        vec[values.IndexOf("smiling")] = 0.5f;
        vec[values.IndexOf(targetBand)] = 0.8f;
        vec[values.IndexOf("none")] = 0.6f;
        results.Add(vec);
      }

      return results;
    }

    public IReadOnlyList<float[]> EmbedTexts(IReadOnlyList<string> texts) =>
        texts.Select(text =>
        {
          var value = FaceAttributeLabels.Groups.SelectMany(group => group.Values).First(entry => FaceAttributeLabels.Texts(entry).Contains(text));
          var vec = new float[values.Count];
          vec[values.IndexOf(value.Value)] = 1f;
          return vec;
        }).ToList();
  }

  /// <summary>A model with an operation the translation does not support is refused, not translated around.</summary>
  private static void TranslationRefusesAnOperationItDoesNotKnow(byte[] detector)
  {
    var changed = (byte[])detector.Clone();
    var root = (int)BinaryPrimitives.ReadUInt32LittleEndian(changed);
    var codes = Field(changed, root, 1);
    var vector = codes + (int)BinaryPrimitives.ReadUInt32LittleEndian(changed.AsSpan(codes));
    var code = Enumerable.Range(0, (int)BinaryPrimitives.ReadUInt32LittleEndian(changed.AsSpan(vector)))
        .Select(index => vector + 4 + (index * 4))
        .Select(element => element + (int)BinaryPrimitives.ReadUInt32LittleEndian(changed.AsSpan(element)))
        .First(table => Field(changed, table, 0) > 0 || Field(changed, table, 3) > 0);

    // The operations that code names become SOFTMAX, which the face models never use; older files keep the
    // code in the deprecated byte, newer ones in builtin_code.
    if (Field(changed, code, 0) is var deprecated and > 0)
    {
      changed[deprecated] = 25;
    }

    if (Field(changed, code, 3) is var builtin and > 0)
    {
      BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(builtin), 25);
    }
    try
    {
      TfliteOnnxTranslator.Translate(TfliteModel.Read(changed));
      throw new InvalidOperationException("A model with SOFTMAX must not translate.");
    }
    catch (InvalidDataException ex)
    {
      Require(ex.Message.Contains("25 is not supported", StringComparison.Ordinal), $"The refusal names the operation: {ex.Message}");
    }
  }

  /// <summary>A model whose weights differ translates to another graph, which its pin refuses.</summary>
  private static void TranslationRefusesAGraphOffItsPin(byte[] detector)
  {
    var model = TfliteModel.Read(detector);
    var weights = model.Tensors.Where(tensor => tensor.Data is { Length: > 1024 }).MaxBy(tensor => tensor.Data!.Length)!.Data!;
    var at = detector.AsSpan().IndexOf(weights);
    Require(at > 0, "The weights lie in the model file.");
    Require(FaceLandmarkerModel.TranslatePinned(FaceLandmarkerModel.DetectorEntry, model, FaceLandmarkerModel.DetectorSha256).Length > 0, "The pinned model translates to its pinned graph.");
    var changed = (byte[])detector.Clone();
    changed[at + (weights.Length / 2)] ^= 1;
    try
    {
      FaceLandmarkerModel.TranslatePinned(FaceLandmarkerModel.DetectorEntry, TfliteModel.Read(changed), FaceLandmarkerModel.DetectorSha256);
      throw new InvalidOperationException("A graph off its pin must be refused.");
    }
    catch (InvalidDataException ex)
    {
      Require(ex.Message.Contains("the pinned graph has", StringComparison.Ordinal), $"The refusal names the pin: {ex.Message}");
    }
  }

  /// <summary>
  /// A read_faces stage that started without the landmarker records the expressions as not enabled and reads them
  /// from the next job on once the bundle is installed, without a restart.
  /// </summary>
  private static void ReadingFacesTakesALandmarkerInstalledLater(string bundle)
  {
    var root = Path.Combine(Path.GetTempPath(), $"minnex-landmarker-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      var registry = new ModelRegistry(root);
      using var runtime = new ModelRuntime(new ModelRuntimeOptions(root, "cpu", ModelCatalog.DefaultImageModelId, TimeSpan.FromMinutes(1), 0), registry);
      using var library = new FaceTestLibrary();
      var item = library.AddItem("later");
      var stage = new ReadFacesStageExecutor(library.Path, runtime);
      var before = Run(library, stage, FaceStageContracts.ReadFacesStageId, item);
      Require(before.Single().Result.Success && before.Single().Result.Warnings?.Any(warning => warning.WarningType == ReadFacesStageExecutor.LandmarkerUnavailableWarning) == true, "Without the landmarker the job warns that expressions are not read.");
      Require(library.Scalar<string>("SELECT expression_state FROM face_readings;") == ReadFacesStageExecutor.ExpressionNotEnabled, "Without the landmarker the expressions are not enabled.");
      var landmarker = ModelCatalog.Find(ModelCatalog.FaceLandmarkerId);
      var installed = Path.Combine(root, landmarker.Folder, landmarker.Files.Single().RelativePath);
      Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
      File.Copy(bundle, installed);
      var after = Run(library, stage, FaceStageContracts.ReadFacesStageId, item);
      Require(after.Single().Result.Success && (after.Single().Result.Warnings?.Count ?? 0) == 0, "With the landmarker installed the next job reads without a warning.");
      Require(library.Scalar<string>("SELECT expression_state FROM face_readings;") == ReadFacesStageExecutor.ExpressionRead, "The landmarker installed while the stage runs reads the next job's items.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>
  /// read_faces on two frames of a stack, one with closed eyes and one with open eyes and a smile (public LFW faces):
  /// every face of 40 px or more is read, the stack chooses the open eyes as soon as both are read, and the photo view
  /// reads what each face shows.
  /// </summary>
  private static void ReadingFacesChoosesTheStackCover(string repoRoot, ModelRuntime runtime)
  {
    using var library = new FaceTestLibrary();
    var closed = SeedPicture(repoRoot, library, "closed", ClosedEyesPicture);
    var open = SeedPicture(repoRoot, library, "open", OpenEyesPicture);
    Run(library, new DetectFacesStageExecutor(library.Path, runtime), FaceStageContracts.DetectFacesStageId, closed, open);
    library.Execute(
        """
        INSERT INTO stacks (id, cover_minnex_item_id, cover_by, member_count, device_label, first_captured_at, last_captured_at, found_at)
        VALUES (1, $closed, 'look', 2, 'Camera', '2026-09-29T10:00:00', '2026-09-29T10:00:01', '2026-09-29T10:00:02.000Z');
        INSERT INTO stack_members (minnex_item_id, stack_id, position, cover_score) VALUES ($closed, 1, 0, 2), ($open, 1, 1, 1);
        """,
        ("$closed", closed),
        ("$open", open));
    var sink = new RecordingChangeSink();
    var stage = new ReadFacesStageExecutor(library.Path, runtime) { ItemReadings = new StoredItemReadings(new ReferenceStatisticsStore()), LibraryChanges = sink };
    var first = Run(library, stage, FaceStageContracts.ReadFacesStageId, closed);
    Require(first.All(result => result.Result.Success), $"read_faces reads the first frame: {Failures(first)}");
    Require(library.Scalar<string>("SELECT cover_by FROM stacks;") == "look", "One frame read: the other's faces are not read yet, so there is no face score.");
    Require(sink.Changes.SelectMany(change => change.MinnexItemIds).ToHashSet().SetEquals(new[] { closed, open }), "Both frames are published: each one's stack view shows that the first frame's faces are read.");
    var second = Run(library, stage, FaceStageContracts.ReadFacesStageId, open);
    Require(second.All(result => result.Result.Success), $"read_faces reads the second frame: {Failures(second)}");
    var readable = library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE px >= 40 * pixel_scale;");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_expressions;") == readable && readable >= 2, "Every face of 40 px or more has a reading.");
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == $"{open}|faces", "The frame with open eyes shows the stack once both are read.");
    Require(library.Scalar<long>("SELECT closed_eyes FROM stack_members WHERE minnex_item_id = $id;", ("$id", closed)) == 1, "The closed eyes are counted.");
    var closedFace = MainFace(library, closed);
    Require(closedFace["expression"]!["state"]!.GetValue<string>() == "read" && closedFace["expression"]!["eyesClosed"]!.GetValue<bool>(), "The photo view reads the closed eyes.");
    var openFace = MainFace(library, open);
    Require(openFace["expression"] is JsonObject { } reading && !reading["eyesClosed"]!.GetValue<bool>() && reading["smiling"]!.GetValue<bool>(), "The photo view reads the open eyes and the smile.");
    var readAt = library.Scalar<string>("SELECT read_at FROM face_readings WHERE minnex_item_id = $id;", ("$id", open));
    Run(library, stage, FaceStageContracts.ReadFacesStageId, open);
    Require(library.Scalar<string>("SELECT read_at FROM face_readings WHERE minnex_item_id = $id;", ("$id", open)) == readAt, "A minnex item read with the current models is not read again.");

    // A picture that can no longer be read is recorded with its error, and its faces are not processed.
    library.Execute("DELETE FROM face_readings WHERE minnex_item_id = $id;", ("$id", open));
    library.Execute("UPDATE thumbnail_artifacts SET file_path = $path WHERE revision_id = (SELECT shown_revision_id FROM minnex_items WHERE id = $id);", ("$id", open), ("$path", Path.Combine(library.Root, "missing.jpg")));
    var unreadable = Run(library, stage, FaceStageContracts.ReadFacesStageId, open);
    Require(unreadable.All(result => result.Result.Success), $"An unreadable picture completes the item: {Failures(unreadable)}");
    Require(library.Scalar<string>("SELECT attributes_state || '|' || (error IS NOT NULL) FROM face_readings WHERE minnex_item_id = $id;", ("$id", open)) == "failed|1", "An unreadable picture is recorded as failed with its error.");
    Require(library.Scalar<string>("SELECT cover_by FROM stacks;") == "look", "Faces that could not be read give the stack no face score.");
  }

  /// <summary>
  /// A minnex item assessed while its faces were pending (as if someone is in it) is assessed again when detection
  /// writes its faces: a picture without faces falls back to the keywords, and 0.01 explicit exposure is no longer
  /// flagged at Strictest; a picture with a face keeps the person bar.
  /// </summary>
  private static void DetectingFacesAssessesAgain(string repoRoot, ModelRuntime runtime)
  {
    var vocabularies = AiTestSupport.FixtureVocabularies(ReadingsTestSupport.ReferenceFixture.Load(repoRoot));
    using var library = new AiSensitivityTests.SyntheticLibrary(vocabularies, new CopiesAiItemSignals(() => true));
    var scores = new Dictionary<string, double> { ["explicit_exposure"] = 0.01 };
    library.Add("empty", scores);
    library.Add("person", scores);
    AiTestSupport.AddTier(library.Database.Path, "empty", ThumbnailTiers.Large, AiTestSupport.WriteTier(Path.Combine(library.Database.Root, "tiers"), "large.jpg", 400, 300));
    AiTestSupport.AddTier(library.Database.Path, "person", ThumbnailTiers.Large, Path.Combine(repoRoot, "testdata", "corpora", OpenEyesPicture));
    library.Derive("empty", "person");
    var before = library.Rows();
    Require(before.Values.All(row => row.Faces == "pending" && row.PersonPresent == true && row.At(SensitivityLevel.Strictest)!.ClassifierState == "needs_review"), "Pending faces count as someone present: 0.01 is over the person bar.");
    var sink = new AiTestSupport.RecordingSink();
    var stage = new DetectFacesStageExecutor(library.Database.Path, runtime) { Sensitivity = library.Derivation, Changes = new AiChangePublisher(() => sink) };
    var results = AiTestSupport.RunLane(stage, library.Database.Path, "empty", "person");
    Require(results.Values.All(result => result.Success), "Detection completes both items.");
    var after = library.Rows();
    Require(after["empty"] is { Faces: "no_faces", PersonPresent: false } && after["empty"].At(SensitivityLevel.Strictest)!.ClassifierState == "not_sensitive", "Without faces the keywords decide, and 0.01 is under the bar for nobody.");
    Require(after["person"] is { Faces: "faces", PersonPresent: true } && after["person"].At(SensitivityLevel.Strictest)!.ClassifierState == "needs_review", "With a face the person bar stays.");
    Require(sink.ItemsWith(AiDimensions.Sensitive).SetEquals(new[] { "empty", "person" }), "Both changed assessments are published.");
  }

  /// <summary>
  /// One read_faces stage serves the jobs of the whole engine run on one model runtime, each job in its own order. A job
  /// whose order puts the face readings far back opens the stage's shared readers first; a later job whose order puts
  /// them first still gets its face readings run on the model lane before waiting work of a worse priority.
  /// </summary>
  private static void ReadingFacesAsksWithEachJobsPriority(string repoRoot, ModelRegistry registry, string imageModelId)
  {
    // One CPU worker, so one long run holds the whole lane.
    using var runtime = new ModelRuntime(new ModelRuntimeOptions(registry.Root, "cpu", imageModelId, TimeSpan.FromMinutes(1), 0, CpuWorkers: 1), registry);
    using var library = new FaceTestLibrary();
    var photo = SeedPicture(repoRoot, library, "open", OpenEyesPicture);
    Run(library, new DetectFacesStageExecutor(library.Path, runtime), FaceStageContracts.DetectFacesStageId, photo);
    var stage = new ReadFacesStageExecutor(library.Path, runtime);
    var early = RunAt(library, stage, 90, photo);
    Require(early.All(result => result.Result.Success), $"The first job reads the photo's faces: {Failures(early)}");
    library.Execute("DELETE FROM face_readings;");

    using var release = new ManualResetEventSlim();
    var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var holdModel = ModelTestSupport.WriteIdentityModel(Directory.CreateDirectory(Path.Combine(library.Root, "hold")).FullName);
    var hold = runtime.RunAsync(holdModel, ModelWorkPriority.Background("hold", 0), (_, _) =>
    {
      holding.SetResult();
      release.Wait();
      return 0;
    });
    Require(holding.Task.Wait(TimeSpan.FromSeconds(30)), "The lane runs the long run that holds it.");
    var other = runtime.RunAsync(holdModel, ModelWorkPriority.Background("other_step", 50), (_, _) => 0);
    var later = Task.Run(() => RunAt(library, stage, 5, photo));
    try
    {
      var clock = Stopwatch.StartNew();
      while (runtime.Status().Lanes[0].PendingBackground < 2)
      {
        Require(clock.Elapsed < TimeSpan.FromMinutes(2) && !later.IsCompleted, $"The later job's face readings wait for the lane beside the other step's work; {runtime.Status().Lanes[0].PendingBackground} wait.");
        Thread.Sleep(10);
      }
    }
    finally
    {
      release.Set();
    }

    hold.GetAwaiter().GetResult();
    string? first = null;
    var watch = Stopwatch.StartNew();
    while (first is null && watch.Elapsed < TimeSpan.FromMinutes(2))
    {
      if (runtime.Status().Lanes[0].RunningBackground is { } running && running != "hold")
      {
        first = running;
      }
    }

    other.GetAwaiter().GetResult();
    var read = later.GetAwaiter().GetResult();
    Require(read.All(result => result.Result.Success), $"The later job reads the photo's faces: {Failures(read)}");
    Require(
        first == FaceStageContracts.ReadFacesStageId.Value,
        $"The later job's face readings (priority 5) run before the other step's work (50), although the first job (90) opened the stage's readers; the lane ran {first ?? "nothing"} first.");
  }

  private static JsonObject MainFace(FaceTestLibrary library, string minnexItemId) =>
      library.Queries.FacesOfItem(minnexItemId)!["faces"]!.AsArray().Select(face => face!.AsObject()).Where(face => face["expression"] is not null).MaxBy(face => face["px"]!.GetValue<int>())!;

  /// <summary>A minnex item whose shown revision has a public picture as its large tier, as a small original keeps it.</summary>
  private static string SeedPicture(string repoRoot, FaceTestLibrary library, string key, string source)
  {
    var path = Path.Combine(repoRoot, "testdata", "corpora", source);
    var picture = PhotoPixels.Face(path);
    var minnexItemId = library.AddItem(key);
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
        ("$path", path),
        ("$width", picture.Width),
        ("$height", picture.Height),
        ("$size", new FileInfo(path).Length));
    return minnexItemId;
  }

  private static IReadOnlyList<StageItemResult> Run(FaceTestLibrary library, IBatchStageExecutor stage, StageId stageId, params string[] minnexItemIds)
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"item_{id}", index, null, null, id)).ToList();
    return PipelineEngineTestSupport.RunLaneBatch(stage, library.Path, "job_faces", $"subtask_{stageId.Value}", stageId, items, default);
  }

  /// <summary>Runs read_faces over the minnex items in a lane of a job whose order gives the step <paramref name="priority"/>.</summary>
  private static IReadOnlyList<StageItemResult> RunAt(FaceTestLibrary library, IBatchStageExecutor stage, int priority, params string[] minnexItemIds)
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"item_{id}", index, null, null, id)).ToList();
    return PipelineEngineTestSupport.RunLaneBatch(stage, library.Path, $"job_at_{priority}", "subtask_read_faces", FaceStageContracts.ReadFacesStageId, items, default, priority: priority);
  }

  /// <summary>Why the items of a stage run that did not succeed failed or were blocked.</summary>
  private static string Failures(IEnumerable<StageItemResult> results) =>
      string.Join("; ", results.Where(result => !result.Result.Success).Select(result => result.Result.BlockedReason ?? result.Result.ErrorMessage));

  /// <summary>Writes the readings of a minnex item's faces as read_faces writes them, for the detection of <paramref name="detectedAt"/>.</summary>
  private static void WriteReading(FaceTestLibrary library, string minnexItemId, string detectedAt, string state, params (string FaceId, ExpressionReading Reading)[] faces)
  {
    library.Execute(
        """
        INSERT INTO face_readings (minnex_item_id, revision_id, detected_at, attributes_state, attributes_model, expression_state, read_at)
        SELECT id, shown_revision_id, $detectedAt, 'read', 'test', $state, '2026-09-29T11:00:00.000Z' FROM minnex_items WHERE id = $id
        ON CONFLICT (minnex_item_id) DO UPDATE SET detected_at = excluded.detected_at, expression_state = excluded.expression_state;
        """,
        ("$id", minnexItemId),
        ("$detectedAt", detectedAt),
        ("$state", state));
    foreach (var (faceId, reading) in faces)
    {
      library.Execute(
          """
          INSERT INTO face_expressions (face_id, model, state, blink_left, blink_right, smile, sideways, up, turn, tilt, read_at)
          VALUES ($id, $model, 'read', $bl, $br, $smile, $side, $up, $turn, $tilt, '2026-09-29T11:00:00.000Z');
          """,
          ("$id", faceId),
          ("$model", ModelCatalog.FaceLandmarkerId),
          ("$bl", reading.BlinkLeft),
          ("$br", reading.BlinkRight),
          ("$smile", reading.Smile),
          ("$side", reading.Sideways),
          ("$up", reading.Up),
          ("$turn", reading.Turn),
          ("$tilt", reading.Tilt));
    }
  }

  /// <summary>The position of a field of a flatbuffer table; 0 when the table does not store it.</summary>
  private static int Field(byte[] buffer, int table, int field)
  {
    var vtable = table - BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(table));
    var slot = 4 + (field * 2);
    if (slot + 2 > BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(vtable)))
    {
      return 0;
    }

    var offset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(vtable + slot));
    return offset == 0 ? 0 : table + offset;
  }

  private static readonly double[] Identity = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };

  /// <summary>A rotation from angles in degrees about x, then y, then z.</summary>
  private static double[] Rotation(double x, double y, double z)
  {
    static double Radians(double degrees) => degrees * Math.PI / 180;
    var (cx, sx, cy, sy, cz, sz) = (Math.Cos(Radians(x)), Math.Sin(Radians(x)), Math.Cos(Radians(y)), Math.Sin(Radians(y)), Math.Cos(Radians(z)), Math.Sin(Radians(z)));
    var rx = new double[] { 1, 0, 0, 0, cx, -sx, 0, sx, cx };
    var ry = new double[] { cy, 0, sy, 0, 1, 0, -sy, 0, cy };
    var rz = new double[] { cz, -sz, 0, sz, cz, 0, 0, 0, 1 };
    return Multiply(rz, Multiply(ry, rx));
  }

  private static double[] Multiply(double[] a, double[] b)
  {
    var product = new double[9];
    for (var row = 0; row < 3; row++)
    {
      for (var column = 0; column < 3; column++)
      {
        product[(row * 3) + column] = (a[row * 3] * b[column]) + (a[(row * 3) + 1] * b[3 + column]) + (a[(row * 3) + 2] * b[6 + column]);
      }
    }

    return product;
  }

  private static double[] Transpose(double[] m) => new[] { m[0], m[3], m[6], m[1], m[4], m[7], m[2], m[5], m[8] };

  private static double Max(double[] a, double[] b) => a.Zip(b, (x, y) => Math.Abs(x - y)).Max();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
