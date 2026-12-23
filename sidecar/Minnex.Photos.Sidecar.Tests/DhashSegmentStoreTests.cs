using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The dHash segment index: it follows every write of a perceptual hash and counts what it holds, a library made
/// before it is filled once in the background, a fill that fails is tried again while the steps that look up say they
/// wait for it, and its lookups find the pairs the dHash rule finds over all files.
/// </summary>
internal static class DhashSegmentStoreTests
{
  public static void Run()
  {
    TheIndexFollowsEveryWriteOfAHash();
    ALibraryMadeBeforeTheIndexIsFilledOnce();
    AFillThatFailsIsTriedAgainWhileTheStepsThatLookUpSayTheyWait();
    TheIndexFindsThePairsTheRuleOverAllFilesFinds();
    DeletedMinnexItemsAreExcludedByBothNearAndAll();
    Console.WriteLine("dHash segment index tests passed.");
  }

  private static void TheIndexFollowsEveryWriteOfAHash()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var revisions = LibraryTestRecords.SeedFiles(database.Path, "job_index", Path.Combine(database.Root, "photos"), new[] { ("a", "a.jpg", 1L), ("b", "b.jpg", 1L) });
    var repository = new PerceptualHashRepository();
    const long first = -0x1234_5678_9ABC_DEF0;
    const long second = 0x0FED_CBA9_8765_4321;
    Write(database.Path, command => repository.Upsert(command, Hash(revisions[0], first)));
    Require(Segments(database.Path, revisions[0]) == Expected(first), $"A new hash is indexed by its five segments; got {Segments(database.Path, revisions[0])}.");
    Require(Population(database.Path) == 1, "The index counts the hash it holds.");

    Write(database.Path, command => repository.Upsert(command, Hash(revisions[0], second)));
    Require(Segments(database.Path, revisions[0]) == Expected(second), "A hash decoded again replaces its segments.");
    Write(database.Path, command => repository.Upsert(command, Hash(revisions[0], second)));
    Require(Population(database.Path) == 1, "A revision is held once however often it is hashed.");

    Write(database.Path, command =>
    {
      command.CommandText = "INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, hashed_at) VALUES ($revision, NULL, NULL, 1, '2026-01-01T00:00:00.000Z');";
      command.Parameters.AddWithValue("$revision", revisions[1]);
      command.ExecuteNonQuery();
    });
    Require(Segments(database.Path, revisions[1]) is null && Population(database.Path) == 1, "A revision without a dHash is not indexed.");

