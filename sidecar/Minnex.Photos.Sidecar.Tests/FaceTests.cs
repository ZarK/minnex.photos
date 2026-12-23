using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using NetVips;

internal static class FaceTests
{
  /// <summary>Whether the face detector and recognizer are installed and match their pins under a models root.</summary>
  public static bool ModelsInstalled(string modelsRoot)
  {
    var registry = new ModelRegistry(modelsRoot);
    return new[] { ModelCatalog.YunetFaceDetectorId, ModelCatalog.AuraFaceId }.All(model => registry.Status(model).State != ModelInstallState.NotInstalled);
  }

  private const string ReferencePath = "testdata/expected/faces/reference.json";

  /// <param name="requireModels">When true, missing face models fail the run instead of skipping the model tests.</param>
  public static void Run(string repoRoot, bool requireModels)
  {
    TilesCoverThePictureAtStepsOf480();
    DecodesTheAnchorGridOfOneStride();
    SuppressionKeepsTheStrongestOfOverlappingCandidates();
    MergeDropsFacesOverlappingAStrongerOneByMoreThan40PercentOfTheSmaller();
    PixelThresholdsScaleOnlyForShrunkPictures();
    HalfSizePassMatchesOpenCvLinearResizeToTheByte();
    AlignmentRecoversAKnownSimilarity();
    AlignmentIgnoresALandmarkFarOffTheTemplate();
    WarpMatchesOpenCvAffineWarpToTheByte();
    SharpnessMatchesOpenCvLaplacianVariance();
    YawIsTheNoseOffsetOverTheEyeDistance();
    StoredEmbeddingsKeepTheirCosine();
    GoodFacesNeedSizeScoreFrontalityAndSharpness();
    SharpnessFloorIsTheInterpolated25thPercentile();
    BoxesTurnWithThePicture();
    FaceIdsMoveToTheBestOverlapFirst();
    FaceIdsPreferAnAnsweredFace();
    FaceIdsFollowATurnedCopy();
    FaceIdsStayInASymmetricGroup();
    FaceIdsPreferAFaceStillFound();
    AttributeCropIsAnEdgePaddedSquareWithLandmarkDeskewing();
    AttributeReadingScoresOrdinalAgeBandsAndQuantizesProbs();

    // The models are where the app reads them: MINNEX_PACKS_DIR, else the user's application data folder.
    var modelsRoot = PackStoreRoot.Resolve();
    if (!ModelsInstalled(modelsRoot))
    {
      Require(!requireModels, $"The face model tests need the face models in {modelsRoot}.");
      TestGroups.Skip("FaceTests: model tests", "the face model packs");
      return;
    }
  }

  private static void TilesCoverThePictureAtStepsOf480()
  {
    Require(FaceDetector.TileStarts(1024).SequenceEqual(new[] { 0, 384 }), "A 1024 px side needs tiles at 0 and 384.");
    Require(FaceDetector.TileStarts(768).SequenceEqual(new[] { 0, 128 }), "A 768 px side needs tiles at 0 and 128.");
    Require(FaceDetector.TileStarts(640).SequenceEqual(new[] { 0 }), "A 640 px side is one tile.");
    Require(FaceDetector.TileStarts(250).SequenceEqual(new[] { 0 }), "A side under 640 px is one padded tile.");
    Require(FaceDetector.TileStarts(1600).SequenceEqual(new[] { 0, 480, 960 }), "Steps of 480 end with a tile flush with the far edge.");
    Require(FaceDetector.TileStarts(1500).SequenceEqual(new[] { 0, 480, 860 }), "The last tile is flush with the far edge.");
  }

  private static void DecodesTheAnchorGridOfOneStride()
  {
    const int stride = 32;
    const int columns = FaceDetector.TileSize / stride;
    var cells = columns * columns;
    var cls = new float[cells];
    var obj = new float[cells];
    var bbox = new float[cells * 4];
    var kps = new float[cells * 10];
    var index = (3 * columns) + 5;
    cls[index] = 0.81f;
    obj[index] = 1f;
    bbox[(index * 4) + 0] = 0.25f;
    bbox[(index * 4) + 1] = 0.5f;
    bbox[(index * 4) + 2] = MathF.Log(2f);
    bbox[(index * 4) + 3] = MathF.Log(3f);
    for (var k = 0; k < 10; k++)
    {
      kps[(index * 10) + k] = k * 0.1f;
    }

    // A cell under the threshold (sqrt(0.5 * 0.5) = 0.5) is not decoded.
    cls[index + 1] = 0.5f;
    obj[index + 1] = 0.5f;
    var candidates = new List<FaceDetection>();
    FaceDetector.Decode(stride, cls, obj, bbox, kps, 0.75f, candidates);
    Require(candidates.Count == 1, "Only the cell at or over the score threshold is a candidate.");
    var face = candidates[0];
    Require(Math.Abs(face.Score - 0.9f) < 1e-6, "The score is the geometric mean of class and objectness.");
    Require(Close(face.Width, 64) && Close(face.Height, 96), "The size is exponential in grid cells.");
    Require(Close(face.X, ((5 + 0.25f) * 32) - 32) && Close(face.Y, ((3 + 0.5f) * 32) - 48), "The box centre is the cell plus its offset, in cells.");
    Require(Close(face.Landmarks[0], 5 * 32) && Close(face.Landmarks[1], (3 + 0.1f) * 32) && Close(face.Landmarks[8], (5 + 0.8f) * 32), "Landmarks are offsets from the cell corner, in cells.");
    RequireThrows<FaceModelException>(() => FaceDetector.Decode(stride, cls.AsSpan(1), obj, bbox, kps, 0.75f, new List<FaceDetection>()), "Outputs that do not cover the tile are rejected.");
  }

