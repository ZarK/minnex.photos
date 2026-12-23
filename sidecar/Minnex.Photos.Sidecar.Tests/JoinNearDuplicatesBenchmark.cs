using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// What near-duplicates early cost, against libraries of 72,000, 400,000 and 1,000,000 indexed pictures whose dHashes
/// are as uneven as real ones (each the hash of a real photo of the corpus with twelve bits changed): the index's share
/// of a preview's commit; one file's lookup in the index; the check of one new file on its lane and its decision in the
/// writer, for a file the index finds nothing near and for one it finds a library photo near; the writer's question
/// which photos of a file's group are still undecided, however many decisions wait; the engine's writes of an import's
/// work items with the index of each file's decision; filling the index of a library made before it; the
/// Library's read of the files still waiting for their decision; and finding the photos of a library made before the
/// shown-file rules that these rules give another file.
/// </summary>
internal static class JoinNearDuplicatesBenchmark
{
  private const int ImportFiles = 4_000;
  private const int Lookups = 2_000;
  private const string At = "2026-01-01T00:00:00.000Z";

  public static void Run(string repoRoot)
  {
    var real = RealHashes(repoRoot);
    Console.WriteLine(Invariant($"Join Near-Duplicates: {real.Length:N0} real dHashes of the corpus seed the libraries."));
    // MINNEX_NEAR_BENCH_PICTURES chooses the library sizes, comma separated.
    var sizes = (Environment.GetEnvironmentVariable("MINNEX_NEAR_BENCH_PICTURES") ?? "72000,400000,1000000")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(size => int.Parse(size, CultureInfo.InvariantCulture));
    foreach (var photos in sizes)
    {
      Measure(photos, real);
    }
  }

