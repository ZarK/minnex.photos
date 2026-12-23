using System.Text.Json;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// Text lines from a probability map and the pixels of their cut-outs, against independent
/// references: regions, hulls, minimum-area rectangles, box scores and growth, reading order, and
/// OpenCV's own resizes, cubic warps and polygon fills (testdata/expected/ai/text-reading-pixels).
/// </summary>
internal static class TextLineGeometryTests
{
  public static void Run(string repoRoot)
  {
    LabelsRegionsWithEightConnectivity();
    FindsTheRectangleOfLeastArea();
    FindsRectanglesLikeTheReference(repoRoot);
    FindsScoresAndGrowsTextBoxes();
    PutsBoxesInReadingOrder();
    TurnsPicturesByQuarterAndHalfTurns();
    ResizesAndWarpsLikeTheReference(repoRoot);
    FillsPolygonsLikeTheReference(repoRoot);
  }

  private static void LabelsRegionsWithEightConnectivity()
  {
    const int width = 8;
    var map = new float[width * 5];
    void Set(int x, int y) => map[(y * width) + x] = 1;
    // A diagonal chain joins into one region; a pixel two columns away stays apart.
    Set(0, 0);
    Set(1, 1);
    Set(2, 2);
    Set(5, 2);
    Set(6, 3);
    Set(6, 4);
    Set(7, 0);
    var regions = TextBoxDetection.LabelRegions(map, width, 5, 0.5f, 100);
    Require(regions.Count == 3, $"Diagonal neighbours are one region; got {regions.Count} regions.");
    Require(regions[0].OrderBy(point => point.Y).Select(point => point.Y).SequenceEqual(new[] { 0, 1, 2 }), "Regions are listed in the order their first pixel appears, row after row.");
    Require(TextBoxDetection.LabelRegions(map, width, 5, 0.5f, 2).Count == 2, "At most the given number of regions are read.");
  }

  private static void FindsTheRectangleOfLeastArea()
  {
    // A 40 x 10 rectangle turned 30 degrees about (50, 50), its outline sampled every pixel.
    var points = new List<(int X, int Y)>();
    var cos = Math.Cos(Math.PI / 6);
    var sin = Math.Sin(Math.PI / 6);
    for (var u = -20.0; u <= 20; u += 0.5)
    {
      for (var v = -5.0; v <= 5; v += 0.5)
      {
        points.Add(((int)Math.Round(50 + (u * cos) - (v * sin)), (int)Math.Round(50 + (u * sin) + (v * cos))));
      }
    }

    var rectangle = OpenCvRectangles.MinAreaRect(points);
    var (longSide, shortSide) = (Math.Max(rectangle.Width, rectangle.Height), Math.Min(rectangle.Width, rectangle.Height));
    Require(Math.Abs(longSide - 40) < 1.5 && Math.Abs(shortSide - 10) < 1.5, $"The rectangle of a turned 40 x 10 box is about 40 x 10; got {longSide:F2} x {shortSide:F2}.");
    Require(Math.Abs(rectangle.CenterX - 50) < 0.5 && Math.Abs(rectangle.CenterY - 50) < 0.5 && rectangle.Angle >= -90 && rectangle.Angle < 0, $"The rectangle is centred on the box, its angle in [-90, 0); got {rectangle}.");
    var (corners, boxShortSide) = TextBoxDetection.Box(rectangle);
    var angle = Math.Atan2(corners[1].Y - corners[0].Y, corners[1].X - corners[0].X) * 180 / Math.PI;
    Require(Math.Abs(angle - 30) < 2 && boxShortSide == TextBoxDetection.Snap(shortSide), $"The box's top edge runs at the box's angle; got {angle:F1} degrees.");
    Require(OpenCvRectangles.MinAreaRect(new List<(int X, int Y)> { (3, 4) }) is { Width: 0, Height: 0, CenterX: 3, CenterY: 4 }, "A single pixel has an empty rectangle.");
    var row = OpenCvRectangles.MinAreaRect(new List<(int X, int Y)> { (3, 4), (9, 4), (6, 4) });
    Require(Math.Max(row.Width, row.Height) == 6 && Math.Min(row.Width, row.Height) == 0, $"Pixels in a row have a rectangle as long as the row and no wider; got {row}.");
  }