  private static void SuppressionKeepsTheStrongestOfOverlappingCandidates()
  {
    var strong = Detection(100, 100, 50, 50, 0.9f);
    var overlapping = Detection(110, 100, 50, 50, 0.8f);
    var touching = Detection(135, 100, 50, 50, 0.85f);
    var weak = Detection(300, 300, 50, 50, 0.75f);
    var kept = FaceDetector.SuppressNonMaxima(new[] { overlapping, strong, touching, weak }, 0.75f, 0.3f);
    Require(kept.Count == 2 && kept[0] == strong && kept[1] == touching, "Suppression keeps the strongest box and boxes overlapping it by at most 0.3 union, and drops scores not above the threshold.");
  }

  private static void MergeDropsFacesOverlappingAStrongerOneByMoreThan40PercentOfTheSmaller()
  {
    var group = Detection(100, 100, 100, 100, 0.95f);
    var inside = Detection(110, 110, 30, 30, 0.9f);
    var half = Detection(180, 100, 40, 40, 0.92f);
    var clear = Detection(300, 100, 40, 40, 0.8f);
    var small = Detection(400, 400, 20, 30, 0.99f);
    var kept = FaceDetector.Merge(new[] { inside, clear, group, half, small }, new FaceDetectionOptions(), 24);
    Require(kept.Count == 2 && kept[0] == group && kept[1] == clear, "A face inside a stronger one and a face half inside it are dropped, a face under 24 px is dropped, and the rest come strongest first.");
    Require(FaceDetector.Merge(new[] { half with { Score = 0.99f }, group }, new FaceDetectionOptions(), 24).Single().Score == 0.99f, "The stronger face wins an overlap whatever the order.");
    Require(FaceDetector.Merge(new[] { group, Detection(184, 100, 40, 40, 0.6f) }, new FaceDetectionOptions(), 24).Count == 2, "Overlapping 40% of the smaller box keeps both faces.");
    Require(FaceDetector.Merge(new[] { group, Detection(183, 100, 40, 40, 0.6f) }, new FaceDetectionOptions(), 24).Count == 1, "Overlapping more than 40% of the smaller box drops the weaker face.");
    Require(FaceDetector.Merge(new[] { small }, new FaceDetectionOptions(), 19.2).Count == 1, "A 20 px face stays at the scaled threshold of 19.2 px.");
  }

  private static void PixelThresholdsScaleOnlyForShrunkPictures()
  {
    Require(Close(FacePixelScale.For(1024, 4032, 1024), 0.8), "A picture shrunk to the 1024 px tier from a large original scales thresholds by 0.8.");
    Require(Close(FacePixelScale.For(1024, 1100, 1024), 1024 / 1100.0), "An original between the tier and 1280 px scales by the tier over the original.");
    Require(Close(FacePixelScale.For(800, 800, 1024), 1), "A picture that was not shrunk keeps the measured thresholds.");
    Require(Close(FacePixelScale.For(640, null, 1024), 1), "Without the original's size, a picture under the tier size was not shrunk.");
    Require(Close(FacePixelScale.For(1024, null, 1024), 0.8), "Without the original's size, a picture at the tier size is taken as shrunk from a large original.");
  }

  private static void HalfSizePassMatchesOpenCvLinearResizeToTheByte()
  {
    // Expected bytes from OpenCV 4.13 cv2.resize(INTER_LINEAR) of the same pattern.
    Require(Pattern(7, 5).Resize(3, 2).Rgb.SequenceEqual(new byte[] { 93, 146, 199, 179, 232, 93, 74, 105, 116, 64, 117, 170, 151, 140, 193, 173, 162, 87 }), "A 7x5 to 3x2 resize must equal OpenCV's.");
    Require(Pattern(6, 4).Resize(3, 2).Rgb.SequenceEqual(new byte[] { 64, 117, 170, 138, 191, 116, 148, 137, 126, 118, 107, 96, 64, 117, 170, 138, 191, 116 }), "An exact half must equal OpenCV's.");
    Require(Pattern(11, 9).Resize(5, 4).Rgb.SequenceEqual(new byte[]
    {
      79, 132, 185, 160, 213, 106, 82, 135, 92, 67, 120, 173, 148, 138, 94, 60, 93, 134, 109, 162, 215, 191, 244, 73, 48, 95, 122, 97, 150, 203,
      201, 119, 83, 58, 111, 164, 139, 160, 213, 189, 197, 71, 46, 99, 152, 181, 138, 95, 167, 92, 113, 88, 141, 194, 150, 127, 147, 155, 144, 101,
    }), "An 11x9 to 5x4 resize must equal OpenCV's.");
  }

  private static void AlignmentRecoversAKnownSimilarity()
  {
    // Landmarks are the template under the inverse of a known similarity: estimation must give it back.
    const double scale = 0.4;
    var angle = 0.3;
    var a = scale * Math.Cos(angle);
    var b = scale * Math.Sin(angle);
    var landmarks = new float[10];
    for (var k = 0; k < 10; k += 2)
    {
      var u = FaceAlignment.Template[k] - 20.0;
      var v = FaceAlignment.Template[k + 1] - 30.0;
      var det = (a * a) + (b * b);
      landmarks[k] = (float)(((a * u) + (b * v)) / det);
      landmarks[k + 1] = (float)(((-b * u) + (a * v)) / det);
    }

    var transform = FaceAlignment.EstimateSimilarity(landmarks);
    Require(Close(transform[0], a, 1e-4) && Close(transform[1], -b, 1e-4) && Close(transform[3], b, 1e-4) && Close(transform[4], a, 1e-4), "The rotation and scale must be recovered.");
    Require(Close(transform[2], 20, 1e-3) && Close(transform[5], 30, 1e-3), "The translation must be recovered.");
  }

  private static void AlignmentIgnoresALandmarkFarOffTheTemplate()
  {
    // A frontal face 2.5 times the template size with the left mouth corner far off: the least
    // median of squares leaves that landmark out, so the other four land on the template.
    var landmarks = new float[10];
    for (var k = 0; k < 10; k += 2)
    {
      landmarks[k] = (FaceAlignment.Template[k] * 2.5f) + 300;
      landmarks[k + 1] = (FaceAlignment.Template[k + 1] * 2.5f) + 200;
    }

    landmarks[6] += 60;
    landmarks[7] -= 40;
    var transform = FaceAlignment.EstimateSimilarity(landmarks);
    for (var k = 0; k < 10; k += 2)
    {
      if (k == 6)
      {
        continue;
      }

      var x = (transform[0] * landmarks[k]) + (transform[1] * landmarks[k + 1]) + transform[2];
      var y = (transform[3] * landmarks[k]) + (transform[4] * landmarks[k + 1]) + transform[5];
      Require(Close(x, FaceAlignment.Template[k], 1e-3) && Close(y, FaceAlignment.Template[k + 1], 1e-3), "The four landmarks on the template must map onto it exactly.");
    }
  }

