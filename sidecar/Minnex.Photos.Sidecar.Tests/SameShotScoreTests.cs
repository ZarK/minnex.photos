using System.Numerics;
using Minnex.Photos.Sidecar;

internal static class SameShotScoreTests
{
  public static void Run(string repoRoot)
  {
    FftMatchesDirectTransform();
    OptimalLengthsHaveOnlySmallFactors();
    ResizeAveragesAreas();
    TurnsComposeToIdentity();
    PhaseCorrelationFindsShifts();
    IdenticalAndEditedCopiesScoreHigh();
    TurnedCopyMatchesInItsTurn();
    MovedContentScoresLow();
    FlatPicturesHaveNoScore();
    ShapesTooDifferentHaveNoScore();
    CacheReadsEachPictureOnce();
    UnreadablePicturesHaveNoScore();
  }

  private static void UnreadablePicturesHaveNoScore()
  {
    var folder = Path.Combine(Path.GetTempPath(), "minnex.photos", "same-shot-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var broken = Path.Combine(folder, "broken.jpg");
      File.WriteAllBytes(broken, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00 });
      Require(SameShotPicture.TryLoad(broken) is null, "A file the decoder refuses gives no picture.");
      Require(SameShotPicture.TryLoad(Path.Combine(folder, "missing.jpg")) is null, "A missing file gives no picture.");
      var good = Path.Combine(folder, "good.png");
      var picture = Scene(64, 48, seed: 3);
      using (var image = NetVips.Image.NewFromMemory(picture.Pixels, 64, 48, 1, NetVips.Enums.BandFormat.Uchar))
      {
        image.WriteToFile(good);
      }

      var read = SameShotPicture.TryLoad(good);
      Require(read is { Width: 64, Height: 48 } && read.Pixels.SequenceEqual(picture.Pixels), "A lossless gray picture reads back pixel for pixel.");
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  private static void CacheReadsEachPictureOnce()
  {
    var reads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
    var picture = Scene(320, 240, seed: 6);
    var cache = new SameShotPictureCache(
            id =>
            {
              reads.AddOrUpdate(id, 1, (_, count) => count + 1);
              return id == "unreadable" ? null : picture;
            },
            capacity: 3);
    Parallel.For(0, 64, _ => cache.Get("a"));
    Require(reads["a"] == 1 && cache.Loads == 1, "Workers asking for one picture at once read it once.");
    Require(cache.Score("a", "b") > 0.99, "The cache scores pairs of its pictures.");
    Require(cache.Score("a", "unreadable") is null, "A picture that cannot be read gives no score.");
    // Used last: "unreadable", then "a", then "b"; a fourth picture pushes "b" out.
    cache.Get("c");
    Require(cache.Count == 3, "The cache keeps at most its capacity.");
    cache.Get("a");
    cache.Get("b");
    Require(reads["a"] == 1 && reads["b"] == 2, "The least recently used picture left and is read again when asked for.");
  }

  private static void FftMatchesDirectTransform()
  {
    var random = new Random(3);
    foreach (var (length, batch) in new[] { (2, 1), (3, 1), (4, 9), (5, 8), (12, 3), (30, 17), (64, 8), (90, 1), (135, 2), (384, 9) })
    {
      var real = new float[length * batch];
      var imaginary = new float[length * batch];
      for (var index = 0; index < real.Length; index++)
      {
        real[index] = (float)((random.NextDouble() * 2) - 1);
        imaginary[index] = (float)((random.NextDouble() * 2) - 1);
      }

      var expected = new Complex[length * batch];
      for (var b = 0; b < batch; b++)
      {
        for (var k = 0; k < length; k++)
        {
          var sum = Complex.Zero;
          for (var n = 0; n < length; n++)
          {
            sum += new Complex(real[(n * batch) + b], imaginary[(n * batch) + b]) * Complex.FromPolarCoordinates(1, -2 * Math.PI * k * n / length);
          }

          expected[(k * batch) + b] = sum;
        }
      }

      var forwardReal = (float[])real.Clone();
      var forwardImaginary = (float[])imaginary.Clone();
      MixedRadixFft.Transform(forwardReal, forwardImaginary, length, batch, inverse: false, new float[real.Length], new float[real.Length]);
      for (var index = 0; index < expected.Length; index++)
      {
        var error = Complex.Abs(expected[index] - new Complex(forwardReal[index], forwardImaginary[index]));
        Require(error < 1e-3 * Math.Sqrt(length), $"FFT of length {length} (batch {batch}) must match the direct DFT; error {error} at {index}.");
      }

      // The unscaled inverse brings the input back times the length.
      MixedRadixFft.Transform(forwardReal, forwardImaginary, length, batch, inverse: true, new float[real.Length], new float[real.Length]);
      for (var index = 0; index < real.Length; index++)
      {
        Require(
                Math.Abs((forwardReal[index] / length) - real[index]) < 1e-4 && Math.Abs((forwardImaginary[index] / length) - imaginary[index]) < 1e-4,
                $"The inverse FFT of length {length} must return the input.");
      }
    }
  }

  private static void OptimalLengthsHaveOnlySmallFactors()
  {
    Require(MixedRadixFft.OptimalLength(384) == 384 && MixedRadixFft.OptimalLength(287) == 288, "384 and 288 are FFT-friendly; 287 rounds up to 288.");
    Require(MixedRadixFft.OptimalLength(211) == 216 && MixedRadixFft.OptimalLength(97) == 100 && MixedRadixFft.OptimalLength(1) == 1, "Lengths round up to the next product of 2, 3 and 5.");
  }

  private static void ResizeAveragesAreas()
  {
    var source = new byte[] { 0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150 };
    var halved = GrayResize.Resize(source, 4, 4, 2, 2);
    // Whole 2 × 2 blocks: (0 + 10 + 40 + 50 + 2) / 4 = 25, and so on.
    Require(halved.SequenceEqual(new byte[] { 25, 45, 105, 125 }), $"Whole blocks must average: {string.Join(',', halved)}.");

    var constant = Enumerable.Repeat((byte)77, 17 * 13).ToArray();
    var odd = GrayResize.Resize(constant, 17, 13, 7, 5);
    Require(odd.All(value => value == 77), "Area weights of a partial-pixel shrink must sum to one.");
    var grown = GrayResize.Resize(constant, 17, 13, 17, 14);
    Require(grown.All(value => value == 77), "Growing one side must keep a constant picture constant.");

    // A step edge shrunk by 3/2: the output pixel straddling it takes the average of the areas it covers.
    var step = new byte[] { 0, 0, 90, 90, 90, 90 };
    var shrunk = GrayResize.Resize(step, 6, 1, 4, 1);
    Require(shrunk.SequenceEqual(new byte[] { 0, 60, 90, 90 }), $"Partial pixels must weigh by the share they cover: {string.Join(',', shrunk)}.");
  }

  private static void TurnsComposeToIdentity()
  {
    var source = Enumerable.Range(0, 12).Select(value => (byte)value).ToArray();
    var once = GrayResize.Turn(source, 4, 3, 1);
    // Counterclockwise: the right column (3, 7, 11) becomes the top row.
    Require(once.Take(3).SequenceEqual(new byte[] { 3, 7, 11 }), $"A quarter turn counterclockwise must put the right column on top: {string.Join(',', once)}.");
    var twice = GrayResize.Turn(once, 3, 4, 1);
    Require(twice.SequenceEqual(GrayResize.Turn(source, 4, 3, 2)), "Two quarter turns must equal a half turn.");
    var back = GrayResize.Turn(GrayResize.Turn(source, 4, 3, 3), 3, 4, 1);
    Require(back.SequenceEqual(source), "Three quarter turns and one more must give the picture back.");
  }

  /// <summary>
  /// The shifts are checked against OpenCV's phaseCorrelate on the same arrays (4.13, run on these textures):
  /// the 5 × 5 centroid it takes around the peak leans a few tenths of a pixel off a whole shift, and the
  /// engine must lean the same way.
  /// </summary>
  private static void PhaseCorrelationFindsShifts()
  {
    var (width, height) = (120, 90);
    var first = Texture(width, height, seed: 1);
    var cases = new[]
    {
      (Dx: 0, Dy: 0, OpenCvX: 0.0, OpenCvY: 0.0),
      (Dx: 5, Dy: -3, OpenCvX: 5.3685, OpenCvY: -2.6491),
      (Dx: -7, Dy: 4, OpenCvX: -6.8010, OpenCvY: 4.4234),
      (Dx: 2, Dy: 11, OpenCvX: 2.0366, OpenCvY: 11.2278),
    };
    foreach (var (dx, dy, openCvX, openCvY) in cases)
    {
      // The second picture is the first moved by (dx, dy); what enters from the edge is new texture.
      var fresh = Texture(width, height, seed: 9);
      var second = new float[first.Length];
      for (var y = 0; y < height; y++)
      {
        for (var x = 0; x < width; x++)
        {
          var sx = x - dx;
          var sy = y - dy;
          second[(y * width) + x] = sx >= 0 && sx < width && sy >= 0 && sy < height ? first[(sy * width) + sx] : fresh[(y * width) + x];
        }
      }

      var (foundX, foundY) = PhaseCorrelation.Shift(first, second, width, height);
      Require(
              Math.Abs(foundX - openCvX) < 1e-3 && Math.Abs(foundY - openCvY) < 1e-3,
              $"The shift for ({dx}, {dy}) must equal OpenCV's ({openCvX}, {openCvY}); found ({foundX:F4}, {foundY:F4}).");

      // Moved back, the picture matches the first wherever the shift did not bring in new content.
      var aligned = SameShotScore.Translate(second, width, height, foundX, foundY);
      const int Margin = 12;
      var interior = (Width: width - (2 * Margin), Height: height - (2 * Margin));
      var score = SameShotScore.Blocks(Interior(first, width, Margin), Interior(aligned, width, Margin), interior.Width, interior.Height);
      Require(score > 0.93, $"The aligned picture must match block by block after a ({dx}, {dy}) shift, got {score:F3}.");
    }
  }

  private static void IdenticalAndEditedCopiesScoreHigh()
  {
    var picture = Scene(640, 480, seed: 2);
    var same = SameShotScore.Compute(picture, picture);
    Require(same.Score > 0.999 && same.QuarterTurns == 0, $"A picture is its own same shot, got {same.Score}.");

    // A tone edit: gamma, contrast and a brightness lift; a smaller copy of it.
    var edited = Map(picture, value => Math.Clamp((255 * Math.Pow(value / 255.0, 0.7) * 0.8) + 30, 0, 255));
    var result = SameShotScore.Compute(picture, edited);
    Require(result.Score > 0.95, $"A tone edit must stay the same shot, got {result.Score}.");
    var small = SameShotPicture.FromGray(160, 120, GrayResize.Resize(edited.Pixels, edited.Width, edited.Height, 160, 120));
    var smallResult = SameShotScore.Compute(picture, small);
    Require(smallResult.Score > 0.9, $"A small tone-edited copy must stay the same shot, got {smallResult.Score}.");
  }

  private static void TurnedCopyMatchesInItsTurn()
  {
    var picture = Scene(600, 400, seed: 5);
    var turned = SameShotPicture.FromGray(400, 600, GrayResize.Turn(picture.Pixels, 600, 400, 1));
    var result = SameShotScore.Compute(picture, turned);
    Require(result.Score > 0.99 && result.QuarterTurns == 3, $"A copy turned a quarter must match when turned back, got {result.Score} at {result.QuarterTurns}.");
  }

  private static void MovedContentScoresLow()
  {
    // Another frame: the same background with one part changed, as a hand or a face moves between frames.
    var picture = Scene(640, 480, seed: 8);
    var pixels = (byte[])picture.Pixels.Clone();
    var patch = Scene(160, 160, seed: 99).Pixels;
    for (var y = 0; y < 160; y++)
    {
      for (var x = 0; x < 160; x++)
      {
        pixels[((y + 60) * 640) + x + 300] = patch[(y * 160) + x];
      }
    }

    var moved = SameShotPicture.FromGray(640, 480, pixels);
    var result = SameShotScore.Compute(picture, moved);
    Require(result.Score < SameShotScore.Threshold, $"A frame where one part changed must not be the same shot, got {result.Score}.");
    var other = SameShotScore.Compute(picture, Scene(640, 480, seed: 21));
    Require(other.Score < 0.5, $"Unrelated pictures must score low, got {other.Score}.");
  }

  private static void FlatPicturesHaveNoScore()
  {
    var flat = SameShotPicture.FromGray(200, 150, Enumerable.Repeat((byte)128, 200 * 150).ToArray());
    var result = SameShotScore.Compute(flat, flat);
    Require(result.Score is null && !result.IsSameShot, "Pictures without detail have no score, which is not a match.");
  }

  private static void ShapesTooDifferentHaveNoScore()
  {
    var wide = Scene(400, 200, seed: 4);
    var square = Scene(300, 300, seed: 4);
    Require(SameShotScore.Compute(wide, square).Score is null, "Shapes more than 3% apart in every turn have no direct score.");
  }

  private static float[] Interior(float[] values, int width, int margin)
  {
    var height = values.Length / width;
    var result = new List<float>();
    for (var y = margin; y < height - margin; y++)
    {
      for (var x = margin; x < width - margin; x++)
      {
        result.Add(values[(y * width) + x]);
      }
    }

    return result.ToArray();
  }

  /// <summary>Random smooth detail: sums of a few sine waves plus noise, never flat.</summary>
  private static float[] Texture(int width, int height, int seed)
  {
    var random = new Random(seed);
    var waves = Enumerable.Range(0, 6).Select(_ => (fx: random.NextDouble() * 0.3, fy: random.NextDouble() * 0.3, phase: random.NextDouble() * 6)).ToArray();
    var values = new float[width * height];
    for (var y = 0; y < height; y++)
    {
      for (var x = 0; x < width; x++)
      {
        var value = waves.Sum(wave => Math.Sin((wave.fx * x) + (wave.fy * y) + wave.phase));
        values[(y * width) + x] = (float)(128 + (18 * value) + (random.NextDouble() * 20));
      }
    }

    return values;
  }

  private static SameShotPicture Scene(int width, int height, int seed)
  {
    var texture = Texture(width, height, seed);
    return SameShotPicture.FromGray(width, height, texture.Select(value => (byte)Math.Clamp(value, 0, 255)).ToArray());
  }

  private static SameShotPicture Map(SameShotPicture picture, Func<double, double> map) =>
          SameShotPicture.FromGray(picture.Width, picture.Height, picture.Pixels.Select(value => (byte)Math.Round(map(value))).ToArray());

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
