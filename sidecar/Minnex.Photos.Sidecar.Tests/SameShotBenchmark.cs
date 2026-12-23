using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// The name-free benchmark of the same-shot score on public photos (INRIA Holidays, testdata/corpora/retrieval).
/// Positives are copies made in memory from the first photo of each Holidays group: a chat app's copy (1,600 px,
/// JPEG quality 55), crops, a quarter turn, a tone edit, black and white, a square crop and a 128 px thumbnail.
/// Negatives are two photos of one Holidays group taken by the same camera model 1 to 60 seconds apart, and frames
/// of public video clips (UCF101, HMDB51) 1 and 2 seconds apart, mostly from a still camera while people move.
/// Every file, original or made, goes through a large tier as the thumbnail stage makes it (Lanczos3 to at most
/// 1,024 pixels, JPEG quality 88) before the score reads it, as in the engine. MINNEX_SAMESHOT_DUMP names a folder
/// for a sample of the compared pictures (PGM) and their scores, to check against an independent implementation.
/// </summary>
internal static class SameShotBenchmark
{
  private const int LargeTier = 1024;
  internal static readonly string[] Kinds = { "chat", "crop90", "crop60", "turn", "tone", "bw", "square", "thumb128" };

  public static void Run(string repoRoot)
  {
    var folder = Path.Combine(repoRoot, "testdata", "corpora", "retrieval", "photos", "inria_holidays", "holidays");
    var files = Directory.GetFiles(folder, "*.jpg").OrderBy(path => path, StringComparer.Ordinal).ToArray();
    Require(files.Length > 1000, $"The Holidays photos must be materialized under {folder}.");
    var limit = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_SAMESHOT_GROUPS"), out var groupsLimit) ? groupsLimit : int.MaxValue;
    var groups = files.GroupBy(path => Path.GetFileName(path)[..4]).Take(limit).ToArray();

    var firsts = groups.Select(group => group.First()).ToHashSet(StringComparer.Ordinal);
    var clock = Stopwatch.StartNew();
    var pictures = new ConcurrentDictionary<string, SameShotPicture>();
    var captures = new ConcurrentDictionary<string, (string? Model, DateTime? Taken)>();
    Parallel.ForEach(groups.SelectMany(group => group), path =>
    {
      using var original = LibvipsRuntime.Open(path, Enums.Access.Random);
      captures[path] = (ReadText(original, "exif-ifd0-Model"), ReadTaken(original));
      using var upright = original.Autorot();
      pictures[Key(path, "original")] = Tier(upright);
      if (firsts.Contains(path))
      {
        foreach (var kind in Kinds)
        {
          using var copy = MakeCopy(upright, kind);
          pictures[Key(path, kind)] = Tier(copy);
        }
      }
    });
    var preparing = clock.Elapsed.TotalSeconds;

    var pairs = new List<(string Kind, string First, string Second)>();
    foreach (var group in groups)
    {
      var first = group.First();
      pairs.AddRange(Kinds.Select(kind => (kind, Key(first, "original"), Key(first, kind))));
      var members = group.ToArray();
      for (var left = 0; left < members.Length; left++)
      {
        for (var right = left + 1; right < members.Length; right++)
        {
          var (leftModel, leftTaken) = captures[members[left]];
          var (rightModel, rightTaken) = captures[members[right]];
          if (leftModel is null || leftModel != rightModel || leftTaken is null || rightTaken is null)
          {
            continue;
          }

          var seconds = Math.Abs((leftTaken.Value - rightTaken.Value).TotalSeconds);
          if (seconds is >= 1 and <= 60)
          {
            pairs.Add(("other frame", Key(members[left], "original"), Key(members[right], "original")));
          }
        }
      }
    }

    // Harder negatives: frames of public video clips 1 and 2 seconds apart, mostly from a still camera while
    // people move, as in a burst.
    var clips = Directory.GetFiles(Path.Combine(repoRoot, "testdata", "corpora", "video", "videos"), "*.avi", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Take(limit == int.MaxValue ? int.MaxValue : limit)
            .ToArray();
    Parallel.ForEach(clips, clip =>
    {
      foreach (var second in new[] { 1, 2, 4 })
      {
        var frame = VideoFrame(clip, second);
        if (frame is not null)
        {
          using var image = Image.NewFromBuffer(frame);
          pictures[Key(clip, $"frame{second}")] = Tier(image);
        }
      }
    });
    foreach (var clip in clips)
    {
      foreach (var (from, to) in new[] { (1, 2), (2, 4) })
      {
        if (pictures.ContainsKey(Key(clip, $"frame{from}")) && pictures.ContainsKey(Key(clip, $"frame{to}")))
        {
          pairs.Add(("video frame", Key(clip, $"frame{from}"), Key(clip, $"frame{to}")));
        }
      }
    }

    // Scoring alone, all pictures in memory: the rate a sweep reaches once pictures are decoded.
    var scores = new double?[pairs.Count];
    clock.Restart();
    Parallel.For(0, pairs.Count, index => scores[index] = SameShotScore.Compute(pictures[pairs[index].First], pictures[pairs[index].Second]).Score);
    var scoringSeconds = clock.Elapsed.TotalSeconds;
    clock.Restart();
    var serialCount = Math.Min(200, pairs.Count);
    for (var index = 0; index < serialCount; index++)
    {
      SameShotScore.Compute(pictures[pairs[index].First], pictures[pairs[index].Second]);
    }

    var serialSeconds = clock.Elapsed.TotalSeconds;
    Console.WriteLine(Invariant(
            $"Same-shot benchmark: {groups.Length} Holidays groups, {pictures.Count} pictures made in {preparing:F1} s; {pairs.Count} pairs scored in {scoringSeconds:F2} s = {pairs.Count / scoringSeconds:F0} pairs/s on {Environment.ProcessorCount} threads ({serialCount / serialSeconds:F0} pairs/s on one)."));
    foreach (var threshold in new[] { 0.80, SameShotScore.Threshold, 0.90 })
    {
      var line = new StringBuilder(Invariant($"  at {threshold:F2}:"));
      foreach (var kind in Kinds.Append("other frame").Append("video frame"))
      {
        var kindScores = pairs.Select((pair, index) => (pair.Kind, Score: scores[index])).Where(pair => pair.Kind == kind).Select(pair => pair.Score).ToArray();
        if (kindScores.Length == 0)
        {
          continue;
        }

        var joined = kindScores.Count(score => score >= threshold);
        line.Append(kind.EndsWith(" frame", StringComparison.Ordinal)
                ? Invariant($" | {kind}s joined {joined}/{kindScores.Length} = {100.0 * joined / kindScores.Length:F1}%")
                : Invariant($" {kind} missed {kindScores.Length - joined}/{kindScores.Length} = {100.0 * (kindScores.Length - joined) / kindScores.Length:F1}%;"));
      }

      Console.WriteLine(line.ToString());
    }

    var copyScores = pairs.Select((pair, index) => (pair.Kind, Score: scores[index])).Where(pair => !pair.Kind.EndsWith(" frame", StringComparison.Ordinal)).ToArray();
    var withoutCrops = copyScores.Where(pair => pair.Kind is not "crop90" and not "crop60" and not "square").ToArray();
    Console.WriteLine(Invariant(
            $"  at 0.85 all copies missed {copyScores.Count(pair => !(pair.Score >= SameShotScore.Threshold))}/{copyScores.Length}; without the crops a crop match would take (crop90, crop60, square) {withoutCrops.Count(pair => !(pair.Score >= SameShotScore.Threshold))}/{withoutCrops.Length}; no score {copyScores.Count(pair => pair.Score is null)}."));

    var dump = Environment.GetEnvironmentVariable("MINNEX_SAMESHOT_DUMP");
    if (!string.IsNullOrWhiteSpace(dump))
    {
      Dump(dump, pictures, pairs, scores);
    }
  }

  /// <summary>Times the parts of one comparison on one thread, for a picture pair of the usual 768 × 576 size.</summary>
  public static void Profile(string repoRoot)
  {
    var folder = Path.Combine(repoRoot, "testdata", "corpora", "retrieval", "photos", "inria_holidays", "holidays");
    var first = SameShotPicture.Load(Path.Combine(folder, "100100.jpg"));
    var second = SameShotPicture.Load(Path.Combine(folder, "100101.jpg"));
    const int Rounds = 200;
    var (width, height) = (384, 288);
    var a = GrayResize.Resize(first.Pixels, first.Width, first.Height, width, height).Select(value => (float)value).ToArray();
    var b = GrayResize.Resize(second.Pixels, second.Width, second.Height, width, height).Select(value => (float)value).ToArray();
    Measure("resize 768 to 384", Rounds, () => GrayResize.Resize(first.Pixels, first.Width, first.Height, width, height));
    Measure("turn", Rounds, () => GrayResize.Turn(first.Pixels, first.Width, first.Height, 2));
    Measure("phase correlation", Rounds, () => PhaseCorrelation.Shift(a, b, width, height));
    var (real, imaginary, workReal, workImaginary) = (new float[width * height], new float[width * height], new float[width * height], new float[width * height]);
    Measure("  of which FFT along 288-point columns (batch 384)", Rounds, () => MixedRadixFft.Transform(real, imaginary, height, width, inverse: false, workReal, workImaginary));
    Measure("  of which FFT along 384-point rows (batch 288)", Rounds, () => MixedRadixFft.Transform(real, imaginary, width, height, inverse: false, workReal, workImaginary));
    Measure("translate", Rounds, () => SameShotScore.Translate(b, width, height, 1.3, -0.7));
    Measure("blocks", Rounds, () => SameShotScore.Blocks(a, b, width, height));
    Measure("whole comparison", Rounds, () => SameShotScore.Compute(first, second));
    using var original = LibvipsRuntime.Open(Path.Combine(folder, "100100.jpg"), Enums.Access.Random);
    using var upright = original.Autorot();
    using var large = upright.Resize(LargeTier / (double)Math.Max(upright.Width, upright.Height), kernel: Enums.Kernel.Lanczos3);
    var tier = large.JpegsaveBuffer(q: 88, keep: Enums.ForeignKeep.None);
    Measure("read a 1,024 px large tier (JPEG quality 88) into a picture", Rounds, () => SameShotPicture.Decode(tier));
  }

  private static void Measure(string label, int rounds, Action action)
  {
    action();
    var clock = Stopwatch.StartNew();
    for (var round = 0; round < rounds; round++)
    {
      action();
    }

    Console.WriteLine(Invariant($"  {label}: {clock.Elapsed.TotalMilliseconds / rounds:F2} ms"));
  }

  private static SameShotPicture Tier(Image image)
  {
    var scale = Math.Min(1.0, LargeTier / (double)Math.Max(image.Width, image.Height));
    using var sized = scale < 1 ? image.Resize(scale, kernel: Enums.Kernel.Lanczos3) : image.Copy();
    return SameShotPicture.Decode(sized.JpegsaveBuffer(q: 88, keep: Enums.ForeignKeep.None));
  }

  /// <summary>One frame of a clip as PNG bytes, read by ffmpeg; null when the clip is shorter.</summary>
  private static byte[]? VideoFrame(string clip, int second)
  {
    var start = new ProcessStartInfo("ffmpeg")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var argument in new[] { "-v", "error", "-ss", second.ToString(CultureInfo.InvariantCulture), "-i", clip, "-frames:v", "1", "-f", "image2pipe", "-vcodec", "png", "-" })
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg must be on the PATH for the video frames.");
    using var output = new MemoryStream();
    var errors = process.StandardError.ReadToEndAsync();
    process.StandardOutput.BaseStream.CopyTo(output);
    process.WaitForExit();
    _ = errors.Result;
    return process.ExitCode == 0 && output.Length > 0 ? output.ToArray() : null;
  }