  private static void WarpMatchesOpenCvAffineWarpToTheByte()
  {
    // Expected crop from OpenCV 4.13 cv2.warpAffine(INTER_LINEAR, black border) of the same pattern.
    var transform = new[] { 1.5969336118405442, -0.5829262726742672, 5.25, 0.5829262726742672, 1.5969336118405442, -8.5 };
    var crop = FaceAlignment.Warp(Pattern(40, 30), transform);
    Require(Convert.ToHexStringLower(MD5.HashData(crop)) == "f05bc06850499d166983d6e1060c3b4e", "The crop must equal OpenCV's affine warp.");
    Require(crop[0] == 0 && crop[1] == 0 && crop[2] == 0, "Outside the picture is black.");
  }

  private static void SharpnessMatchesOpenCvLaplacianVariance()
  {
    var crop = new byte[FaceAlignment.CropSize * FaceAlignment.CropSize * 3];
    for (var y = 0; y < FaceAlignment.CropSize; y++)
    {
      for (var x = 0; x < FaceAlignment.CropSize; x++)
      {
        var pixel = ((y * FaceAlignment.CropSize) + x) * 3;
        crop[pixel] = (byte)(((x * x) + (3 * y)) % 256);
        crop[pixel + 1] = (byte)(((x * 7) + (y * y)) % 256);
        crop[pixel + 2] = (byte)((x * y) % 256);
      }
    }

    // cv2.Laplacian(cv2.cvtColor(crop, COLOR_BGR2GRAY), CV_64F).var() of the same crop.
    var sharpness = FaceAlignment.Sharpness(crop);
    Require(Close(sharpness, 20863.475625028215, 1e-6), $"Sharpness {sharpness:R} must equal OpenCV's Laplacian variance.");
    Require(FaceAlignment.Sharpness(new byte[FaceAlignment.CropSize * FaceAlignment.CropSize * 3]) == 0, "A flat crop has no sharpness.");
  }

  private static void YawIsTheNoseOffsetOverTheEyeDistance()
  {
    Require(FaceAlignment.Yaw(new float[] { 10, 10, 30, 10, 20, 20, 12, 30, 28, 30 }) == 0, "A nose between the eyes is frontal.");
    Require(Close(FaceAlignment.Yaw(new float[] { 10, 10, 30, 10, 25, 20, 12, 30, 28, 30 }), 0.25), "A nose a quarter of the eye distance aside has yaw 0.25.");
    Require(Close(FaceAlignment.Yaw(new float[] { 10, 10, 10.5f, 10, 12, 20, 12, 30, 28, 30 }), 1.75), "The eye distance counts as at least one pixel.");
  }

  private static void StoredEmbeddingsKeepTheirCosine()
  {
    var random = new Random(3);
    var a = FaceEmbedder.Normalize(Enumerable.Range(0, FaceEmbedder.Dimensions).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray());
    var b = FaceEmbedder.Normalize(a.Select(value => value + (float)((random.NextDouble() - 0.5) * 0.05)).ToArray());
    var exact = System.Numerics.Tensors.TensorPrimitives.CosineSimilarity(a, b);
    var stored = FaceEmbedder.Cosine(FaceEmbedder.Quantize(a), FaceEmbedder.Quantize(b));
    Require(Math.Abs(exact - stored) < 0.01, "Stored int8 embeddings must keep the cosine of the float embeddings.");
    Require(FaceEmbedder.Quantize(new[] { 1f, -1f, 0.5f / 127, 1.5f / 127, 2.5f / 127 }).SequenceEqual(new sbyte[] { 127, -127, 0, 2, 2 }), "Quantization is value times 127, rounded half to even, within -127..127.");
  }

  private static void GoodFacesNeedSizeScoreFrontalityAndSharpness()
  {
    var face = new DetectedFace(new FaceBox(0.5, 0.5, 0.1, 0.1), new float[10], 48, 0.85, 100, 0.35, new float[FaceEmbedder.Dimensions]);
    Require(FaceQuality.IsGood(face, 1, 100), "A face at every threshold is good.");
    Require(!FaceQuality.IsGood(face with { Px = 47 }, 1, 100), "A face under 48 px at 1280 px is not good.");
    Require(FaceQuality.IsGood(face with { Px = 39 }, 0.8, 100), "At a pixel scale of 0.8, 38.4 px is enough.");
    Require(!FaceQuality.IsGood(face with { Px = 38 }, 0.8, 100), "At a pixel scale of 0.8, 38 px is not enough.");
    Require(!FaceQuality.IsGood(face with { Score = 0.84 }, 1, 100), "A detector score under 0.85 is not good.");
    Require(!FaceQuality.IsGood(face with { Yaw = 0.36 }, 1, 100), "A turned face is not good.");
    Require(!FaceQuality.IsGood(face, 1, 101), "A face under the library's sharpness floor is not good.");
  }

  private static void SharpnessFloorIsTheInterpolated25thPercentile()
  {
    // numpy.percentile(values, 25) of the same values.
    Require(FaceQuality.SharpnessFloor(new[] { 5, 1, 9, 3, 7, 2, 8 }) == 2.5, "Seven values interpolate between the second and third.");
    Require(FaceQuality.SharpnessFloor(new[] { 10, 20 }) == 12.5, "Two values interpolate a quarter of the way.");
    Require(FaceQuality.SharpnessFloor(new[] { 4 }) == 4, "One value is its own floor.");
    Require(FaceQuality.SharpnessFloor(Array.Empty<int>()) is null, "Without faces there is no floor.");
  }

