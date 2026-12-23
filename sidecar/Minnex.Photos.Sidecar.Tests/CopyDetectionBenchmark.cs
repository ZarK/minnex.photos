using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// Copy detection end to end on public photos: the similar-items index over real image embeddings, the candidate
/// rules, the vetoes, the same-shot score and the grouping, on the name-free benchmark set of
/// <see cref="SameShotBenchmark"/>. Two steps share a folder (MINNEX_COPIES_E2E): "e2e-prepare" writes each file's
/// large tier and a manifest of its metadata; the embeddings of the tiers are made outside (an image model, one
/// int8 row per tier in emb.bin, ids in emb-ids.txt); "e2e" reads them and runs detection.
/// </summary>
internal static class CopyDetectionBenchmark
{
  private const int LargeTier = 1024;
  private static readonly string[] Kinds = SameShotBenchmark.Kinds;

  public static void Prepare(string repoRoot, string folder)
  {
    var tiers = Path.Combine(folder, "tiers");
    Directory.CreateDirectory(tiers);
    var holidays = Directory.GetFiles(Path.Combine(repoRoot, "testdata", "corpora", "retrieval", "photos", "inria_holidays", "holidays"), "*.jpg")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    var firsts = holidays.GroupBy(path => Path.GetFileName(path)[..4]).Select(group => group.First()).ToHashSet(StringComparer.Ordinal);
    var manifest = new ConcurrentBag<string>();
    Parallel.ForEach(holidays, path =>
    {
      using var original = LibvipsRuntime.Open(path, Enums.Access.Random);
      using var upright = original.Autorot();
      var name = Path.GetFileNameWithoutExtension(path);
      var group = name[..4];
      manifest.Add(Line(name, "original", group, upright, original, tiers, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))));
      if (!firsts.Contains(path))
      {
        return;
      }

      foreach (var kind in Kinds)
      {
        using var copy = SameShotBenchmark.MakeCopy(upright, kind);
        manifest.Add(Line($"{name}-{kind}", kind, group, copy, metadata: null, tiers, hash: string.Empty));
      }
    });
    File.WriteAllLines(Path.Combine(folder, "manifest.csv"), manifest.OrderBy(line => line, StringComparer.Ordinal).Prepend("key,kind,group,width,height,time,subsecond,model,fnumber,shutter,iso,dhash,hash,turned"));

    // The pictures the engine reads from a sample of the tiers, for a check against an independent decoder.
    var pictures = Path.Combine(folder, "pictures");
    Directory.CreateDirectory(pictures);
    foreach (var tier in Directory.GetFiles(tiers, "*.jpg").OrderBy(path => path, StringComparer.Ordinal).Where((_, position) => position % 50 == 0))
    {
      var picture = SameShotPicture.Load(tier);
      var header = System.Text.Encoding.ASCII.GetBytes($"P5\n{picture.Width} {picture.Height}\n255\n");
      File.WriteAllBytes(Path.Combine(pictures, Path.GetFileNameWithoutExtension(tier) + ".pgm"), header.Concat(picture.Pixels).ToArray());
    }

    Console.WriteLine($"Wrote {manifest.Count} large tiers and their manifest to {folder}.");
  }

  public static void Run(string folder)
  {
    var files = File.ReadAllLines(Path.Combine(folder, "manifest.csv")).Skip(1).Select(ParseManifest).ToDictionary(file => file.Key, StringComparer.Ordinal);
    var idsPath = Path.Combine(folder, "emb-ids.txt");
    var embeddingsPath = Path.Combine(folder, "emb.bin");
    var neighbors = new Dictionary<string, IReadOnlyList<CopyNeighbor>>(StringComparer.Ordinal);
    var knnSeconds = 0.0;
    var clock = Stopwatch.StartNew();
    if (File.Exists(idsPath) && File.Exists(embeddingsPath))
    {
      var ids = File.ReadAllLines(idsPath).Where(line => line.Length > 0).ToArray();
      var bytes = File.ReadAllBytes(embeddingsPath);
      var dimensions = bytes.Length / ids.Length;
      var set = new Int8EmbeddingSet(dimensions);
      for (var row = 0; row < ids.Length; row++)
      {
        set.Add(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, sbyte>(bytes.AsSpan(row * dimensions, dimensions)));
      }

      clock.Restart();
      var index = new EmbeddingNeighborIndex(set, EmbeddingNeighborIndex.ImageNeighbors);
      index.Build();
      for (var row = 0; row < ids.Length; row++)
      {
        neighbors[ids[row]] = index.NeighborsOf(row).ToArray().Select(neighbor => new CopyNeighbor(ids[neighbor.Row], neighbor.Cosine)).ToArray();
      }

      knnSeconds = clock.Elapsed.TotalSeconds;
    }
    else
    {
      Console.WriteLine($"No image embeddings in {folder}: look-alike candidates are not measured.");
    }

    foreach (var withMetadata in new[] { true, false })
    {
      var evidence = files.Values.Select(file => Evidence(file, withMetadata)).ToArray();
      clock.Restart();
      var candidates = CopyCandidates.Find(evidence, neighbors);
      var candidateSeconds = clock.Elapsed.TotalSeconds;
      // A cache far smaller than the set: pairs come sorted by their first file copy, so pictures are reused close together.
      var pictures = new SameShotPictureCache(key => SameShotPicture.Load(Path.Combine(folder, "tiers", key + ".jpg")), capacity: 1024);
      var scored = 0;
      clock.Restart();
      var result = CopyDetection.Run(evidence, candidates, (first, second) =>
      {
        Interlocked.Increment(ref scored);
        return pictures.Score(first, second);
      });
      var detectionSeconds = clock.Elapsed.TotalSeconds;
      Report(files, candidates, result, withMetadata, scored, pictures.Loads, candidateSeconds, detectionSeconds, knnSeconds);
    }
  }

  private static void Report(
          Dictionary<string, ManifestFile> files,
          IReadOnlyList<CopyCandidate> candidates,
          CopyDetectionResult result,
          bool withMetadata,
          int scored,
          int pictures,
          double candidateSeconds,
          double detectionSeconds,
          double knnSeconds)
  {
    var groupOf = new Dictionary<string, int>(StringComparer.Ordinal);
    for (var group = 0; group < result.Groups.Count; group++)
    {
      foreach (var key in result.Groups[group])
      {
        groupOf[key] = group;
      }
    }

    bool Together(string a, string b) => groupOf.TryGetValue(a, out var x) && groupOf.TryGetValue(b, out var y) && x == y;
    var candidatePairs = candidates.ToDictionary(pair => (pair.First, pair.Second), pair => pair.Source);
    CopyCandidateSource? SourceOf(string a, string b) =>
            candidatePairs.TryGetValue(string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a), out var source) ? source : null;

    Console.WriteLine(Invariant(
            $"Copy detection end to end ({(withMetadata ? "with the originals' metadata" : "with all metadata stripped")}): {files.Count} files, {candidates.Count} candidate pairs ({(double)candidates.Count / files.Count:F2} per file, found in {candidateSeconds:F2} s), {scored} pairs scored after vetoes, {pictures} pictures read (a cache of 1,024); detection {detectionSeconds:F1} s; kNN build {knnSeconds:F1} s."));
    foreach (var kind in Kinds)
    {
      var copies = files.Values.Where(file => file.Kind == kind).ToArray();
      var found = copies.Count(copy => SourceOf(Original(copy), copy.Key) is not null);
      var joined = copies.Count(copy => Together(Original(copy), copy.Key));
      var bySource = copies
              .Select(copy => SourceOf(Original(copy), copy.Key))
              .Where(source => source is not null)
              .GroupBy(source => source!.Value)
              .Select(group => $"{group.Key} {group.Count()}");
      Console.WriteLine(Invariant($"  {kind}: candidate {found}/{copies.Length} ({string.Join(", ", bySource)}), joined {joined}/{copies.Length} = {100.0 * joined / copies.Length:F1}%"));
    }

    // A scene is a Holidays group; groups whose files have the same bytes (the set holds a few such) are one scene.
    var sceneOf = files.Values.Where(file => file.Kind == "original").GroupBy(file => file.Hash).ToDictionary(
            sameBytes => sameBytes.Key!,
            sameBytes => sameBytes.Select(file => file.Group).Min(StringComparer.Ordinal)!);
    string Scene(ManifestFile file) => file.Hash is not null ? sceneOf[file.Hash] : sceneOf[files[Original(file)].Hash!];
    var originals = files.Values.Where(file => file.Kind == "original").ToArray();
    var sameScenePairs = 0;
    var falseJoins = 0;
    foreach (var scene in originals.GroupBy(Scene))
    {
      var members = scene.ToArray();
      for (var left = 0; left < members.Length; left++)
      {
        for (var right = left + 1; right < members.Length; right++)
        {
          if (members[left].Hash == members[right].Hash)
          {
            continue;
          }

          sameScenePairs++;
          falseJoins += Together(members[left].Key, members[right].Key) ? 1 : 0;
        }
      }
    }

    var crossScene = result.Groups.Count(group => group.Select(key => Scene(files[key])).Distinct().Count() > 1);
    var sameBytesJoined = originals.GroupBy(file => file.Hash).Where(group => group.Count() > 1).Count(group => group.Skip(1).All(file => Together(group.First().Key, file.Key)));
    Console.WriteLine(Invariant(
            $"  different photos of one scene (1 to 60 s apart and more) joined: {falseJoins}/{sameScenePairs} pairs; groups mixing scenes: {crossScene}; byte-identical originals joined: {sameBytesJoined}"));
    var signals = result.Decisions.GroupBy(decision => decision.Signal).OrderBy(group => group.Key).Select(group => $"{group.Key} {group.Count()}");
    Console.WriteLine($"  decisions: {string.Join(", ", signals)}");
  }

  /// <summary>A made copy is keyed by its original's key and its kind.</summary>
  private static string Original(ManifestFile copy) => copy.Key[..copy.Key.LastIndexOf('-')];

  private static CopyEvidence Evidence(ManifestFile file, bool withMetadata)
  {
    var hasTime = withMetadata && file.Time is not null;
    return new CopyEvidence
    {
      FileCopyId = file.Key,
      ContentHash = file.Hash,
      Dhash = file.Dhash,
      TurnedDhashes = file.TurnedDhashes,
      Time = hasTime ? new CopyMoment(file.Time!.Replace(':', '-')[..10] + "T" + file.Time[11..19], file.Subsecond, IsWeak: false) : null,
      Counters = withMetadata ? new CopyCounters(file.Model, null, null, null, null) : CopyCounters.None,
      Exposure = withMetadata ? new ExposureValues(file.FNumber, file.Shutter, file.Iso) : ExposureValues.None,
      PixelArea = (long)file.Width * file.Height,
    };
  }

  private static string Line(string key, string kind, string group, Image image, Image? metadata, string tiers, string hash)
  {
    var scale = Math.Min(1.0, LargeTier / (double)Math.Max(image.Width, image.Height));
    using var sized = scale < 1 ? image.Resize(scale, kernel: Enums.Kernel.Lanczos3) : image.Copy();
    File.WriteAllBytes(Path.Combine(tiers, key + ".jpg"), sized.JpegsaveBuffer(q: 88, keep: Enums.ForeignKeep.None));
    var dhash = PerceptualHash.ComputeDhash(PerceptualPixels.From(image, CancellationToken.None).DhashPixels);
    var turned = string.Join(' ', TurnedDhashes.From(image).Select(hash => hash.ToString(CultureInfo.InvariantCulture)));
    string Field(string name) => metadata is null ? string.Empty : ReadText(metadata, name) ?? string.Empty;
    return string.Join(
            ',',
            key,
            kind,
            group,
            image.Width.ToString(CultureInfo.InvariantCulture),
            image.Height.ToString(CultureInfo.InvariantCulture),
            Field("exif-ifd2-DateTimeOriginal"),
            Field("exif-ifd2-SubSecTimeOriginal"),
            Field("exif-ifd0-Model"),
            Field("exif-ifd2-FNumber"),
            Field("exif-ifd2-ExposureTime"),
            Field("exif-ifd2-ISOSpeedRatings"),
            dhash.ToString(CultureInfo.InvariantCulture),
            hash,
            turned);
  }

  private static string? ReadText(Image image, string field)
  {
    if (image.GetTypeOf(field) == 0)
    {
      return null;
    }

    var text = image.Get(field) as string ?? string.Empty;
    var cut = text.IndexOf(" (", StringComparison.Ordinal);
    return (cut > 0 ? text[..cut] : text).Trim().Replace(',', ' ');
  }

  private static ManifestFile ParseManifest(string line)
  {
    var parts = line.Split(',');
    string? Text(int index) => parts[index].Length == 0 ? null : parts[index];
    double? Number(int index) => Text(index) is { } text ? ParseRational(text) : null;
    return new ManifestFile(
            parts[0],
            parts[1],
            parts[2],
            int.Parse(parts[3], CultureInfo.InvariantCulture),
            int.Parse(parts[4], CultureInfo.InvariantCulture),
            Text(5),
            Text(6),
            Text(7),
            Number(8),
            Text(9),
            Number(10),
            long.Parse(parts[11], CultureInfo.InvariantCulture),
            Text(12),
            parts[13].Split(' ').Select(hash => long.Parse(hash, CultureInfo.InvariantCulture)).ToArray());
  }

  /// <summary>libvips writes EXIF rationals as "28/10"; the veto compares the values.</summary>
  private static double? ParseRational(string text)
  {
    var slash = text.IndexOf('/');
    if (slash > 0
            && double.TryParse(text[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator)
            && double.TryParse(text[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator)
            && denominator != 0)
    {
      return numerator / denominator;
    }

    return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

  private sealed record ManifestFile(
          string Key,
          string Kind,
          string Group,
          int Width,
          int Height,
          string? Time,
          string? Subsecond,
          string? Model,
          double? FNumber,
          string? Shutter,
          double? Iso,
          long Dhash,
          string? Hash,
          long[] TurnedDhashes);
}
