using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The Find Similar and Detect Duplicates stages against the copy library on the name-free
/// benchmark set of public photos and their made copies (the folder of the copy detection
/// benchmark, MINNEX_COPIES_E2E: manifest.csv, the large tiers, and the image embeddings in emb.bin
/// with their ids in emb-ids.txt). The files are seeded as a scan and the earlier stages store
/// them; the stages run over all of them in one sweep; the copy library runs on the same evidence
/// with its own neighbour search and dHash index. The two must give the same groups and the same
/// decision for every pair.
/// </summary>
internal static class CopyStageBenchmark
{
  public static void Run(string folder)
  {
    var files = File.ReadAllLines(Path.Combine(folder, "manifest.csv")).Skip(1).Select(ParseManifest).ToDictionary(file => file.Key, StringComparer.Ordinal);
    var keys = File.ReadAllLines(Path.Combine(folder, "emb-ids.txt")).Where(line => line.Length > 0).ToArray();
    var bytes = File.ReadAllBytes(Path.Combine(folder, "emb.bin"));
    var dimensions = bytes.Length / keys.Length;
    var vectors = keys.Select((key, row) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, sbyte>(bytes.AsSpan(row * dimensions, dimensions)).ToArray()).ToArray();
    string CopyId(string key) => $"file_copy_{key}";
    string TierOf(string key) => Path.Combine(folder, "tiers", key + ".jpg");

    using var library = new CopyStageTestLibrary();
    var clock = Stopwatch.StartNew();
    var items = Seed(library, keys, files, TierOf);
    var embeddings = new TestEmbeddingSource();
    for (var row = 0; row < keys.Length; row++)
    {
      embeddings.Vectors[$"minnex_item_{keys[row]}"] = ($"{FileCopyRevisions.IdPrefix}{keys[row]}", vectors[row]);
    }

    Console.WriteLine(Invariant($"Seeded {keys.Length} file copies in {clock.Elapsed.TotalSeconds:F1} s."));
    clock.Restart();
    library.Run(new FindSimilarStageExecutor(library.DatabasePath, embeddings, library.Changes, library.Clock), items);
    var similarSeconds = clock.Elapsed.TotalSeconds;
    clock.Restart();
    library.Run(library.DuplicatesStage(), items);
    var duplicatesSeconds = clock.Elapsed.TotalSeconds;

    // The copy library on the same evidence: the facts, hashes and tier the stage read of each file.
    clock.Restart();
    LibvipsRuntime.EnsureConfigured();
    var turnedByRow = new IReadOnlyList<long>?[keys.Length];
    Parallel.For(0, keys.Length, row =>
    {
      using var tier = LibvipsRuntime.Open(TierOf(keys[row]), NetVips.Enums.Access.Random);
      turnedByRow[row] = TurnedDhashes.From(tier, CancellationToken.None);
    });
    var evidence = keys.Select((key, row) => CopySweep.EvidenceOf(
        new SweepFile(CopyId(key), $"minnex_item_{key}", true, $"{FileCopyRevisions.IdPrefix}{key}", false, files[key].Hash, files[key].Dhash, TierOf(key), CopyFileFacts.From(CopyId(key), $"{FileCopyRevisions.IdPrefix}{key}", CaptureOf(files[key]))),
        turnedByRow[row])).ToArray();
    var set = new Int8EmbeddingSet(dimensions);
    foreach (var vector in vectors)
    {
      set.Add(vector);
    }

    var index = new EmbeddingNeighborIndex(set, EmbeddingNeighborIndex.ImageNeighbors);
    index.Build();
    var neighbors = new Dictionary<string, IReadOnlyList<CopyNeighbor>>(StringComparer.Ordinal);
    for (var row = 0; row < keys.Length; row++)
    {
      neighbors[CopyId(keys[row])] = index.NeighborsOf(row).ToArray().Select(neighbor => new CopyNeighbor(CopyId(keys[neighbor.Row]), neighbor.Cosine)).ToArray();
    }

    var candidates = CopyCandidates.Find(evidence, neighbors);
    var pictures = new SameShotPictureCache(id => SameShotPicture.TryLoad(TierOf(id["file_copy_".Length..])), capacity: 1024);
    var scored = 0;
    var result = CopyDetection.Run(evidence, candidates, (first, second) =>
    {
      Interlocked.Increment(ref scored);
      return pictures.Score(first, second);
    });
    var librarySeconds = clock.Elapsed.TotalSeconds;

    // The stage's groups and decisions as stored.
    var stageGroups = library.Rows("SELECT group_concat(id, ' ') FROM (SELECT minnex_item_id, id FROM file_copies ORDER BY minnex_item_id, id) GROUP BY minnex_item_id HAVING COUNT(*) > 1;")
        .Select(group => string.Join(' ', group.Split(' ').Order(StringComparer.Ordinal)))
        .ToHashSet(StringComparer.Ordinal);
    var libraryGroups = result.Groups.Where(group => group.Count > 1).Select(group => string.Join(' ', group.Order(StringComparer.Ordinal))).ToHashSet(StringComparer.Ordinal);
    var stageDecisions = library.Rows("SELECT file_copy_a_id || ' ' || file_copy_b_id || ' ' || outcome || ' ' || signal || ' ' || CASE WHEN score IS NULL THEN '-' ELSE printf('%.6f', score) END FROM copy_pair_decisions;").ToHashSet(StringComparer.Ordinal);
    var libraryDecisions = result.Decisions
        .Select(decision => $"{decision.First} {decision.Second} {(decision.Outcome == CopyPairOutcome.Joined ? "joined" : "refused")} {CopySweep.SignalName(decision.Signal)} {(decision.Score is { } score ? score.ToString("F6", CultureInfo.InvariantCulture) : "-")}")
        .ToHashSet(StringComparer.Ordinal);
    Dictionary<string, long> counts;
    using (var connection = library.Open())
    {
      counts = SubtaskCounts.Read(connection, LibraryTestRecords.SubtaskId(CopyStageTestLibrary.JobId, CopyStageContracts.DetectDuplicatesStageId.Value))
          .GroupBy(count => count.Label.Length == 0 ? count.Counter : $"{count.Counter}:{count.Label}")
          .ToDictionary(group => group.Key, group => group.Sum(count => count.Total), StringComparer.Ordinal);
    }

    Console.WriteLine(Invariant(
        $"Stages: find similar {similarSeconds:F1} s, detect duplicates {duplicatesSeconds:F1} s over {keys.Length} files; {counts.GetValueOrDefault(CopySweep.PixelTestsCounter)} pixel tests, {counts.GetValueOrDefault("merges")} merges."));
    Console.WriteLine($"  stage counts: {string.Join(", ", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} {pair.Value}"))}");
    Console.WriteLine(Invariant($"Copy library: {candidates.Count} candidate pairs, {scored} pixel tests, {librarySeconds:F1} s (with the turned dHashes and the neighbour search)."));
    Console.WriteLine($"  library candidates: {string.Join(", ", candidates.GroupBy(candidate => candidate.Source).OrderBy(group => group.Key).Select(group => $"{CopySweep.SourceName(group.Key)} {group.Count()}"))}");
    ReportKinds("stage", files, stageGroups);
    ReportKinds("library", files, libraryGroups);

    var groupsOnlyStage = stageGroups.Except(libraryGroups).ToArray();
    var groupsOnlyLibrary = libraryGroups.Except(stageGroups).ToArray();
    var decisionsOnlyStage = stageDecisions.Except(libraryDecisions).ToArray();
    var decisionsOnlyLibrary = libraryDecisions.Except(stageDecisions).ToArray();
    Console.WriteLine(Invariant(
        $"Agreement: groups {stageGroups.Intersect(libraryGroups).Count()} the same, {groupsOnlyStage.Length} only in the stage, {groupsOnlyLibrary.Length} only in the library; decisions {stageDecisions.Intersect(libraryDecisions).Count()} the same, {decisionsOnlyStage.Length} only in the stage, {decisionsOnlyLibrary.Length} only in the library."));
    foreach (var line in groupsOnlyStage.Take(5).Select(group => $"  stage group: {group}")
        .Concat(groupsOnlyLibrary.Take(5).Select(group => $"  library group: {group}"))
        .Concat(decisionsOnlyStage.Take(10).Select(decision => $"  stage decision: {decision}"))
        .Concat(decisionsOnlyLibrary.Take(10).Select(decision => $"  library decision: {decision}")))
    {
      Console.WriteLine(line);
    }

    if (groupsOnlyStage.Length + groupsOnlyLibrary.Length + decisionsOnlyStage.Length + decisionsOnlyLibrary.Length > 0)
    {
      throw new InvalidOperationException("The copy stages and the copy library disagree on the benchmark set.");
    }
  }

  /// <summary>Seeds every file as a scan finds it, with the hashes and large tier the earlier stages store, in the embeddings' order.</summary>
  private static PipelineWorkItem[] Seed(CopyStageTestLibrary library, IReadOnlyList<string> keys, IReadOnlyDictionary<string, ManifestFile> files, Func<string, string> tierOf)
  {
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var emitted = LibraryTestRecords.AddFiles(command, CopyStageTestLibrary.JobId, library.PhotosRoot, keys.Select(key => (key, $"benchmark/{key}.jpg", 1000L)).ToArray());
    var items = new PipelineWorkItem[keys.Count];
    for (var position = 0; position < keys.Count; position++)
    {
      var key = keys[position];
      var file = files[key];
      var revisionId = $"{FileCopyRevisions.IdPrefix}{key}";
      library.Captures.Set(revisionId, CaptureOf(file));
      if (file.Hash is { } hash)
      {
        Execute(
            command,
            "INSERT INTO fingerprints (revision_id, content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, hashed_at) VALUES ($revision, $blob, $hex, 0, 'complete', 1, $now);",
            ("$revision", revisionId),
            ("$blob", Convert.FromHexString(hash)),
            ("$hex", hash),
            ("$now", LibraryTestRecords.SeededAt));
      }

      Execute(
          command,
          "INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, hashed_at) VALUES ($revision, $dhash, 0, 1, $now);",
          ("$revision", revisionId),
          ("$dhash", file.Dhash),
          ("$now", LibraryTestRecords.SeededAt));
      Execute(
          command,
          """
          INSERT INTO thumbnail_artifacts (
              id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
              decode_path, encode_path, quality, settings, source_lineage)
          VALUES ($id, $revision, 'large', $path, $width, $height, $size, 'jpeg', $now, 'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 88, '{}', '{}');
          """,
          ("$id", $"tier_{key}"),
          ("$revision", revisionId),
          ("$path", tierOf(key)),
          ("$width", file.Width),
          ("$height", file.Height),
          ("$size", new FileInfo(tierOf(key)).Length),
          ("$now", LibraryTestRecords.SeededAt));
      items[position] = new PipelineWorkItem($"item_{key}", position, emitted[position].FilePath!, emitted[position].DiscoveredFileId!, emitted[position].MinnexItemId);
    }

    transaction.Commit();
    return items;
  }

  /// <summary>What the capture stages would read of a benchmark file: its camera time, model, exposure and pixels; nothing for a made copy.</summary>
  private static FileCopyCapture CaptureOf(ManifestFile file)
  {
    var second = file.Time is { Length: >= 19 } time ? $"{time[..10].Replace(':', '-')}T{time[11..19]}" : null;
    var fraction = StandInTimes.RealFraction(file.Subsecond);
    var captureTime = second is null
        ? FileCaptureTime.None
        : new FileCaptureTime(fraction is null ? second : $"{second}.{fraction}", null, false, CapturePrecision.Datetime, CaptureTimeSource.Camera, "ExifIFD:DateTimeOriginal", false, fraction, null);
    var exposure = file.FNumber is null && file.Shutter is null && file.Iso is null
        ? null
        : new CaptureExposure(file.FNumber, file.Shutter is { } shutter ? ParseRational(shutter) : null, file.Iso is { } iso ? (int)iso : null);
    var profile = new CaptureProfile(
        CaptureProfiles.MappingVersion,
        "jpeg",
        CaptureProfiles.PhotoKind,
        new[] { file.Width, file.Height },
        null,
        file.Model,
        null,
        null,
        null,
        null,
        Array.Empty<string>(),
        file.Model is null ? CaptureOrigins.None : CaptureOrigins.Camera,
        null,
        file.Model is not null,
        exposure,
        null,
        file.Model ?? "No camera data",
        "camera");
    var signals = new FrameSignals(second is null ? null : new FrameMoment(second, fraction), new FrameCounters(null, null, null), null, null, null, file.Model, exposure);
    return new FileCopyCapture(profile, signals, captureTime);
  }

  /// <summary>How many made copies of each kind the grouping joined with their original.</summary>
  private static void ReportKinds(string name, IReadOnlyDictionary<string, ManifestFile> files, IReadOnlySet<string> groups)
  {
    var groupOf = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var group in groups)
    {
      foreach (var id in group.Split(' '))
      {
        groupOf[id] = group;
      }
    }

    bool Together(string a, string b) => groupOf.TryGetValue($"file_copy_{a}", out var x) && groupOf.TryGetValue($"file_copy_{b}", out var y) && x == y;
    var kinds = files.Values.Where(file => file.Kind != "original").GroupBy(file => file.Kind).OrderBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => Invariant($"{group.Key} {group.Count(copy => Together(copy.Key[..copy.Key.LastIndexOf('-')], copy.Key))}/{group.Count()}"));
    Console.WriteLine($"  {name} joined with their originals: {string.Join(", ", kinds)}; {groups.Count} groups of 2 or more files.");
  }

  private static void Execute(SqliteCommand command, string sql, params (string Name, object? Value)[] parameters)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  private static ManifestFile ParseManifest(string line)
  {
    var parts = line.Split(',');
    string? Text(int index) => parts[index].Length == 0 ? null : parts[index];
    return new ManifestFile(
        parts[0],
        parts[1],
        int.Parse(parts[3], CultureInfo.InvariantCulture),
        int.Parse(parts[4], CultureInfo.InvariantCulture),
        Text(5),
        Text(6),
        Text(7),
        Text(8) is { } fNumber ? ParseRational(fNumber) : null,
        Text(9),
        Text(10) is { } iso ? ParseRational(iso) : null,
        long.Parse(parts[11], CultureInfo.InvariantCulture),
        Text(12));
  }

  /// <summary>An EXIF rational as libvips writes it ("28/10"), or a plain number.</summary>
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
      int Width,
      int Height,
      string? Time,
      string? Subsecond,
      string? Model,
      double? FNumber,
      string? Shutter,
      double? Iso,
      long Dhash,
      string? Hash);
}