  private static void BoxesTurnWithThePicture()
  {
    var box = new FaceBox(0.2, 0.3, 0.1, 0.2);
    var turned = box.TurnClockwise(1);
    Require(Close(turned.CenterX, 0.7) && Close(turned.CenterY, 0.2) && Close(turned.Width, 0.2) && Close(turned.Height, 0.1), "A clockwise quarter turn moves the box from the left edge to the top edge.");
    Require(box.TurnClockwise(4) == box && box.TurnClockwise(-1) == box.TurnClockwise(3), "Four quarter turns are none; a counter-clockwise turn is three clockwise.");
    Require(Close(box.TurnClockwise(1).TurnClockwise(3).IntersectionOverUnion(box), 1, 1e-6), "Turning back gives the same box.");
  }

  private static void FaceIdsMoveToTheBestOverlapFirst()
  {
    var known = new[]
    {
      new KnownFace("face_a", new FaceBox(0.30, 0.40, 0.10, 0.10)),
      new KnownFace("face_b", new FaceBox(0.33, 0.40, 0.10, 0.10)),
      new KnownFace("face_c", new FaceBox(0.80, 0.80, 0.05, 0.05)),
    };
    var detected = new[]
    {
      new FaceBox(0.335, 0.40, 0.10, 0.10),
      new FaceBox(0.29, 0.41, 0.10, 0.10),
      new FaceBox(0.60, 0.20, 0.10, 0.10),
    };
    var matches = FaceIdentity.Match(known, detected);
    Require(matches.Count == 2, "Two known faces overlap detected faces; the third has no match and keeps its id and box.");
    Require(matches[0].FaceId == "face_b" && matches[0].DetectedIndex == 0, "The best overlap is matched first.");
    Require(matches[1].FaceId == "face_a" && matches[1].DetectedIndex == 1, "Each detected face takes at most one known face.");
    var ids = FaceIdentity.AssignIds(known, detected);
    Require(ids[0] == "face_b" && ids[1] == "face_a" && ids[2].StartsWith(FaceIdentity.IdPrefix, StringComparison.Ordinal) && ids[2].Length == 37, "An unmatched detected face gets a new permanent id.");

    // IoU of two equal boxes shifted by 60% of their width is 0.25: not above the threshold.
    var shifted = FaceIdentity.Match(new[] { new KnownFace("face_d", new FaceBox(0.5, 0.5, 0.1, 0.1)) }, new[] { new FaceBox(0.56, 0.5, 0.1, 0.1) });
    Require(shifted.Count == 0, "An overlap of 0.25 does not carry a face id.");
    var turned = new FaceBox(0.3, 0.4, 0.1, 0.1).TurnClockwise(1);
    var afterTurn = FaceIdentity.Match(new[] { new KnownFace("face_e", new FaceBox(0.3, 0.4, 0.1, 0.1)) }, new[] { turned.TurnClockwise(3) });
    Require(afterTurn.Count == 1, "A face found on a turned picture matches after its box is turned back.");
  }

  private static void FaceIdsPreferAnAnsweredFace()
  {
    // The same face found on two files of a photo: the copy's box overlaps the new face better, but the answered
    // face of the file shown before keeps its id, so the answer is never asked again.
    var detected = new[] { new FaceBox(0.30, 0.40, 0.10, 0.10) };
    var known = new[]
    {
      new KnownFace("face_copy", new FaceBox(0.30, 0.40, 0.10, 0.10), "revision_copy"),
      new KnownFace("face_answered", new FaceBox(0.32, 0.40, 0.10, 0.10), "revision_shown", HasIntent: true),
    };
    Require(FaceIdentity.Match(known, detected).Single().FaceId == "face_answered", "An answered face that is the same face (0.67) wins over a better overlap (1.0).");

    // Below 0.5 the overlap is no longer the same face: a better overlap of the same face wins over an answer.
    var loose = new[]
    {
      new KnownFace("face_copy", new FaceBox(0.30, 0.40, 0.10, 0.10), "revision_copy"),
      new KnownFace("face_answered", new FaceBox(0.345, 0.40, 0.10, 0.10), "revision_shown", HasIntent: true),
    };
    Require(FaceIdentity.Match(loose, detected).Single().FaceId == "face_copy", "An answered face at 0.38 does not take the face from a copy at 1.0.");
    var unanswered = known.Select(face => face with { HasIntent = false }).ToArray();
    Require(FaceIdentity.Match(unanswered, detected).Single().FaceId == "face_copy", "Without answers the best overlap wins.");
  }

  private static void FaceIdsFollowATurnedCopy()
  {
    // A copy shows the picture turned a quarter clockwise: its faces' boxes are turned the same way.
    var upright = new[] { new FaceBox(0.20, 0.30, 0.10, 0.15), new FaceBox(0.70, 0.60, 0.08, 0.12) };
    var known = new[]
    {
      new KnownFace("face_left", upright[0].TurnClockwise(1), "revision_copy"),
      new KnownFace("face_right", upright[1].TurnClockwise(1), "revision_copy"),
    };
    Require(known.All(face => upright.All(box => face.Box.IntersectionOverUnion(box) < FaceIdentity.MatchThreshold)), "Unturned, the copy's boxes overlap no new face.");
    Require(FaceIdentity.BestTurn(known.Select(face => face.Box).ToArray(), upright) == 3, "Three more quarter turns bring the copy's boxes onto the new faces.");
    var ids = FaceIdentity.AssignIds(known, upright);
    Require(ids.SequenceEqual(new[] { "face_left", "face_right" }), "Each face of the turned copy hands its id to the same face of the shown file.");
  }

