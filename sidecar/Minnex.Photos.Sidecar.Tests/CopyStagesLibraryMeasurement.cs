using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The copy stages over an imported library once image embeddings exist, as they run after the
/// image model stage: each minnex item's shown revision is embedded from its medium tier with the
/// configured image model, then Find Similar, the rollouts of the face and copy rules (faces found
/// on several files fold; the files whose decisions the copy rules changed are swept again, now
/// with look-alike and smaller-copy candidates), Detect Duplicates over the photos they ask for,
/// Fuse Metadata (oldest trustworthy times, look-alike times) and Detect Stacks over the whole
/// library. It changes the library database it is given (MINNEX_COPIES_LIBRARY_DB, a copy made for
/// the measurement) and prints counts and timings only.
/// </summary>
internal static class CopyStagesLibraryMeasurement
{
  private const string JobId = "job_copies_measure";

  public static async Task RunAsync(string databasePath)
  {
    var registry = ModelTestSupport.LocalModels() ?? throw new InvalidOperationException("The measurement needs the local models (MINNEX_PACKS_DIR).");
    var options = ModelRuntimeOptions.FromEnvironment();
    using var runtime = new ModelRuntime(options, registry);
    var model = SiglipModel.Load(registry.Verify(options.ImageModelId));
    var encoder = new SiglipImageEncoder(runtime, model);
    LibraryTestRecords.EnsureJob(
        databasePath,
        JobId,
        CopyStageContracts.FindSimilarStageId.Value,
        CopyStageContracts.DetectDuplicatesStageId.Value,
        CopyStageContracts.FuseMetadataStageId.Value,
        CopyStageContracts.DetectStacksStageId.Value);
    var (intent, minnexItems) = LibraryIdentityIntent.Create(databasePath, "host_measure", evidence: new CopiesIntentEvidence());
    var changes = new CopyChangeRecorder();
    var before = Snapshot(databasePath);
    Console.WriteLine($"Library before: {JsonSerializer.Serialize(before)}");

    // The image embeddings of the shown revisions, from their medium tiers.
    var shown = new List<(string MinnexItemId, string RevisionId, string TierPath)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.id, m.shown_revision_id, t.file_path
          FROM minnex_items AS m
          JOIN thumbnail_artifacts AS t ON t.revision_id = m.shown_revision_id AND t.size_tier = 'medium'
          WHERE m.state = 'active'
          ORDER BY m.ordinal;
          """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        shown.Add((reader.GetString(0), reader.GetString(1), LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(2))));
      }
    }

    var clock = Stopwatch.StartNew();
    var embeddings = new TestEmbeddingSource { Model = model.Id };
    var failed = 0;
    foreach (var chunk in shown.Chunk(256))
    {
      var vectors = await encoder.EmbedFilesAsync(chunk.Select(item => item.TierPath).ToArray(), PhotoPixels.Decode, ModelWorkPriority.Background("copies.measure", 50));
      for (var index = 0; index < chunk.Length; index++)
      {
        if (vectors[index].Vector is { } vector)
        {
          embeddings.Vectors[chunk[index].MinnexItemId] = (chunk[index].RevisionId, EmbeddingVectors.Quantize(vector));
        }
        else
        {
          failed++;
        }
      }
    }

    Console.WriteLine(Invariant($"Embedded {embeddings.Vectors.Count} shown revisions ({failed} could not be read) with {model.Id} on {runtime.DeviceChoice.Device.Name} in {clock.Elapsed.TotalSeconds:F1} s."));

    PipelineWorkItem[] Items() => ActiveItems(databasePath).Select((id, index) => new PipelineWorkItem($"item_{index}_{id}", index, null, null, id)).ToArray();
    IReadOnlyList<StageItemResult> Run(IBatchStageExecutor stage, PipelineWorkItem[] items) =>
        PipelineEngineTestSupport.RunLaneBatch(stage, databasePath, JobId, LibraryTestRecords.SubtaskId(JobId, stage.StageId.Value), stage.StageId, items, JsonDocument.Parse("{}").RootElement);

    clock.Restart();
    Run(new FindSimilarStageExecutor(databasePath, embeddings, changes), Items());
    var similarSeconds = clock.Elapsed.TotalSeconds;
    var groups = Rows(databasePath, "SELECT COUNT(*) FROM similar_items GROUP BY near_duplicate_group HAVING near_duplicate_group IS NOT NULL;").Select(long.Parse).ToArray();
    Console.WriteLine(Invariant(
        $"Find Similar: {similarSeconds:F2} s; {Scalar(databasePath, "SELECT COUNT(*) FROM similar_items;")} lists; {groups.Length} near-duplicate groups holding {groups.Sum()} items (sizes {Histogram(groups)})."));

    // The rollouts the engine runs at startup: faces fold, and the files the copy rules changed are swept again.
    Console.WriteLine($"Rules before: {JsonSerializer.Serialize(RuleCounts(databasePath))}");
    var requests = new EngineDerivationRequests();
    clock.Restart();
    var folded = FaceCopyRules.Run(databasePath, intent, requests);
    Console.WriteLine(Invariant($"Face copy rules: {folded} faces folded in {clock.Elapsed.TotalSeconds:F1} s."));
    clock.Restart();
    CopyRules.RequestStale(databasePath, requests);
    var requested = requests.Take(_ => false).ToDictionary(entry => entry.Derivation, entry => entry.MinnexItemIds, StringComparer.Ordinal);
    var asked = requested.GetValueOrDefault(EngineDerivationRequests.CopyRules) ?? Array.Empty<string>();
    Console.WriteLine(Invariant(
        $"Copy rules: {asked.Count} photos asked for again, {requested.GetValueOrDefault(EngineDerivationRequests.CopyTimes)?.Count ?? 0} take another time, {requested.GetValueOrDefault(EngineDerivationRequests.CopyTimeRules)?.Count ?? 0} keep theirs, in {clock.Elapsed.TotalSeconds:F1} s."));
    clock.Restart();
    Run(new DetectDuplicatesStageExecutor(databasePath, minnexItems, new EvidenceFileCopyCaptureSource(), changes), asked.Select((id, index) => new PipelineWorkItem($"rules_{index}_{id}", index, null, null, id)).ToArray());
    var duplicatesSeconds = clock.Elapsed.TotalSeconds;
    Console.WriteLine(Invariant($"Detect Duplicates by the copy rules: {duplicatesSeconds:F1} s; {Counts(databasePath, CopyStageContracts.DetectDuplicatesStageId.Value)}."));
    Console.WriteLine($"Rules after: {JsonSerializer.Serialize(RuleCounts(databasePath))}");

    clock.Restart();
    Run(new FuseMetadataStageExecutor(databasePath, minnexItems, new EvidenceFileCopyCaptureSource(), changes), Items());
    var fuseSeconds = clock.Elapsed.TotalSeconds;
    Console.WriteLine(Invariant(
        $"Fuse Metadata: {fuseSeconds:F2} s; times by source {string.Join(", ", Rows(databasePath, "SELECT captured_at_source || ' ' || COUNT(*) FROM effective_values GROUP BY captured_at_source ORDER BY captured_at_source;"))}."));

    clock.Restart();
    Run(new DetectStacksStageExecutor(databasePath, null, changes), Items());
    var stacksSeconds = clock.Elapsed.TotalSeconds;
    var sizes = Rows(databasePath, "SELECT member_count FROM stacks;").Select(long.Parse).ToArray();
    Console.WriteLine(Invariant(
        $"Detect Stacks: {stacksSeconds:F2} s; {sizes.Length} stacks holding {sizes.Sum()} minnex items (sizes {Histogram(sizes)}); covers by {string.Join(", ", Rows(databasePath, "SELECT cover_by || ' ' || COUNT(*) FROM stacks GROUP BY cover_by;"))}."));
    Console.WriteLine($"Library after: {JsonSerializer.Serialize(Snapshot(databasePath))}");
    MeasureReads(databasePath);
  }

  /// <summary>The time of each view for every 6th minnex item, and of the Details source over the whole library.</summary>
  private static void MeasureReads(string databasePath)
  {
    var ids = ActiveItems(databasePath).Where((_, index) => index % 6 == 0).ToArray();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    foreach (var (name, view) in new (string, Action<string>)[]
    {
      ("compare view", id => CopiesQueries.CompareView(connection, id, null)),
      ("look-alikes", id => CopiesQueries.SimilarView(connection, id, null)),
      ("stack", id => CopiesQueries.StackView(connection, id)),
      ("values", id => CopiesQueries.ValuesView(connection, id)),
    })
    {
      var times = new List<double>(ids.Length);
      foreach (var id in ids)
      {
        var clock = Stopwatch.StartNew();
        view(id);
        times.Add(clock.Elapsed.TotalMilliseconds);
      }

      times.Sort();
      Console.WriteLine(Invariant($"{name}: {ids.Length} minnex items, median {times[times.Count / 2]:F2} ms, 95th percentile {times[(int)(times.Count * 0.95)]:F2} ms, most {times[^1]:F2} ms."));
    }

    var items = Rows(databasePath, "SELECT id || ' ' || ordinal FROM minnex_items WHERE state = 'active';")
        .Select(row => row.Split(' '))
        .Select(parts => new FacetItem(parts[0], int.Parse(parts[1], CultureInfo.InvariantCulture)))
        .ToArray();
    var fill = Stopwatch.StartNew();
    var batch = new FacetIndexBatch();
    new DetailsFacetSource().Fill(batch, connection, items, CancellationToken.None);
    var stacked = batch.Stacks.Count(pair => pair.Value.StackId != 0);
    Console.WriteLine(Invariant($"Details source: {items.Length} minnex items filled in {fill.Elapsed.TotalMilliseconds:F0} ms; {stacked} put in stacks."));
  }

  private static Dictionary<string, long> Snapshot(string databasePath) => new(StringComparer.Ordinal)
  {
    ["file_copies"] = Scalar(databasePath, "SELECT COUNT(*) FROM file_copies;"),
    ["minnex_items"] = Scalar(databasePath, "SELECT COUNT(*) FROM minnex_items WHERE state = 'active';"),
    ["in_several_files"] = Scalar(databasePath, "SELECT COUNT(*) FROM (SELECT minnex_item_id FROM file_copies GROUP BY minnex_item_id HAVING COUNT(*) > 1);"),
    ["live_photo_clips"] = Scalar(databasePath, "SELECT COUNT(*) FROM file_copies WHERE capture_role = 'motion_clip';"),
    ["raw_sources"] = Scalar(databasePath, "SELECT COUNT(*) FROM file_copies WHERE capture_role = 'raw_source';"),
  };

  /// <summary>The counts the rollouts of the copy and face rules change.</summary>
  private static Dictionary<string, long> RuleCounts(string databasePath) => new(StringComparer.Ordinal)
  {
    ["minnex_items"] = Scalar(databasePath, "SELECT COUNT(*) FROM minnex_items WHERE state = 'active';"),
    ["file_copies"] = Scalar(databasePath, "SELECT COUNT(*) FROM file_copies;"),
    ["vetoed_by_time"] = Scalar(databasePath, "SELECT COUNT(*) FROM copy_pair_decisions WHERE signal = 'vetoed_by_time';"),
    ["vetoed_by_group"] = Scalar(databasePath, "SELECT COUNT(*) FROM copy_pair_decisions WHERE signal = 'vetoed_by_group';"),
    ["unswept_files"] = Scalar(databasePath, "SELECT COUNT(*) FROM copy_file_facts WHERE swept_revision_id IS NULL;"),
    ["current_faces"] = Scalar(databasePath, "SELECT COUNT(*) FROM faces WHERE state = 'current';"),
    ["current_faces_of_other_files"] = Scalar(databasePath, """
        SELECT COUNT(*) FROM faces AS f
        LEFT JOIN minnex_item_aliases AS a ON a.alias_id = f.minnex_item_id
        JOIN face_detections AS d ON d.minnex_item_id = COALESCE(a.minnex_item_id, f.minnex_item_id)
        WHERE f.detection_source = 'auto' AND f.state = 'current' AND f.revision_id IS NOT d.revision_id;
        """),
    ["lost_faces"] = Scalar(databasePath, "SELECT COUNT(*) FROM faces WHERE state = 'lost';"),
    ["face_answers"] = Scalar(databasePath, "SELECT COUNT(*) FROM face_answers;"),
  };

  private static string Counts(string databasePath, string stageId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return string.Join(", ", SubtaskCounts.Read(connection, LibraryTestRecords.SubtaskId(JobId, stageId))
        .OrderBy(count => count.Counter, StringComparer.Ordinal)
        .ThenBy(count => count.Label, StringComparer.Ordinal)
        .Select(count => count.Label.Length == 0 ? $"{count.Counter} {count.Total}" : $"{count.Counter}:{count.Label} {count.Total}"));
  }

  private static string Histogram(IEnumerable<long> sizes) =>
      string.Join(", ", sizes.GroupBy(size => size).OrderBy(group => group.Key).Select(group => $"{group.Key}: {group.Count()}"));

  private static IReadOnlyList<string> ActiveItems(string databasePath) => Rows(databasePath, "SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal;");

  private static long Scalar(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private static IReadOnlyList<string> Rows(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var rows = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
    }

    return rows;
  }

  private static void Execute(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