  private static void Measure(int libraryPhotos, long[] real)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "photos");
    LibraryTestRecords.SeedFiles(database.Path, "job_library", Path.Combine(root, "library"), new[] { ("seed_library", "seed.jpg", 1L) });
    LibraryTestRecords.SeedFiles(database.Path, "job_import", Path.Combine(root, "import"), new[] { ("seed_import", "seed.jpg", 1L) });
    LibraryTestRecords.EnsureJob(database.Path, "job_import", CopyStageContracts.JoinNearDuplicatesStageId.Value);
    var random = new Random(libraryPhotos);
    var library = Enumerable.Range(0, libraryPhotos).Select(_ => Uneven(real, random)).ToArray();
    var clock = Stopwatch.StartNew();
    Seed(database.Path, library);
    Console.WriteLine(Invariant($"At {libraryPhotos:N0} pictures (seeded in {clock.Elapsed.TotalSeconds:F0} s):"));

    // A preview's commit: its perceptual hash, with the index the triggers keep, against the hash alone. The first
    // quarter warms the writer's cache.
    long HashOf(int index) => index % 4 == 0 ? Near(library[index * 7 % libraryPhotos], random) : Uneven(real, random);
    WriteHashes(database.Path, "i", 0, ImportFiles / 4, HashOf);
    var withIndex = WriteHashes(database.Path, "i", ImportFiles / 4, ImportFiles / 4, HashOf);
    DropTriggers(database.Path);
    var withoutIndex = WriteHashes(database.Path, "i", ImportFiles / 2, ImportFiles / 4, HashOf);
    RestoreIndex(database.Path);
    Console.WriteLine(Invariant(
        $"  a preview's perceptual hash in the writer, 32 previews a transaction: {withIndex:F1} µs per file with the index, {withoutIndex:F1} µs without."));

    // One file's lookup on the lane: its own dHash and its picture turned three ways. The engine writer copies its
    // write-ahead log back after every thousand pages; so does this measurement before it reads.
    Checkpoint(database.Path);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var limit = DhashSegmentStore.BucketLimit(DhashSegmentStore.Population(connection));
      var lookup = Stopwatch.StartNew();
      var found = 0;
      for (var query = 0; query < Lookups; query++)
      {
        var hash = query % 4 == 0 ? Near(library[query * 13 % libraryPhotos], random) : Uneven(real, random);
        var neighbours = DhashSegmentStore.Near(connection, new[] { new DhashQuery("file_copy_query", "file_copy_revision_query", hash, new[] { Uneven(real, random), Uneven(real, random), Uneven(real, random) }) }, limit);
        found += neighbours["file_copy_query"].Count;
      }

      Console.WriteLine(Invariant($"  one file's lookup in the index (own and turned dHashes, bucket limit {limit:N0}): {lookup.Elapsed.TotalMicroseconds / Lookups:F0} µs; {found:N0} neighbours found for {Lookups:N0} files."));

      // How many index rows a lookup reads: twenty buckets, each up to the limit and one more.
      using var count = connection.CreateCommand();
      var rows = 0L;
      var full = 0;
      const int Sampled = 200;
      for (var query = 0; query < Sampled; query++)
      {
        foreach (var hash in new[] { Uneven(real, random), Uneven(real, random), Uneven(real, random), Uneven(real, random) })
        {
          for (var segment = 0; segment < DhashSegments.Count; segment++)
          {
            count.CommandText = Invariant($"SELECT COUNT(*) FROM (SELECT 1 FROM dhash_segments WHERE s{segment} = {DhashSegments.Value(hash, segment)} LIMIT {limit + 1});");
            var read = (long)count.ExecuteScalar()!;
            rows += read;
            full += read > limit ? 1 : 0;
          }
        }
      }

      count.CommandText = "SELECT MAX(n) FROM (SELECT COUNT(*) AS n FROM dhash_segments GROUP BY s0);";
      Console.WriteLine(Invariant($"  a lookup reads {rows / (double)Sampled:F0} index rows; {full * 100.0 / (Sampled * 20):F1}% of its buckets are over the limit; the fullest first segment holds {(long)count.ExecuteScalar()!:N0} pictures."));
    }

    // The check of new files on their lanes and their decisions in the writer.
    Checkpoint(database.Path);
    var executor = new JoinNearDuplicatesStageExecutor(database.Path, new MinnexItemService(database.Path), new TestCaptureSource());
    var lone = Decide(database.Path, executor, Enumerable.Range(0, ImportFiles / 2).Where(index => index % 4 != 0).ToArray());
    var near = Decide(database.Path, executor, Enumerable.Range(0, ImportFiles / 2).Where(index => index % 4 == 0).ToArray());
    Console.WriteLine(Invariant(
        $"  a new file nothing is near: {lone.Lane:F0} µs on its lane, {lone.Writer:F0} µs in the writer; one near a library photo (pictures not decoded here): {near.Lane:F0} µs on its lane, {near.Writer:F0} µs in the writer."));

    // A library made before the index: its hashes are filled in, a write turn per 5,000.
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "DELETE FROM dhash_segments; UPDATE dhash_segment_counts SET filled = 0;";
      command.ExecuteNonQuery();
    }

    clock.Restart();
    var filled = DhashSegmentStore.Fill(database.Path);
    Console.WriteLine(Invariant($"  filling the index of a library made before it: {filled:N0} hashes in {clock.Elapsed.TotalSeconds:F1} s."));

    // The Library reads, for a page of photos with previews, those of its files still waiting for their decision: a
    // page of 100 library photos and 100 files of the running import.
    var ids = Enumerable.Range(0, 100).Select(index => $"l{index * 31 % libraryPhotos}").Concat(Enumerable.Range(0, 100).Select(index => $"i{index * 10}")).ToArray();
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
          SELECT 'tier_' || value, 'file_copy_revision_' || value, 'large', 'tiers/' || value || '.jpg', 1024, 768, 1, 'jpeg', $at, 'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 88, '{}', '{}'
          FROM json_each($ids);
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
      command.Parameters.AddWithValue("$at", At);
      command.ExecuteNonQuery();
    }

    var before = ReadLibrary(database.Path, ids, hidden: 0);
    // 1,000 files of the running import wait for their decision, every tenth of them on the page.
    WaitForDecisions(database.Path, "job_import", "running", 1_000, "i");
    var waiting = ReadLibrary(database.Path, ids, hidden: 100);
    var undecided = AskUndecided(database.Path);
    // A cancelled import left 50,000 files undecided: it decides none of them, and none of them is read.
    WaitForDecisions(database.Path, "job_cancelled", "cancelled", 50_000, "x");
    var left = ReadLibrary(database.Path, ids, hidden: 100);
    var alone = ReadWaiting(database.Path, ids);
    // Another running import has 50,000 decisions still to make: its step fell far behind its previews.
    WaitForDecisions(database.Path, "job_behind", "running", 50_000, "y");
    var behind = ReadLibrary(database.Path, ids, hidden: 100);
    var undecidedBehind = AskUndecided(database.Path);
    Console.WriteLine(Invariant($"  the Library's read of a page of 200 photos: {before:F2} ms with no file waiting for its decision, {waiting:F2} ms while 1,000 of the running import wait (100 of them on the page), {left:F2} ms with 50,000 more a cancelled import left, {behind:F2} ms with 50,000 more of another running import; finding the page's files that wait takes {alone:F3} ms of it."));
    Console.WriteLine(Invariant($"  the writer's question which of a group's four photos are still undecided: {undecided:F1} µs while 1,000 decisions wait, {undecidedBehind:F1} µs while 101,000 do."));

    var (rowsWith, rowsWithout) = WriteWorkItems(database.Path);
    Console.WriteLine(Invariant($"  the engine's writes of an import's work items (2,000 files, 30 steps, each made ready, claimed, started and completed): {rowsWith:F2} µs a write with the index of each file's decision, {rowsWithout:F2} µs without."));

    // Merging values reads the copies of a batch of 4,096 photos, with whether each file's picture was decoded, which
    // ranks a RAW: the read, and that part of it alone.
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var batch = Enumerable.Range(0, 4_096).Select(index => $"minnex_item_l{index * 17 % libraryPhotos}").ToArray();
      FusionStore.ReadCopies(connection, batch);
      const int Reads = 10;
      var read = Stopwatch.StartNew();
      for (var turn = 0; turn < Reads; turn++)
      {
        FusionStore.ReadCopies(connection, batch);
      }

      var copies = read.Elapsed.TotalMilliseconds / Reads;
      double Files(string column)
      {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT SUM({column}) FROM file_copies AS c WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids));";
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(batch));
        command.ExecuteScalar();
        var clock = Stopwatch.StartNew();
        for (var turn = 0; turn < Reads; turn++)
        {
          command.ExecuteScalar();
        }

        return clock.Elapsed.TotalMilliseconds / Reads;
      }

      var withPreviews = Files("COALESCE((SELECT MAX(t.width, t.height) FROM thumbnail_artifacts AS t WHERE t.revision_id = c.active_revision_id AND t.size_tier = 'large'), 0)");
      var withoutPreviews = Files("length(c.active_revision_id)");
      Console.WriteLine(Invariant($"  merging values reads the copies of 4,096 photos in {copies:F1} ms; finding each file's large preview adds {withPreviews - withoutPreviews:F2} ms to it ({withPreviews:F2} ms for the files with it, {withoutPreviews:F2} ms without)."));
    }

    // A library merged by older shown-file rules: every tenth photo is a still and its RAW, both with previews, the RAW
    // shown. Finding the photos the rules give another file reads every photo of several files once.
    var pairs = SeedRawPairs(database.Path, libraryPhotos);
    clock.Restart();
    var stale = ShownFileRules.Stale(database.Path);
    Console.WriteLine(Invariant($"  finding the photos the shown-file rules give another file: {stale.Count:N0} of {pairs:N0} RAW pairs in {clock.Elapsed.TotalSeconds:F2} s."));
    if (stale.Count != pairs)
    {
      throw new InvalidOperationException($"Every RAW pair shows its still by these rules; {stale.Count} of {pairs} were found.");
    }
  }

  /// <summary>Asks, in a write transaction as the writer does, which of four photos are undecided, 2,000 times; returns the µs of one.</summary>
  private static double AskUndecided(string databasePath)
  {
    using var connection = PipelineSqlite.OpenWriter(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var group = new[] { "minnex_item_i10", "minnex_item_i20", "minnex_item_l5", "minnex_item_l77" };
    if (!UndecidedNearDuplicates.Items(command, group).SetEquals(new[] { "minnex_item_i10", "minnex_item_i20" }))
    {
      throw new InvalidOperationException("The two files of the running import are undecided, the library's photos are not.");
    }

    const int Asks = 2_000;
    var clock = Stopwatch.StartNew();
    for (var ask = 0; ask < Asks; ask++)
    {
      UndecidedNearDuplicates.Items(command, group);
    }

    return clock.Elapsed.TotalMicroseconds / Asks;
  }

  /// <summary>
  /// Writes the work items of 2,000 files through 30 steps as the engine does (made ready, claimed, started and completed,
  /// a transaction per 500 rows), with the partial index of each file's decision and without it; returns the µs
  /// of one write each way.
  /// </summary>
  private static (double With, double Without) WriteWorkItems(string databasePath)
  {
    double Write(string jobId)
    {
      const int Files = 2_000;
      const int Steps = 30;
      using var connection = PipelineSqlite.OpenWriter(databasePath);
      using (var setup = connection.CreateCommand())
      {
        setup.CommandText = """
            INSERT OR IGNORE INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
            VALUES ($job, 'import', 'Import', 'running', '[]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', $at);
            """;
        setup.Parameters.AddWithValue("$job", jobId);
        setup.Parameters.AddWithValue("$at", At);
        setup.ExecuteNonQuery();
      }

      var subtasks = Enumerable.Range(0, Steps).Select(step => step == 0 ? $"subtask_{jobId}_join_near_duplicates" : $"subtask_{jobId}_step_{step}").ToArray();
      foreach (var id in subtasks)
      {
        using var setup = connection.CreateCommand();
        setup.CommandText = "INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ($id, $job, $stage, $stage, $at);";
        setup.Parameters.AddWithValue("$id", id);
        setup.Parameters.AddWithValue("$job", jobId);
        setup.Parameters.AddWithValue("$stage", id[($"subtask_{jobId}_".Length)..]);
        setup.Parameters.AddWithValue("$at", At);
        setup.ExecuteNonQuery();
      }

      var clock = Stopwatch.StartNew();
      foreach (var (state, sql) in new[]
      {
        ("ready", "INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, item_index, state, created_at, discovered_file_id) VALUES ($id, $subtask, $job, 'f.jpg', $index, 'ready', $at, $file);"),
        ("queued", "UPDATE job_subtask_items SET state = 'queued' WHERE id = $id;"),
        ("active", "UPDATE job_subtask_items SET state = 'active', started_at = $at WHERE id = $id;"),
        ("completed", "UPDATE job_subtask_items SET state = 'completed', completed_at = $at WHERE id = $id;"),
      })
      {
        foreach (var chunk in Enumerable.Range(0, Files * Steps).Chunk(500))
        {
          using var transaction = connection.BeginTransaction(deferred: false);
          using var command = connection.CreateCommand();
          command.Transaction = transaction;
          command.CommandText = sql;
          var id = command.Parameters.Add("$id", SqliteType.Text);
          var subtask = command.Parameters.Add("$subtask", SqliteType.Text);
          var index = command.Parameters.Add("$index", SqliteType.Integer);
          var file = command.Parameters.Add("$file", SqliteType.Text);
          command.Parameters.AddWithValue("$job", jobId);
          command.Parameters.AddWithValue("$at", At);
          foreach (var row in chunk)
          {
            var (step, item) = (row % Steps, row / Steps);
            id.Value = $"{subtasks[step]}:{item}";
            subtask.Value = subtasks[step];
            index.Value = item;
            file.Value = $"discovered_file_{jobId}_{item}";
            command.ExecuteNonQuery();
          }

          transaction.Commit();
          PipelineSqlite.NoteCommit(connection, databasePath);
          PipelineSqlite.CheckpointIfDue(connection, databasePath);
        }
      }

      return clock.Elapsed.TotalMicroseconds / (Files * Steps * 4);
    }

    void Index(bool on)
    {
      using var connection = PipelineSqlite.OpenReadWrite(databasePath);
      using var command = connection.CreateCommand();
      command.CommandText = on ? UndecidedNearDuplicates.SchemaPart.Statements[0] : "DROP INDEX idx_items_near_decision;";
      command.ExecuteNonQuery();
    }

    // Three rounds each way, taken in turns so the table's growth and the log's checkpoints fall on both alike; the
    // fastest round of each counts.
    Write("job_rows_warm");
    var (with, without) = (double.MaxValue, double.MaxValue);
    for (var round = 0; round < 3; round++)
    {
      with = Math.Min(with, Write($"job_rows_with_{round}"));
      Index(on: false);
      without = Math.Min(without, Write($"job_rows_without_{round}"));
      Index(on: true);
    }

    return (with, without);
  }

  /// <summary>Joins a RAW, with previews as large as its still's, to every tenth library photo, which shows the RAW; returns how many.</summary>
  private static int SeedRawPairs(string databasePath, int libraryPhotos)
  {
    using var connection = PipelineSqlite.OpenWriter(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        CREATE TEMP TABLE paired AS
        WITH RECURSIVE n(value) AS (SELECT 0 UNION ALL SELECT value + 10 FROM n WHERE value + 10 < $photos)
        SELECT value FROM n;
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, capture_role, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        SELECT 'file_copy_r' || value, (SELECT source_folder_id FROM file_copies WHERE id = 'file_copy_seed_library'), 'raw/IMG_' || value || '.CR2', 'raw', 'img_' || value || '.cr2', 'cr2',
               'minnex_item_l' || value, 'present', 'raw_source', 20000000, 0, 'file_copy_revision_r' || value, $at, $at
        FROM paired;
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        SELECT 'file_copy_revision_r' || value, 'file_copy_r' || value, 1, 'active', 20000000, 0, $at FROM paired;
        UPDATE file_copies SET capture_role = 'processed_still' WHERE id IN (SELECT 'file_copy_l' || value FROM paired);
        UPDATE minnex_items SET file_copy_count = 2, canonical_file_copy_id = 'file_copy_r' || substr(id, length('minnex_item_l') + 1),
            shown_revision_id = 'file_copy_revision_r' || substr(id, length('minnex_item_l') + 1)
        WHERE id IN (SELECT 'minnex_item_l' || value FROM paired);
        INSERT OR IGNORE INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
        SELECT 'tier_' || kind || value, 'file_copy_revision_' || kind || value, 'large', 'tiers/' || kind || value || '.jpg', 1024, 683, 1, 'jpeg', $at, 'derived_thumbnail',
               CASE kind WHEN 'r' THEN 'raw-preview' ELSE 'libvips-still' END, 'libvips-jpeg', 88, '{}', '{}'
        FROM paired CROSS JOIN (SELECT 'l' AS kind UNION ALL SELECT 'r');
        SELECT COUNT(*) FROM paired;
        """;
    command.Parameters.AddWithValue("$photos", libraryPhotos);
    command.Parameters.AddWithValue("$at", At);
    var pairs = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    command.Parameters.Clear();
    command.CommandText = "DROP TABLE temp.paired;";
    command.ExecuteNonQuery();
    transaction.Commit();
    return pairs;
  }

  /// <summary>Gives a job, made in the given state when it is not there, work of its decision step still to do for <paramref name="files"/> files.</summary>
  private static void WaitForDecisions(string databasePath, string jobId, string state, int files, string key)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        INSERT OR IGNORE INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
        VALUES ($job, 'import', 'Import', $state, '[]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', $at);
        INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, ready_items, created_at)
        VALUES ('subtask_' || $job || '_join_near_duplicates', $job, 'join_near_duplicates', 'Join Near-Duplicates', $files, $at);
        WITH RECURSIVE waiting(value) AS (SELECT 0 UNION ALL SELECT value + 1 FROM waiting WHERE value < $files - 1)
        INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at, discovered_file_id)
        SELECT 'subtask_' || $job || '_join_near_duplicates:' || value, 'subtask_' || $job || '_join_near_duplicates', $job, 'minnex_item_' || $key || value, value, 'ready', $at, 'discovered_file_' || $key || value
        FROM waiting;
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$state", state);
    command.Parameters.AddWithValue("$files", files);
    command.Parameters.AddWithValue("$key", key);
    command.Parameters.AddWithValue("$at", At);
    command.ExecuteNonQuery();
    transaction.Commit();
  }

  /// <summary>Reads the photos as the Library's refresh does, 50 times; returns the ms of one read.</summary>
  private static double ReadLibrary(string databasePath, IReadOnlyList<string> keys, int hidden)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var ids = keys.Select(key => $"minnex_item_{key}").ToArray();
    var shown = LibraryItemRecords.ReadIds(connection, ids).Count(record => record.IsTile);
    if (shown != ids.Length - hidden)
    {
      throw new InvalidOperationException($"Every photo read but the {hidden} waiting for their decision shows; {shown} of {ids.Length} do.");
    }

    var read = Stopwatch.StartNew();
    const int Reads = 50;
    for (var turn = 0; turn < Reads; turn++)
    {
      LibraryItemRecords.ReadIds(connection, ids);
    }

    return read.Elapsed.TotalMilliseconds / Reads;
  }

  /// <summary>Finds which of the page's revisions wait for their decision, as a read of the page does, 200 times; returns the ms of one.</summary>
  private static double ReadWaiting(string databasePath, IReadOnlyList<string> keys)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var revisions = keys.Select(key => $"file_copy_revision_{key}").ToArray();
    if (UndecidedNearDuplicates.Revisions(connection, revisions).Count != 100)
    {
      throw new InvalidOperationException("The 100 files of the running import on the page wait for their decision.");
    }

    var read = Stopwatch.StartNew();
    const int Reads = 200;
    for (var turn = 0; turn < Reads; turn++)
    {
      UndecidedNearDuplicates.Revisions(connection, revisions);
    }

    return read.Elapsed.TotalMilliseconds / Reads;
  }

  /// <summary>The dHashes of up to 3,000 real photos of the corpus.</summary>
  private static long[] RealHashes(string repoRoot)
  {
    var folder = Path.Combine(repoRoot, "testdata", "corpora", "import-10k", "photos");
    var files = Directory.GetFiles(folder, "*.jpg", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Take(3_000).ToArray();
    var hashes = new System.Collections.Concurrent.ConcurrentBag<long>();
    LibvipsRuntime.EnsureConfigured();
    Parallel.ForEach(files, path =>
    {
      try
      {
        using var image = NetVips.Image.NewFromFile(path, access: NetVips.Enums.Access.Random);
        hashes.Add(PerceptualHash.ComputeDhash(PerceptualPixels.From(image, CancellationToken.None).DhashPixels));
      }
      catch (NetVips.VipsException)
      {
        // A file the decoder refuses has no dHash, as in the thumbnail stage.
      }
    });

    return hashes.Order().ToArray();
  }

  /// <summary>A real photo's dHash with twelve bits changed: as uneven as real hashes, but no copy of one.</summary>
  private static long Uneven(long[] real, Random random)
  {
    var hash = real[random.Next(real.Length)];
    for (var flip = 0; flip < 12; flip++)
    {
      hash ^= 1L << random.Next(64);
    }

    return hash;
  }

  /// <summary>A hash within two bits of another: a smaller or saved-again copy of its picture.</summary>
  private static long Near(long hash, Random random) => hash ^ (1L << random.Next(64)) ^ (1L << random.Next(64));

  /// <summary>The library's photos, each one file with its revision and perceptual hash, through prepared statements.</summary>
  private static void Seed(string databasePath, IReadOnlyList<long> hashes)
  {
    using var connection = ThumbnailTestSupport.OpenConnection(databasePath);
    using var transaction = connection.BeginTransaction();
    var folder = Scalar(connection, transaction, "SELECT source_folder_id FROM file_copies WHERE id = 'file_copy_seed_library';");
    var importFolder = Scalar(connection, transaction, "SELECT source_folder_id FROM file_copies WHERE id = 'file_copy_seed_import';");
    var jobFolder = Scalar(connection, transaction, "SELECT job_source_folder_id FROM discovered_files WHERE id = 'discovered_file_seed_import';");
    using var rows = new Rows(connection, transaction);
    for (var index = 0; index < hashes.Count; index++)
    {
      rows.File($"l{index}", folder, $"{index / 1000}/IMG_{index}.jpg", null);
      rows.Hash($"l{index}", hashes[index]);
    }

    for (var index = 0; index < ImportFiles; index++)
    {
      rows.File($"i{index}", importFolder, $"{index / 1000}/DSC_{index}.jpg", jobFolder);
    }

    transaction.Commit();
  }

  /// <summary>Writes the perceptual hashes of import files as the previews' commits do, 32 a transaction; returns the writer's µs per file.</summary>
  private static double WriteHashes(string databasePath, string prefix, int first, int count, Func<int, long> hashOf)
  {
    var repository = new PerceptualHashRepository();
    using var connection = PipelineSqlite.OpenWriter(databasePath);
    var writer = TimeSpan.Zero;
    for (var start = first; start < first + count; start += 32)
    {
      var clock = Stopwatch.StartNew();
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      for (var index = start; index < Math.Min(first + count, start + 32); index++)
      {
        repository.Upsert(command, new PerceptualHashWrite($"file_copy_revision_{prefix}{index}", hashOf(index), 0, 1, FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, 1, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
      }

      transaction.Commit();

      // As the engine writer does: the log goes back into the database after every thousand pages written.
      PipelineSqlite.NoteCommit(connection, databasePath);
      PipelineSqlite.CheckpointIfDue(connection, databasePath);
      writer += clock.Elapsed;
    }

    return writer.TotalMicroseconds / count;
  }

  private static void Checkpoint(string databasePath)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
    command.ExecuteNonQuery();
  }

  private static void DropTriggers(string databasePath)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        DROP TRIGGER perceptual_hashes_dhash_added; DROP TRIGGER perceptual_hashes_dhash_changed; DROP TRIGGER perceptual_hashes_dhash_removed;
        DROP TRIGGER dhash_segments_added; DROP TRIGGER dhash_segments_removed;
        """;
    command.ExecuteNonQuery();
  }

  /// <summary>Creates the triggers again and indexes the hashes written without them, as a start fills a library made before them.</summary>
  private static void RestoreIndex(string databasePath)
  {
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      foreach (var statement in DhashSegmentStore.SchemaPart.Statements)
      {
        command.CommandText = statement;
        command.ExecuteNonQuery();
      }

      command.CommandText = "UPDATE dhash_segment_counts SET filled = 0, revisions = (SELECT COUNT(*) FROM dhash_segments);";
      command.ExecuteNonQuery();
    }

    DhashSegmentStore.Fill(databasePath);
  }

  /// <summary>Checks and decides the import's files at these indexes in claims of 4, as a lane does; returns the lane's and the writer's µs per file.</summary>
  private static (double Lane, double Writer) Decide(string databasePath, JoinNearDuplicatesStageExecutor executor, IReadOnlyList<int> indexes)
  {
    using var jobParams = JsonDocument.Parse("{}");
    var context = new StageLaneContext(databasePath, "job_import", LibraryTestRecords.SubtaskId("job_import", CopyStageContracts.JoinNearDuplicatesStageId.Value), CopyStageContracts.JoinNearDuplicatesStageId, PipelineExecutionClass.StreamingItemWorker, jobParams.RootElement.Clone(), 0, (_, _) => { });
    using var lane = executor.OpenLane(context);
    using var connection = PipelineSqlite.OpenWriter(databasePath);
    var (laneTime, writer) = (TimeSpan.Zero, TimeSpan.Zero);
    for (var start = 0; start < indexes.Count; start += 4)
    {
      var items = indexes.Skip(start).Take(4).Select(index => new PipelineWorkItem($"item_i{index}", index, null, $"discovered_file_i{index}", $"minnex_item_i{index}")).ToArray();
      var clock = Stopwatch.StartNew();
      var commit = lane.ExecuteBatch(items, CancellationToken.None);
      laneTime += clock.Elapsed;
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      clock.Restart();
      var results = commit(command);
      writer += clock.Elapsed;
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
      PipelineSqlite.CheckpointIfDue(connection, databasePath);
      if (results.FirstOrDefault(result => !result.Result.Success || result.Result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] != CopyDecisions.Photo) is { } wrong)
      {
        throw new InvalidOperationException($"Item {wrong.ItemId} should be a photo of its own, its picture never decoded here; got {(wrong.Result.Success ? wrong.Result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] : wrong.Result.ErrorMessage)}.");
      }
    }

    return (laneTime.TotalMicroseconds / indexes.Count, writer.TotalMicroseconds / indexes.Count);
  }

  private static string Scalar(SqliteConnection connection, SqliteTransaction transaction, string sql)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    return (string)command.ExecuteScalar()!;
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

  /// <summary>The rows of one file as a scan writes them, and its perceptual hash, through prepared statements.</summary>
  private sealed class Rows : IDisposable
  {
    private readonly SqliteCommand item;
    private readonly SqliteCommand copy;
    private readonly SqliteCommand revision;
    private readonly SqliteCommand discovered;
    private readonly SqliteCommand hash;

    public Rows(SqliteConnection connection, SqliteTransaction transaction)
    {
      item = Prepare(connection, transaction, "INSERT INTO minnex_items (id, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at) VALUES ($item, $copy, $revision, $name, $at, $at);");
      copy = Prepare(connection, transaction, """
          INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
          VALUES ($copy, $folder, $path, $folderKey, $nameKey, 'jpg', $item, 'present', 2000000, 0, $revision, $at, $at);
          """);
      revision = Prepare(connection, transaction, "INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at) VALUES ($revision, $copy, 1, 'active', 2000000, 0, $at);");
      discovered = Prepare(connection, transaction, """
          INSERT INTO discovered_files (id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
          VALUES ($discovered, 'job_import', $jobFolder, $copy, $revision, 'new', $path, 2000000, $at, 'jpg', $at);
          """);
      hash = Prepare(connection, transaction, "INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, hashed_at) VALUES ($revision, $dhash, 0, 1, $at);");
    }

    public void File(string key, string folder, string path, string? jobFolder)
    {
      var slash = path.LastIndexOf('/');
      Run(item, ("$item", $"minnex_item_{key}"), ("$copy", $"file_copy_{key}"), ("$revision", $"file_copy_revision_{key}"), ("$name", path[(slash + 1)..]), ("$at", At));
      Run(copy, ("$copy", $"file_copy_{key}"), ("$folder", folder), ("$path", path), ("$folderKey", path[..slash]), ("$nameKey", path[(slash + 1)..].ToLowerInvariant()), ("$item", $"minnex_item_{key}"), ("$revision", $"file_copy_revision_{key}"), ("$at", At));
      Run(revision, ("$revision", $"file_copy_revision_{key}"), ("$copy", $"file_copy_{key}"), ("$at", At));
      if (jobFolder is not null)
      {
        Run(discovered, ("$discovered", $"discovered_file_{key}"), ("$jobFolder", jobFolder), ("$copy", $"file_copy_{key}"), ("$revision", $"file_copy_revision_{key}"), ("$path", path), ("$at", At));
      }
    }

    public void Hash(string key, long dhash) => Run(hash, ("$revision", $"file_copy_revision_{key}"), ("$dhash", dhash), ("$at", At));

    public void Dispose()
    {
      item.Dispose();
      copy.Dispose();
      revision.Dispose();
      discovered.Dispose();
      hash.Dispose();
    }

    private static SqliteCommand Prepare(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
      var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = sql;
      return command;
    }

    private static void Run(SqliteCommand command, params (string Name, object Value)[] parameters)
    {
      command.Parameters.Clear();
      foreach (var (name, value) in parameters)
      {
        command.Parameters.AddWithValue(name, value);
      }

      command.ExecuteNonQuery();
    }
  }
}