  private static void FaceIdsStayInASymmetricGroup()
  {
    // Two faces placed about the middle: half a turn lays each on the other's new box a little better than no turn.
    var known = new[]
    {
      new KnownFace("face_left", new FaceBox(0.300, 0.50, 0.12, 0.16), "revision_shown"),
      new KnownFace("face_right", new FaceBox(0.705, 0.50, 0.12, 0.16), "revision_shown"),
    };
    var detected = new[] { new FaceBox(0.295, 0.50, 0.12, 0.16), new FaceBox(0.700, 0.50, 0.12, 0.16) };
    Require(FaceIdentity.BestTurn(known.Select(face => face.Box).ToArray(), detected) == 0, "Half a turn that overlaps a little better than none is no clear turn.");
    Require(FaceIdentity.AssignIds(known, detected, "revision_shown").SequenceEqual(new[] { "face_left", "face_right" }), "Detected again on the same file, each face keeps its id.");
    var copies = known.Select(face => face with { RevisionId = "revision_copy" }).ToArray();
    Require(FaceIdentity.AssignIds(copies, detected, "revision_shown").SequenceEqual(new[] { "face_left", "face_right" }), "Found on another file, the faces are not turned either.");
  }

  private static void FaceIdsPreferAFaceStillFound()
  {
    // Neither face is named: the face detection still finds keeps its id before a lost face of another file that
    // overlaps the new box better.
    var detected = new[] { new FaceBox(0.30, 0.40, 0.10, 0.10) };
    var known = new[]
    {
      new KnownFace("face_lost_copy", new FaceBox(0.30, 0.40, 0.10, 0.10), "revision_copy", Lost: true),
      new KnownFace("face_current", new FaceBox(0.32, 0.40, 0.10, 0.10), "revision_shown"),
    };
    Require(FaceIdentity.AssignIds(known, detected, "revision_next").Single() == "face_current", "The face still found keeps its id.");
    var named = known.Select(face => face.FaceId == "face_lost_copy" ? face with { HasIntent = true } : face).ToArray();
    Require(FaceIdentity.AssignIds(named, detected, "revision_next").Single() == "face_lost_copy", "A lost face the user named comes first.");
  }