  /// <summary>
  /// Convex hulls, minimum-area rectangles and rectangle corners of 400 point sets must equal OpenCV's
  /// to the last bit of single precision (testdata/expected/ai/text-reading-pixels/rectangles.json):
  /// whole-pixel region points, the whole-pixel corners of turned boxes, single-precision corners and
  /// loose points, and the degenerate sets of one point, a row, a column and a repeated diagonal.
  /// </summary>
  private static void FindsRectanglesLikeTheReference(string repoRoot)
  {
    using var references = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repoRoot, "testdata", "expected", "ai", "text-reading-pixels", "rectangles.json")));
    static (float X, float Y)[] Points(JsonElement points) =>
        points.EnumerateArray().Select(point => ((float)point[0].GetDouble(), (float)point[1].GetDouble())).ToArray();
    var checkedSets = 0;
    foreach (var set in references.RootElement.GetProperty("rectangles").EnumerateArray())
    {
      var integer = set.GetProperty("integer").GetBoolean();
      var points = Points(set.GetProperty("points"));
      var described = $"[{string.Join(", ", points)}]";
      var hull = OpenCvRectangles.ConvexHull(points, floatingPoint: !integer).Select(index => points[index]).ToArray();
      Require(hull.SequenceEqual(Points(set.GetProperty("hull"))), $"The hull of {described} must be OpenCV's, in its order; got [{string.Join(", ", hull)}].");
      var rectangle = integer ? OpenCvRectangles.MinAreaRect(points.Select(point => ((int)point.X, (int)point.Y)).ToList()) : OpenCvRectangles.MinAreaRect(points);
      var expected = set.GetProperty("rectangle").EnumerateArray().Select(value => (float)value.GetDouble()).ToArray();
      Require(rectangle == new RotatedRectangle(expected[0], expected[1], expected[2], expected[3], expected[4]), $"The rectangle of {described} must be OpenCV's ({string.Join(", ", expected)}); got {rectangle}.");
      Require(OpenCvRectangles.BoxPoints(rectangle).SequenceEqual(Points(set.GetProperty("corners"))), $"The corners of the rectangle of {described} must be OpenCV's.");
      checkedSets++;
    }

    Require(checkedSets == 400, $"The reference holds 400 point sets; read {checkedSets}.");
  }

  /// <summary>
  /// A map with a level line, a turned line, a faint region and a speck: the two lines become boxes
  /// scored by their mean probability and grown by area x 1.5 / perimeter on every side; the faint
  /// region is dropped for its score and the speck for its size.
  /// </summary>
  private static void FindsScoresAndGrowsTextBoxes()
  {
    const int width = 200;
    const int height = 120;
    var map = new float[width * height];
    Array.Fill(map, 0.05f);
    for (var y = 20; y < 30; y++)
    {
      for (var x = 20; x < 100; x++)
      {
        map[(y * width) + x] = 0.9f;
      }
    }

    for (var y = 70; y < 80; y++)
    {
      for (var x = 120; x < 180; x++)
      {
        map[(y * width) + x] = 0.35f;
      }
    }

    map[(100 * width) + 10] = 0.95f;
    map[(101 * width) + 11] = 0.95f;
    var boxes = TextBoxDetection.FindBoxes(map, width, height, width * 2, height * 2, new TextDetectionSettings());
    Require(boxes.Count == 1, $"Only the level line is a text box; got {boxes.Count}.");
    var box = boxes[0];
    Require(Math.Abs(box.Score - 0.9) < 0.02, $"The box scores the mean probability inside it; got {box.Score:F3}.");

    // Pixels 20..99 x 20..29 span 79 x 9 between pixel centres; grown by 79 x 9 x 1.5 / 176 on every side, then doubled.
    var distance = 79.0 * 9 * 1.5 / (2 * (79 + 9));
    Require(
        Math.Abs(box.TopLeft.X - Math.Round(2 * (20 - distance))) <= 1 && Math.Abs(box.TopLeft.Y - Math.Round(2 * (20 - distance))) <= 1
        && Math.Abs(box.BottomRight.X - Math.Round(2 * (99 + distance))) <= 1 && Math.Abs(box.BottomRight.Y - Math.Round(2 * (29 + distance))) <= 1,
        $"The box is grown by its unclip distance and scaled to the picture; got {box.TopLeft} to {box.BottomRight}.");
  }

  private static void PutsBoxesInReadingOrder()
  {
    static TextBox At(double x, double y) => new(new(x, y), new(x + 30, y), new(x + 30, y + 10), new(x, y + 10), 1);
    var boxes = new[] { At(200, 105), At(10, 100), At(100, 108), At(10, 40), At(300, 130) };
    var ordered = TextBoxDetection.ReadingOrder(boxes);
    Require(
        ordered.Select(box => box.TopLeft).SequenceEqual(new[] { new TextPoint(10, 40), new TextPoint(10, 100), new TextPoint(100, 108), new TextPoint(200, 105), new TextPoint(300, 130) }),
        $"Boxes read top to bottom, and left to right when their tops are within {TextBoxDetection.SameLineTolerance} pixels; got {string.Join(", ", ordered.Select(box => box.TopLeft))}.");
  }

  private static void TurnsPicturesByQuarterAndHalfTurns()
  {
    // 3 x 2 pixels numbered 1..6 row after row, in each channel.
    var picture = new BgrPixels(3, 2, Enumerable.Range(1, 6).SelectMany(value => new[] { (byte)value, (byte)(value + 10), (byte)(value + 20) }).ToArray());
    var quarter = TextLinePixels.RotateCounterClockwise(picture);
    Require(quarter.Width == 2 && quarter.Height == 3 && quarter.Data.Where((_, index) => index % 3 == 0).SequenceEqual(new byte[] { 3, 6, 2, 5, 1, 4 }), "A quarter turn counter-clockwise puts the right column on top.");
    var half = TextLinePixels.RotateHalfTurn(picture);
    Require(half.Data.Where((_, index) => index % 3 == 1).SequenceEqual(new byte[] { 16, 15, 14, 13, 12, 11 }), "A half turn reverses the pixels and keeps the channels.");
  }

  /// <summary>
  /// The bilinear resize and the cubic perspective warp against OpenCV's own output on a picture of
  /// noise, edges and gradients (testdata/expected/ai/text-reading-pixels): both must be exact.
  /// </summary>
  private static void ResizesAndWarpsLikeTheReference(string repoRoot)
  {
    var folder = Path.Combine(repoRoot, "testdata", "expected", "ai", "text-reading-pixels");
    using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "manifest.json")));
    var source = Load(Path.Combine(folder, manifest.RootElement.GetProperty("source").GetString()!));
    var checks = 0;
    foreach (var resize in manifest.RootElement.GetProperty("resizes").EnumerateArray())
    {
      var expected = Load(Path.Combine(folder, resize.GetProperty("file").GetString()!));
      var actual = TextLinePixels.Resize(source, expected.Width, expected.Height);
      var (largest, differing) = Differences(expected, actual);
      Require(largest == 0, $"The resize to {expected.Width} x {expected.Height} equals OpenCV's; the largest difference is {largest} ({differing} values differ).");
      checks++;
    }

    foreach (var warp in manifest.RootElement.GetProperty("warps").EnumerateArray())
    {
      var expected = Load(Path.Combine(folder, warp.GetProperty("file").GetString()!));
      var corners = warp.GetProperty("corners").EnumerateArray().Select(point => new TextPoint(point[0].GetSingle(), point[1].GetSingle())).ToArray();
      var actual = TextLinePixels.Warp(source, corners, expected.Width, expected.Height);
      var (largest, differing) = Differences(expected, actual);
      Require(largest == 0, $"The warp of {expected.Width} x {expected.Height} equals OpenCV's; the largest difference is {largest} ({differing} values differ).");
      checks++;
    }

    Require(checks >= 6, "The reference holds resizes and warps.");
  }

  /// <summary>
  /// Box scores average the map over a polygon filled as OpenCV fills one: 300 triangles and
  /// quadrilaterals with corners inside or on the edge of their mask must fill exactly as OpenCV filled
  /// them (testdata/expected/ai/text-reading-pixels/polygon-masks.json).
  /// </summary>
  private static void FillsPolygonsLikeTheReference(string repoRoot)
  {
    using var references = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repoRoot, "testdata", "expected", "ai", "text-reading-pixels", "polygon-masks.json")));
    var checkedPolygons = 0;
    foreach (var polygon in references.RootElement.GetProperty("polygons").EnumerateArray())
    {
      var width = polygon.GetProperty("width").GetInt32();
      var height = polygon.GetProperty("height").GetInt32();
      var points = polygon.GetProperty("points").EnumerateArray().Select(point => (point[0].GetInt32(), point[1].GetInt32())).ToArray();
      var mask = PolygonMask.Fill(points, width, height);
      var row = 0;
      foreach (var runs in polygon.GetProperty("runs").EnumerateArray())
      {
        var expected = new bool[width];
        foreach (var run in runs.EnumerateArray())
        {
          for (var x = run[0].GetInt32(); x < run[1].GetInt32(); x++)
          {
            expected[x] = true;
          }
        }

        Require(mask.AsSpan(row * width, width).SequenceEqual(expected), $"The polygon [{string.Join(", ", points)}] in {width} x {height} must fill row {row} as OpenCV did.");
        row++;
      }

      checkedPolygons++;
    }

    Require(checkedPolygons == 300, $"The reference holds 300 polygons; read {checkedPolygons}.");
  }

  /// <summary>A picture file decoded to 8-bit blue, green, red, as the fixtures hold it.</summary>
  private static BgrPixels Load(string path)
  {
    using var image = Image.NewFromFile(path);
    using var bytes = image.Cast(Enums.BandFormat.Uchar);
    using var blue = bytes[2];
    using var green = bytes[1];
    using var red = bytes[0];
    using var bgr = blue.Bandjoin(green, red);
    return new BgrPixels(bgr.Width, bgr.Height, bgr.WriteToMemory<byte>());
  }

  private static (int Largest, int Differing) Differences(BgrPixels expected, BgrPixels actual)
  {
    Require(expected.Width == actual.Width && expected.Height == actual.Height, "The pictures must have the same size.");
    var largest = 0;
    var differing = 0;
    for (var index = 0; index < expected.Data.Length; index++)
    {
      var difference = Math.Abs(expected.Data[index] - actual.Data[index]);
      largest = Math.Max(largest, difference);
      differing += difference > 0 ? 1 : 0;
    }

    return (largest, differing);
  }

  private static void Require(bool condition, string message) => ModelTestSupport.Require(condition, message);
}