    Write(database.Path, command =>
    {
      command.CommandText = "DELETE FROM perceptual_hashes WHERE revision_id = $revision;";
      command.Parameters.AddWithValue("$revision", revisions[0]);
      command.ExecuteNonQuery();
    });
    Require(Segments(database.Path, revisions[0]) is null && Population(database.Path) == 0, "A hash removed leaves the index.");
  }

  private static void ALibraryMadeBeforeTheIndexIsFilledOnce()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var revisions = LibraryTestRecords.SeedFiles(database.Path, "job_index", Path.Combine(database.Root, "photos"), Enumerable.Range(0, 7).Select(index => ($"f{index}", $"f{index}.jpg", 1L)).ToArray());
    var repository = new PerceptualHashRepository();
    var random = new Random(3);
    var hashes = revisions.ToDictionary(revision => revision, _ => random.NextInt64(long.MinValue, long.MaxValue), StringComparer.Ordinal);
    Write(database.Path, command =>
    {
      foreach (var (revision, hash) in hashes)
      {
        repository.Upsert(command, Hash(revision, hash));
      }

      // The library before the index: its hashes are not in it and it is not filled.
      command.Parameters.Clear();
      command.CommandText = "DELETE FROM dhash_segments; UPDATE dhash_segment_counts SET filled = 0;";
      command.ExecuteNonQuery();
    });
    Require(Population(database.Path) == 0, "The library holds no indexed hash before it is filled.");

    var added = DhashSegmentStore.Fill(database.Path, revisionsPerTurn: 3);

    Require(added == hashes.Count, $"Every hash is filled in; {added} were.");
    Require(hashes.All(entry => Segments(database.Path, entry.Key) == Expected(entry.Value)), "Each filled hash has its five segments.");
    Require(Population(database.Path) == hashes.Count, "The filled hashes are counted.");
    Require(ThumbnailTestSupport.Scalar<long>(database.Path, "SELECT filled FROM dhash_segment_counts;") == 1, "The library is marked filled.");
    Require(DhashSegmentStore.Fill(database.Path) == 0, "A filled library is left at once.");
  }

  /// <summary>
  /// A library of look-alike groups, scattered photos and many flat pictures of one dHash: for every file, the index
  /// finds the same 12 nearest files within 4 bits as the dHash rule of the candidates does over all files at once,
  /// leaving out the flat pictures' segment values.
  /// </summary>
  /// <summary>
  /// A fill that fails (here the hashes cannot be read) is reported and tried again until the index is filled, never
  /// left to the next start; until then the job's steps that look up the index say they wait for it, and the others do not.
  /// </summary>
  private static void AFillThatFailsIsTriedAgainWhileTheStepsThatLookUpSayTheyWait()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var revisions = LibraryTestRecords.SeedFiles(database.Path, "job_index", Path.Combine(database.Root, "photos"), Enumerable.Range(0, 4).Select(index => ($"f{index}", $"f{index}.jpg", 1L)).ToArray());
    var repository = new PerceptualHashRepository();
    var random = new Random(4);
    Write(database.Path, command =>
    {
      foreach (var revision in revisions)
      {
        repository.Upsert(command, Hash(revision, random.NextInt64(long.MinValue, long.MaxValue)));
      }

      command.Parameters.Clear();
      command.CommandText = "DELETE FROM dhash_segments; UPDATE dhash_segment_counts SET filled = 0; ALTER TABLE perceptual_hashes RENAME TO perceptual_hashes_away;";
      command.ExecuteNonQuery();
    });

    (string SubtaskId, string StageId) Unfinished(StageId stage) => ($"subtask_job_index_{stage.Value}", stage.Value);
    var subtasks = new[]
    {
      Unfinished(CopyStageContracts.JoinNearDuplicatesStageId),
      Unfinished(CopyStageContracts.DetectDuplicatesStageId),
      Unfinished(CopyStageContracts.FuseMetadataStageId),
    };
    var scheduled = new Dictionary<string, string>(StringComparer.Ordinal) { ["subtask_job_index_fuse_metadata"] = PipelineWaitReason.Upstream };
    string Told(IReadOnlyDictionary<string, string> reasons) => string.Join(", ", reasons.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
    var waiting = DhashSegmentStore.WaitReasons(database.Path, subtasks, scheduled);
    Require(
        Told(waiting) == "subtask_job_index_detect_duplicates=picture_index, subtask_job_index_fuse_metadata=upstream, subtask_job_index_join_near_duplicates=picture_index",
        $"While the index is not filled, the near-duplicate and copy steps say they wait for it and the other steps keep the scheduler's reasons; got {Told(waiting)}.");

    var failures = new List<Exception>();
    var added = DhashSegmentStore.FillUntilFilledAsync(
        database.Path,
        failure =>
        {
          failures.Add(failure);
          if (failures.Count == 2)
          {
            Write(database.Path, command =>
            {
              command.CommandText = "ALTER TABLE perceptual_hashes_away RENAME TO perceptual_hashes;";
              command.ExecuteNonQuery();
            });
          }
        },
        CancellationToken.None,
        TimeSpan.FromMilliseconds(10)).GetAwaiter().GetResult();

    Require(failures.Count == 2 && failures.All(failure => failure is SqliteException), $"Each failed fill is reported; {failures.Count} were.");
    Require(added == revisions.Count && Population(database.Path) == revisions.Count, $"The fill tried again fills the index; {added} hashes were added.");
    Require(Told(DhashSegmentStore.WaitReasons(database.Path, subtasks, scheduled)) == Told(scheduled), "Once filled, no step waits for the index.");
  }

  private static void TheIndexFindsThePairsTheRuleOverAllFilesFinds()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var random = new Random(11);
    var hashes = new List<long>();
    for (var group = 0; group < 200; group++)
    {
      var basis = random.NextInt64(long.MinValue, long.MaxValue);
      for (var member = random.Next(1, 7); member > 0; member--)
      {
        var hash = basis;
        for (var flip = random.Next(0, 7); flip > 0; flip--)
        {
          hash ^= 1L << random.Next(0, 64);
        }

        hashes.Add(hash);
      }
    }

    hashes.AddRange(Enumerable.Repeat(0L, 300));
    var files = hashes.Select((_, index) => ($"f{index:0000}", $"f{index:0000}.jpg", 1L)).ToArray();
    var revisions = LibraryTestRecords.SeedFiles(database.Path, "job_index", Path.Combine(database.Root, "photos"), files);
    var repository = new PerceptualHashRepository();
    Write(database.Path, command =>
    {
      for (var index = 0; index < hashes.Count; index++)
      {
        repository.Upsert(command, Hash(revisions[index], hashes[index]));
      }
    });

    var evidence = files.Select((file, index) => new CopyEvidence { FileCopyId = $"file_copy_{file.Item1}", Dhash = hashes[index] }).ToArray();
    using var connection = PipelineSqlite.OpenRead(database.Path);
    var limit = DhashSegmentStore.BucketLimit(DhashSegmentStore.Population(connection));
    Require(limit == CopyCandidates.IndexBucketLimit, $"The bucket limit follows the population as the rule's does; got {limit}.");
    foreach (var index in Enumerable.Range(0, hashes.Count).Where(index => index % 7 == 0 || index >= hashes.Count - 3))
    {
      var query = evidence[index];
      var rule = CopyCandidates.Find(evidence, new Dictionary<string, IReadOnlyList<CopyNeighbor>>(), new HashSet<string> { query.FileCopyId })
          .Select(candidate => (candidate.First, candidate.Second))
          .OrderBy(pair => pair.First, StringComparer.Ordinal).ThenBy(pair => pair.Second, StringComparer.Ordinal)
          .ToArray();
      var near = DhashSegmentStore.Near(connection, new[] { new DhashQuery(query.FileCopyId, revisions[index], hashes[index], null) }, limit);
      var found = CopySweepStore.NearestPairs(near)
          .Select(pair => string.CompareOrdinal(pair.First, pair.Second) < 0 ? (pair.First, pair.Second) : (pair.Second, pair.First))
          .OrderBy(pair => pair.Item1, StringComparer.Ordinal).ThenBy(pair => pair.Item2, StringComparer.Ordinal)
          .ToArray();
      Require(found.SequenceEqual(rule), $"File {query.FileCopyId} finds what the rule finds: {string.Join(" ", found)} against {string.Join(" ", rule)}.");
    }
  }

  private static void DeletedMinnexItemsAreExcludedByBothNearAndAll()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var revisions = LibraryTestRecords.SeedFiles(
        database.Path,
        "job_index",
        Path.Combine(database.Root, "photos"),
        new[] { ("a", "a.jpg", 1L), ("b", "b.jpg", 1L), ("c", "c.jpg", 1L) });
    var repository = new PerceptualHashRepository();
    const long basis = 0x1234_5678_9ABC_DEF0L;
    Write(database.Path, command =>
    {
      repository.Upsert(command, Hash(revisions[0], basis));
      repository.Upsert(command, Hash(revisions[1], basis ^ 0x03L)); // 2 bits away, active
      repository.Upsert(command, Hash(revisions[2], basis ^ 0x01L)); // 1 bit away, deleted
      command.Parameters.Clear();
      command.CommandText = "UPDATE minnex_items SET state = 'deleted', deleted_at = '2026-01-02T00:00:00.000Z' WHERE id = 'minnex_item_c';";
      command.ExecuteNonQuery();
    });

    using var connection = PipelineSqlite.OpenRead(database.Path);
    var limit = DhashSegmentStore.BucketLimit(DhashSegmentStore.Population(connection));
    var near = DhashSegmentStore.Near(connection, new[] { new DhashQuery("file_copy_a", revisions[0], basis, null) }, limit, maxDistance: 4);
    var nearIds = near["file_copy_a"].Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();
    Require(nearIds.SequenceEqual(new[] { "file_copy_b" }), $"DhashSegmentStore.Near must exclude deleted minnex items; got [{string.Join(", ", nearIds)}].");

    var allIds = DhashSegmentStore.All(connection).Select(entry => entry.FileCopyId).ToArray();
    Require(allIds.SequenceEqual(new[] { "file_copy_a", "file_copy_b" }), $"DhashSegmentStore.All must exclude deleted minnex items; got [{string.Join(", ", allIds)}].");
  }

  private static PerceptualHashWrite Hash(string revisionId, long dhash) =>
      new(revisionId, dhash, 0, 1, FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, 1, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

  private static string Expected(long dhash) => $"{dhash}|{string.Join("|", Enumerable.Range(0, DhashSegments.Count).Select(segment => DhashSegments.Value(dhash, segment)))}";

  private static string? Segments(string databasePath, string revisionId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT dhash || '|' || s0 || '|' || s1 || '|' || s2 || '|' || s3 || '|' || s4 FROM dhash_segments WHERE revision_id = $revision;";
    command.Parameters.AddWithValue("$revision", revisionId);
    return command.ExecuteScalar() as string;
  }

  private static long Population(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return DhashSegmentStore.Population(connection);
  }

  private static void Write(string databasePath, Action<SqliteCommand> write)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    write(command);
    transaction.Commit();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