  private static void AttributeCropIsAnEdgePaddedSquareWithLandmarkDeskewing()
  {
    var inside = FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, 0.1, 0.2), 1000, 500);
    Require(inside == new PixelRectangle(425, 175, 575, 325), "The crop is a square 1.5 times the larger side, around the centre.");
    var edge = FaceAttributeReader.CropOf(new FaceBox(0.02, 0.95, 0.1, 0.1), 1000, 500);
    Require(edge == new PixelRectangle(-55, 400, 95, 550) && edge.Width == edge.Height, "An edge crop keeps its square geometry past the picture border.");

    var picture = Pattern(40, 30);
    var crop = FaceAttributeReader.Crop(picture, new PixelRectangle(5, 3, 9, 6));
    Require(crop.Width == 4 && crop.Height == 3 && crop.Rgb[0] == picture.Rgb[((3 * 40) + 5) * 3] && crop.Rgb[^1] == picture.Rgb[(((5 * 40) + 8) * 3) + 2], "The crop copies the rectangle's pixels.");
    var padded = FaceAttributeReader.Crop(picture, new PixelRectangle(-2, 0, 4, 6));
    Require(padded.Width == 6 && padded.Height == 6 && padded.Rgb[0] == picture.Rgb[0] && padded.Rgb[3] == picture.Rgb[0] && padded.Rgb[6] == picture.Rgb[0], "Out-of-bounds pixels clamp to the nearest border pixel.");

    // Five-point landmarks tilted 30 degrees clockwise produce a non-zero roll angle and a rotated square crop.
    var box = new FaceBox(0.5, 0.5, 0.4, 0.4);
    var tilted = new float[] { 0.40f, 0.45f, 0.60f, 0.55f, 0.50f, 0.52f, 0.43f, 0.60f, 0.57f, 0.68f };
    var roll = FaceAttributeReader.RollRadians(box, tilted, 100, 100);
    Require(roll > 0.3 && roll < 0.6, $"Tilted eyes should produce positive clockwise roll; got {roll:F4}.");
    var unrotated = FaceAttributeReader.Crop(picture, box);
    var deskewed = FaceAttributeReader.Crop(picture, box, tilted);
    Require(deskewed.Width == unrotated.Width && deskewed.Height == unrotated.Height && !deskewed.Rgb.SequenceEqual(unrotated.Rgb), "Deskewed crop preserves square dimensions while rotating tilted pixels.");

    var face = new DetectedFace(new FaceBox(0.5, 0.5, 0.1, 0.1), new float[10], 32, 0.9, 100, 0.1, new float[FaceEmbedder.Dimensions]);
    Require(FaceAttributeReader.IsReadable(face, 0.8) && !FaceAttributeReader.IsReadable(face with { Px = 31 }, 0.8), "Faces of 40 px at 1280 px, 32 px at 0.8, are read.");
  }

  private static void AttributeReadingScoresOrdinalAgeBandsAndQuantizesProbs()
  {
    var encoder = new AxisEncoder();
    var reader = new FaceAttributeReader(encoder);
    Require(reader.ModelVersion == "axes/v3", $"FaceAttributeReader should append /v3 reader version; got {reader.ModelVersion}.");
    Require(encoder.Texts.Contains("this is a photo of a smiling face.") && encoder.Texts.Contains("a photo showing an elderly person in their eighties."), "Every prompt is asked in both templates, lower-cased.");
    Require(encoder.Texts.Count == FaceAttributeLabels.Groups.Sum(group => group.Values.Sum(value => value.Prompts.Count)) * 2, "Each prompt is embedded once per template.");

    // The image vector points at smiling, the 3-5 ordinal age band (child), and sunglasses.
    var image = new float[AxisEncoder.Dimensions];
    image[encoder.AxisOf("smiling")] = 0.3f;
    image[encoder.AxisOf("neutral")] = 0.1f;
    image[encoder.AxisOf("3-5")] = 0.9f;
    image[encoder.AxisOf("sunglasses")] = 0.05f;
    var readings = reader.Classify(image);
    Require(readings.Select(reading => reading.Attribute).SequenceEqual(new[] { "expression", "age", "eyewear" }), "One reading per attribute, in order.");
    var expected = 1 / (1 + Math.Exp(-AxisEncoder.Scale * 0.2));
    Require(readings[0].Value == "smiling" && Close(readings[0].Probability, expected, 1e-6), "The expression is the softmax winner of the scaled cosines.");
    Require(
        readings[1].Value == "child" && readings[1].AgeEst is > 3f and < 8f && readings[1].AgeSd is > 0f && readings[1].AgeProbs is { Length: 13 },
        $"Ordinal age reading rolls up coarse class and carries continuous estimate, sd, and 13 band probs; got value={readings[1].Value}, est={readings[1].AgeEst}, sd={readings[1].AgeSd}.");
    Require(readings[2].Value == "sunglasses", "Eyewear is read the same way.");

    var quantized = FaceAttributeReader.QuantizeAgeProbs(readings[1].AgeProbs!);
    var restored = FaceAttributeReader.DequantizeAgeProbs(quantized);
    Require(quantized.Length == 13 && restored.Length == 13 && Math.Abs(restored.Sum() - 1f) < 1e-4f, "Quantized 13-band age probabilities round-trip normalized.");

    // GaussianBandProjector, multi-scale crop guards, roll clamping, and Tier 2 feature/vision preparation negative cases.
    var projected = GaussianBandProjector.Project(4.5f, 1.2f);
    Require(projected.Age == "child" && projected.AgeProbs.Length == 13 && Math.Abs(projected.AgeProbs.Sum() - 1f) < 1e-4f,
        "GaussianBandProjector must map valid continuous age and sd into normalized 13-band probabilities.");
    RequireThrows<ArgumentOutOfRangeException>(() => GaussianBandProjector.Project(4.5f, -0.1f), "GaussianBandProjector must reject negative ageSd.");
    RequireThrows<ArgumentOutOfRangeException>(() => GaussianBandProjector.Project(float.NaN, 1.0f), "GaussianBandProjector must reject NaN ageEst.");
    RequireThrows<ArgumentOutOfRangeException>(() => GaussianBandProjector.Project(4.5f, float.PositiveInfinity), "GaussianBandProjector must reject infinite ageSd.");

    var tinyPic = Pattern(100, 100);
    var unitBox = new FaceBox(0.5, 0.5, 0.4, 0.4);
    RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(unitBox, 100, 100, 0.0), "CropOf must reject zero cropScale.");
    RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(unitBox, 100, 100, -1.5), "CropOf must reject negative cropScale.");
    RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(unitBox, 100, 100, double.NaN), "CropOf must reject NaN cropScale.");
    RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.Crop(tinyPic, unitBox, null, 20.0), "Crop must reject oversized cropScale.");

    var extremeRoll = FaceAttributeReader.RollRadians(unitBox, [0.5f, 0.2f, 0.5f, 0.8f, 0.5f, 0.5f, 0.4f, 0.6f, 0.6f, 0.6f], 100, 100);
    Require(Math.Abs(extremeRoll) <= FaceAttributeReader.MaxDeskewAngleRadians + 1e-9, "RollRadians must clamp extreme eye tilt to +/-45 degrees.");

    var tightVec = new float[FaceAgeHeadEstimator.SiglipDimensions];
    var ctxVec = new float[FaceAgeHeadEstimator.SiglipDimensions];
    tightVec[0] = 3f;
    ctxVec[1] = 4f;
    var packed = FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(tightVec, ctxVec, null));
    Require(packed.Length == FaceAgeHeadEstimator.FeatureDimensions
            && Math.Abs(packed[0] - 1f) < 1e-5f
            && Math.Abs(packed[FaceAgeHeadEstimator.SiglipDimensions + 1] - 1f) < 1e-5f
            && packed[FaceAgeHeadEstimator.SiglipDimensions * 2] == 0f,
        "FaceAgeHeadEstimator.BuildFeatures must L2-normalize SigLIP slices and zero-fill absent AuraFace slice.");
    RequireThrows<ArgumentException>(() => FaceAgeHeadEstimator.BuildFeatures(new FaceAgeHeadInput(new float[10], ctxVec, null)),
        "FaceAgeHeadEstimator.BuildFeatures must reject wrong SigLIP embedding dimension.");

    var visionTensor = FaceAgeVisionEstimator.Prepare(tinyPic);
    Require(visionTensor.Length == FaceAgeVisionEstimator.TensorLength && visionTensor.All(v => float.IsFinite(v) && v >= 0f && v <= 1f),
        "FaceAgeVisionEstimator.Prepare must emit finite planar RGB values in [0.0, 1.0].");

    // Two faces of different sizes map cleanly in order and pass priority through.
    var first = ModelWorkPriority.Background("read_faces", 55);
    var read = reader.Read(Pattern(400, 300), new[] { new FaceAttributeTarget(new FaceBox(0.25, 0.5, 0.1, 0.1)), new FaceAttributeTarget(new FaceBox(0.75, 0.5, 0.2, 0.2)) }, first);
    Require(read.Count == 2 && read[0][0].Value == "neutral" && read[1][0].Value == "smiling", "Each face is read from its own square crop, in order.");

    // One reader serves the steps of several jobs: each read asks with its own job's priority, not the first one's.
    var later = ModelWorkPriority.Background("read_faces", 3);
    reader.Read(Pattern(400, 300), new[] { new FaceAttributeTarget(new FaceBox(0.5, 0.5, 0.1, 0.1)) }, later);
    Require(encoder.Priorities.SequenceEqual(new[] { first, later }), $"Each read embeds its crops with the priority it is given; got {string.Join(", ", encoder.Priorities.Select(priority => priority.Priority))}.");
  }

  private static void FacesMatchTheReferenceImplementation(FaceAnalyzer analyzer, IReadOnlyList<ReferencePicture> reference, string execution)
  {
    var faces = 0;
    var lowest = 1.0;
    var stopwatch = Stopwatch.StartNew();
    foreach (var picture in reference)
    {
      var result = analyzer.Analyze(picture.Picture, picture.PixelScale);
      Require(result.Faces.Count == picture.Faces.Count, $"{execution}: {picture.Source} must have {picture.Faces.Count} faces like the reference; got {result.Faces.Count}.");
      for (var index = 0; index < picture.Faces.Count; index++)
      {
        var expected = picture.Faces[index];
        var actual = result.Faces[index];
        var width = picture.Picture.Width;
        var height = picture.Picture.Height;
        var context = $"{execution}: face {index} of {picture.Source}";
        Require(Close((actual.Box.CenterX - (actual.Box.Width / 2)) * width, expected.Rect[0], 0.05)
                && Close((actual.Box.CenterY - (actual.Box.Height / 2)) * height, expected.Rect[1], 0.05)
                && Close(actual.Box.Width * width, expected.Rect[2], 0.05)
                && Close(actual.Box.Height * height, expected.Rect[3], 0.05), $"{context}: the box must equal the reference.");
        for (var k = 0; k < 10; k++)
        {
          Require(Close(actual.Landmarks[k] * (k % 2 == 0 ? width : height), expected.Landmarks[k], 0.05), $"{context}: landmark {k} must equal the reference.");
        }

        Require(Close(actual.Score, expected.Score, 1e-4), $"{context}: the score must equal the reference.");
        Require(actual.Px == expected.Px, $"{context}: px must equal the reference.");
        // The CPU gives the reference's landmarks to the last digit, so its sharpness differs only by rounding.
        Require(Math.Abs(actual.Sharpness - expected.Sharpness) <= 0.5 + 1e-6, $"{context}: sharpness {actual.Sharpness} must equal the reference {expected.Sharpness}.");
        Require(Close(actual.Yaw, expected.Yaw, 1e-4), $"{context}: yaw must equal the reference.");
        var cosine = FaceEmbedder.Cosine(actual.StoredEmbedding(), expected.Embedding);
        lowest = Math.Min(lowest, cosine);
        Require(cosine >= 0.999, $"{context}: the embedding's cosine to the reference is {cosine:F5}.");
        faces++;
      }
    }

    Console.WriteLine($"Faces match the reference on {execution}: {reference.Count} pictures, {faces} faces, lowest embedding cosine {lowest:F5}, {stopwatch.Elapsed.TotalSeconds:F1} s.");
  }

  private static void ConcurrentAnalysisGivesTheSameFaces(FaceAnalyzer analyzer, IReadOnlyList<ReferencePicture> reference)
  {
    var sequential = reference.Select(picture => analyzer.Analyze(picture.Picture, picture.PixelScale)).ToArray();
    var concurrent = new FacePictureFaces[reference.Count];
    Parallel.For(0, reference.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
            concurrent[index] = analyzer.Analyze(reference[index].Picture, reference[index].PixelScale));
    for (var index = 0; index < reference.Count; index++)
    {
      Require(sequential[index].Faces.Count == concurrent[index].Faces.Count, "Concurrent analysis must find the same faces.");
      for (var face = 0; face < sequential[index].Faces.Count; face++)
      {
        Require(sequential[index].Faces[face].Box == concurrent[index].Faces[face].Box
                && sequential[index].Faces[face].StoredEmbedding().SequenceEqual(concurrent[index].Faces[face].StoredEmbedding()), "Concurrent analysis must give the same boxes and embeddings.");
      }
    }
  }

  private static void BatchesEmbedLikeSingleFaces(FaceEmbedder embedder, IReadOnlyList<ReferencePicture> reference)
  {
    var picture = reference.OrderByDescending(entry => entry.Faces.Count).First();
    var crops = picture.Faces.Select(face => FaceAlignment.Warp(picture.Picture, FaceAlignment.EstimateSimilarity(face.Landmarks))).ToList();
    Require(crops.Count > FaceEmbedder.BatchSize, "The batch test needs more faces than one batch.");
    var batched = embedder.Embed(crops);
    for (var index = 0; index < crops.Count; index++)
    {
      var single = embedder.Embed(new[] { crops[index] })[0];
      Require(System.Numerics.Tensors.TensorPrimitives.CosineSimilarity(single, batched[index]) > 0.99999f, "A face embedded in a batch must equal the same face embedded alone.");
    }
  }

  private static void EmbeddingsTellPeopleApart(string repoRoot, FaceAnalyzer analyzer)
  {
    // Labelled public faces: up to three pictures each of the first 40 people with two or more.
    var root = Path.Combine(repoRoot, "testdata", "corpora", "faces", "photos", "lfw");
    var people = Directory.GetDirectories(root)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => Directory.GetFiles(path, "*.jpg").OrderBy(file => file, StringComparer.Ordinal).Take(3).ToArray())
            .Where(files => files.Length >= 2)
            .Take(40)
            .ToList();
    Require(people.Count == 40, "The faces corpus must hold 40 people with two or more pictures.");
    var embeddings = new List<(int Person, sbyte[] Embedding)>();
    for (var person = 0; person < people.Count; person++)
    {
      foreach (var file in people[person])
      {
        var picture = PhotoPixels.Face(file);
        var faces = analyzer.Analyze(picture, 1).Faces;
        // The labelled person is the face nearest the picture's centre.
        var face = faces.OrderBy(face => Math.Pow(face.Box.CenterX - 0.5, 2) + Math.Pow(face.Box.CenterY - 0.5, 2)).FirstOrDefault();
        Require(face is not null, $"A face must be found in {Path.GetFileName(file)}.");
        embeddings.Add((person, face!.StoredEmbedding()));
      }
    }

    int same = 0, sameRight = 0, different = 0, differentRight = 0;
    for (var a = 0; a < embeddings.Count; a++)
    {
      for (var b = a + 1; b < embeddings.Count; b++)
      {
        var cosine = FaceEmbedder.Cosine(embeddings[a].Embedding, embeddings[b].Embedding);
        if (embeddings[a].Person == embeddings[b].Person)
        {
          same++;
          sameRight += cosine >= 0.4 ? 1 : 0;
        }
        else
        {
          different++;
          differentRight += cosine < 0.4 ? 1 : 0;
        }
      }
    }

    Console.WriteLine($"Face embeddings at similarity 0.40: {sameRight} of {same} same-person pairs and {differentRight} of {different} different-person pairs right.");
    Require(sameRight >= same * 0.95, "At least 95% of same-person pairs must reach similarity 0.40.");
    Require(differentRight >= different * 0.999, "At least 99.9% of different-person pairs must stay under similarity 0.40.");
  }

  private sealed record ReferenceFace(float[] Rect, float[] Landmarks, double Score, int Px, double Sharpness, double Yaw, sbyte[] Embedding);

  private sealed record ReferencePicture(string Source, FacePicture Picture, double PixelScale, IReadOnlyList<ReferenceFace> Faces);

  private static IReadOnlyList<ReferencePicture> LoadReference(string repoRoot)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, ReferencePath)));
    var pictures = new List<ReferencePicture>();
    foreach (var entry in document.RootElement.GetProperty("pictures").EnumerateArray())
    {
      var source = entry.GetProperty("source").GetString()!;
      var path = Path.Combine(repoRoot, "testdata", "corpora", source);
      var large = entry.GetProperty("tier").ValueKind == JsonValueKind.String;
      var picture = large ? LargeTier(path) : PhotoPixels.Face(path);
      Require(Convert.ToHexStringLower(MD5.HashData(picture.Rgb)) == entry.GetProperty("rgb_md5").GetString(), $"{source} must decode to the reference's pixels.");
      var minimumSide = entry.GetProperty("minimum_side").GetDouble();
      var faces = entry.GetProperty("faces").EnumerateArray().Select(face => new ReferenceFace(
              face.GetProperty("rect").EnumerateArray().Select(value => value.GetSingle()).ToArray(),
              face.GetProperty("landmarks").EnumerateArray().Select(value => value.GetSingle()).ToArray(),
              face.GetProperty("score").GetDouble(),
              face.GetProperty("px").GetInt32(),
              face.GetProperty("sharpness").GetDouble(),
              face.GetProperty("yaw").GetDouble(),
              Convert.FromBase64String(face.GetProperty("embedding").GetString()!).Select(value => unchecked((sbyte)value)).ToArray())).ToList();
      pictures.Add(new ReferencePicture(source, picture, minimumSide / new FaceDetectionOptions().MinimumSidePixels, faces));
    }

    return pictures;
  }

  /// <summary>The large tier as the thumbnail stage stores it: Lanczos3 to 1024 px, JPEG quality 88, decoded.</summary>
  internal static FacePicture LargeTier(string path)
  {
    using var decoded = Image.NewFromBuffer(LargeTierJpeg(path));
    return PhotoPixels.Face(decoded);
  }

  /// <summary>The large tier as the thumbnail stage stores it: Lanczos3 to 1024 px, JPEG quality 88.</summary>
  internal static byte[] LargeTierJpeg(string path)
  {
    using var original = Image.NewFromFile(path);
    using var upright = original.Autorot();
    var scale = 1024 / (double)Math.Max(upright.Width, upright.Height);
    var width = (int)Math.Round(upright.Width * scale);
    var height = (int)Math.Round(upright.Height * scale);
    using var resized = upright.Resize(width / (double)upright.Width, kernel: Enums.Kernel.Lanczos3, vscale: height / (double)upright.Height);
    return resized.JpegsaveBuffer(q: 88, interlace: false, keep: Enums.ForeignKeep.None);
  }

  /// <summary>An RGB pattern: band c of pixel (x, y) is (37x + 91y + 53c) mod 256.</summary>
  private static FacePicture Pattern(int width, int height)
  {
    var rgb = new byte[width * height * 3];
    for (var y = 0; y < height; y++)
    {
      for (var x = 0; x < width; x++)
      {
        for (var band = 0; band < 3; band++)
        {
          rgb[(((y * width) + x) * 3) + band] = (byte)(((37 * x) + (91 * y) + (53 * band)) % 256);
        }
      }
    }

    return new FacePicture(width, height, rgb);
  }

  private static FaceDetection Detection(float x, float y, float width, float height, float score) =>
          new(x, y, width, height, new float[10], score);

  /// <summary>
  /// An encoder that gives each attribute value its own axis: every prompt of a value embeds to that
  /// axis, so a value's mean direction is the axis itself.
  /// </summary>
  private sealed class AxisEncoder : IFaceAttributeEncoder
  {
    public const int Dimensions = 24;
    public const float Scale = 10f;
    private readonly List<string> values = FaceAttributeLabels.Groups.SelectMany(group => group.Values.Select(value => value.Value)).ToList();

    public List<string> Texts { get; } = new();

    /// <summary>The priority each call of <see cref="EmbedImages"/> was given, in order.</summary>
    public List<ModelWorkPriority> Priorities { get; } = new();

    public string ModelVersion => "axes";

    public float LogitScale => Scale;

    public int AxisOf(string value) => values.IndexOf(value);

    /// <summary>A large crop points at "smiling", a smaller one at "neutral".</summary>
    public IReadOnlyList<float[]> EmbedImages(IReadOnlyList<FacePicture> crops, ModelWorkPriority priority)
    {
      Priorities.Add(priority);
      return crops.Select(crop =>
      {
        var vector = new float[Dimensions];
        vector[AxisOf("smiling")] = crop.Width >= 90 ? 0.5f : 0.1f;
        vector[AxisOf("neutral")] = crop.Width >= 90 ? 0.1f : 0.5f;
        return vector;
      }).ToList();
    }

    public IReadOnlyList<float[]> EmbedTexts(IReadOnlyList<string> texts)
    {
      Texts.AddRange(texts);
      return texts.Select(text =>
      {
        var value = FaceAttributeLabels.Groups.SelectMany(group => group.Values).First(entry => FaceAttributeLabels.Texts(entry).Contains(text));
        var vector = new float[Dimensions];
        vector[AxisOf(value.Value)] = 1;
        return vector;
      }).ToList();
    }
  }

  private static bool Close(double actual, double expected, double tolerance = 1e-6) => Math.Abs(actual - expected) <= tolerance;

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static T RequireThrows<T>(Action action, string message)
          where T : Exception
  {
    try
    {
      action();
    }
    catch (T exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }
}