  /// <summary>A copy of <paramref name="original"/> of one benchmark kind, as a decoded image.</summary>
  internal static Image MakeCopy(Image original, string kind)
  {
    var (width, height) = (original.Width, original.Height);
    switch (kind)
    {
      case "chat":
        {
          using var small = original.Resize(1600.0 / Math.Max(width, height), kernel: Enums.Kernel.Lanczos3);
          return Image.NewFromBuffer(small.JpegsaveBuffer(q: 55, keep: Enums.ForeignKeep.None));
        }

      case "crop90":
        return Reencoded(original.Crop(width / 20, height / 20, width * 9 / 10, height * 9 / 10));
      case "crop60":
        {
          // 60% of the area, centred, same shape.
          var side = Math.Sqrt(0.6);
          var (cropWidth, cropHeight) = ((int)(width * side), (int)(height * side));
          return Reencoded(original.Crop((width - cropWidth) / 2, (height - cropHeight) / 2, cropWidth, cropHeight));
        }

      case "turn":
        return Reencoded(original.Rot90());
      case "tone":
        {
          using var lifted = ((original / 255.0).Pow(0.8) * 255.0 * 1.1) - 10;
          return Reencoded(lifted.Cast(Enums.BandFormat.Uchar));
        }

      case "bw":
        return Reencoded(original.Colourspace(Enums.Interpretation.Bw));
      case "square":
        {
          var side = Math.Min(width, height);
          return Reencoded(original.Crop((width - side) / 2, (height - side) / 2, side, side));
        }

      default:
        {
          using var thumb = original.Resize(128.0 / Math.Max(width, height), kernel: Enums.Kernel.Lanczos3);
          return Image.NewFromBuffer(thumb.JpegsaveBuffer(q: 75, keep: Enums.ForeignKeep.None));
        }
    }
  }

  private static Image Reencoded(Image image)
  {
    using (image)
    {
      return Image.NewFromBuffer(image.JpegsaveBuffer(q: 85, keep: Enums.ForeignKeep.None));
    }
  }

  private static string? ReadText(Image image, string field)
  {
    if (image.GetTypeOf(field) == 0)
    {
      return null;
    }

    var text = image.Get(field) as string ?? string.Empty;
    var cut = text.IndexOf(" (", StringComparison.Ordinal);
    return (cut > 0 ? text[..cut] : text).Trim();
  }

  private static DateTime? ReadTaken(Image image)
  {
    var text = ReadText(image, "exif-ifd2-DateTimeOriginal");
    return text is not null && DateTime.TryParseExact(text, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var taken) ? taken : null;
  }

  private static string Key(string path, string kind) => $"{Path.GetFileNameWithoutExtension(path)}:{kind}";

  /// <summary>Pairs of each kind in the dump, so every kind is compared with the reference.</summary>
  private const int DumpPerKind = 60;

  /// <summary>Writes the compared pictures as PGM files and the pairs with their scores, for an independent reference.</summary>
  private static void Dump(string folder, IReadOnlyDictionary<string, SameShotPicture> pictures, List<(string Kind, string First, string Second)> pairs, double?[] scores)
  {
    Directory.CreateDirectory(folder);
    var lines = new List<string> { "kind,first,second,score" };
    var random = new Random(17);
    var sample = Enumerable.Range(0, pairs.Count)
            .OrderBy(_ => random.Next())
            .GroupBy(index => pairs[index].Kind)
            .SelectMany(kind => kind.Take(DumpPerKind));
    foreach (var index in sample)
    {
      var (kind, first, second) = pairs[index];
      foreach (var key in new[] { first, second })
      {
        var picture = pictures[key];
        var path = Path.Combine(folder, key.Replace(':', '_') + ".pgm");
        if (!File.Exists(path))
        {
          var header = Encoding.ASCII.GetBytes($"P5\n{picture.Width} {picture.Height}\n255\n");
          File.WriteAllBytes(path, header.Concat(picture.Pixels).ToArray());
        }
      }

      lines.Add(Invariant($"{kind},{first.Replace(':', '_')},{second.Replace(':', '_')},{scores[index]?.ToString("R", CultureInfo.InvariantCulture) ?? ""}"));
    }

    File.WriteAllLines(Path.Combine(folder, "pairs.csv"), lines);
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
