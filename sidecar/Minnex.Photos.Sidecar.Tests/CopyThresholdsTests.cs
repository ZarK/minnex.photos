using System.Numerics;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// Configurable copy-detection thresholds: reading stored library settings with measured defaults,
/// applying changed thresholds to subsequent sweeps without splitting already-joined photos,
/// building <see cref="DhashIndex"/> with <c>t + 1</c> segments for all <c>t</c> from 0 to 63,
/// and emitting the high-threshold warning once per lane run when <c>t &gt; 4</c>.
/// </summary>
internal static class CopyThresholdsTests
{
  public static void Run()
  {
    EmptyLibrarySettingsReadsDefaults();
    MalformedOrOutOfRangeStoredSettingsFailLoudly();
    FourBitPairIsCandidateWithDefaultAndNotWithThresholdThree();
    SixBitPairAcrossAllFiveSegmentsFoundWithThresholdSixInFullAndIncrementalSweep();
    DhashIndexWithTPlusOneSegmentsMatchesBruteForceForZeroFourSixAndTwenty();
    DhashIndexRevisitUpdatesMinimumDistanceWithAndWithoutSlot();
    JoinNearDuplicatesReusesHighThresholdIndexAcrossBatchAndRebuildsWhenHashesChange();
    HighHammingThresholdEmitsWarningOnceAndDefaultEmitsNone();
    AnyDayLookAlikeCosineThresholdControlsDifferentDayCandidates();
    SameShotThresholdControlsPixelJoin();
    ExistingJoinedPhotoSurvivesStricterThresholdSweep();
    Console.WriteLine("Copy thresholds tests passed.");
  }

  private static void EmptyLibrarySettingsReadsDefaults()
  {
    using var library = new CopyStageTestLibrary();
    using var connection = library.Open();
    var read = CopyThresholds.Read(connection);
    Require(read == CopyThresholds.Defaults, $"Empty library_settings must equal CopyThresholds.Defaults; got {read}.");
  }

  private static void MalformedOrOutOfRangeStoredSettingsFailLoudly()
  {
    using var library = new CopyStageTestLibrary();
    SetThreshold(library, IntentSettings.PerceptualHammingThreshold, 5);
    library.Execute("UPDATE library_settings SET value = '64' WHERE key = 'duplicates.perceptualHammingThreshold';");
    using (var connection = library.Open())
    {
      RequireThrows<InvalidOperationException>(() => CopyThresholds.Read(connection), "Out-of-range perceptualHammingThreshold in SQLite must fail loudly.");
    }

    library.Execute("UPDATE library_settings SET value = '\"bad\"' WHERE key = 'duplicates.perceptualHammingThreshold';");
    using (var connection = library.Open())
    {
      RequireThrows<InvalidOperationException>(() => CopyThresholds.Read(connection), "Wrong-type stored threshold must fail loudly.");
    }

    library.Execute("DELETE FROM library_settings;");
    SetThreshold(library, IntentSettings.SameShotThreshold, 0.90);
    library.Execute("UPDATE library_settings SET value = '1.5' WHERE key = 'duplicates.sameShotThreshold';");
    using (var connection = library.Open())
    {
      RequireThrows<InvalidOperationException>(() => CopyThresholds.Read(connection), "Out-of-range sameShotThreshold in SQLite must fail loudly.");
    }
  }

  private static void FourBitPairIsCandidateWithDefaultAndNotWithThresholdThree()
  {
    const long baseHash = 0x1234_5678_9ABC_DEF0L;
    const long fourBitsAway = baseHash ^ 0x0000_0000_0000_000FL; // 4 bits apart
    Require(BitOperations.PopCount((ulong)(baseHash ^ fourBitsAway)) == 4, "Test hashes must differ in 4 bits.");
    var scene = CopyStageTestLibrary.Scene(512, 384, seed: 41);

    // Default threshold (4): 4-bit pair is found by dhash_index and joined.
    using (var library = new CopyStageTestLibrary())
    {
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", scene);
      library.SetTier("b", scene);
      SetDhash(library, "a", baseHash);
      SetDhash(library, "b", fourBitsAway);

      library.Run(library.DuplicatesStage(), a, b);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "4-bit pair joins under default threshold 4.");
      Require(library.Scalar<string>("SELECT source || '|' || outcome FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "dhash_index|joined", "Default threshold finds the 4-bit pair via dhash_index.");
    }

    // Threshold lowered to 3: 4-bit pair is not a candidate and stays separate.
    using (var library = new CopyStageTestLibrary())
    {
      SetThreshold(library, IntentSettings.PerceptualHammingThreshold, 3);
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", scene);
      library.SetTier("b", scene);
      SetDhash(library, "a", baseHash);
      SetDhash(library, "b", fourBitsAway);

      library.Run(library.DuplicatesStage(), a, b);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", "4-bit pair is not joined when threshold is 3.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions;") == 0, "4-bit pair is not even a candidate when threshold is 3.");
    }
  }

  private static void SixBitPairAcrossAllFiveSegmentsFoundWithThresholdSixInFullAndIncrementalSweep()
  {
    const long baseHash = 0x0F0F_0F0F_0F0F_0F0FL;
    // One flipped bit in each of segments 0..3 and two in segment 4: every 5-segment value differs.
    const long spreadMask = (1L << 52) | (1L << 39) | (1L << 26) | (1L << 13) | (1L << 1) | 1L;
    const long sixBitsAway = baseHash ^ spreadMask;
    Require(BitOperations.PopCount((ulong)(baseHash ^ sixBitsAway)) == 6, "Test hashes must differ in 6 bits.");
    for (var seg = 0; seg < DhashSegments.Count; seg++)
    {
      Require(DhashSegments.Value(baseHash, seg) != DhashSegments.Value(sixBitsAway, seg), $"Segment {seg} must differ so the 5-segment index misses the pair.");
    }

    var scene = CopyStageTestLibrary.Scene(512, 384, seed: 62);

    // Default threshold (4): 6-bit spread pair is not a candidate.
    using (var library = new CopyStageTestLibrary())
    {
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", scene);
      library.SetTier("b", scene);
      SetDhash(library, "a", baseHash);
      SetDhash(library, "b", sixBitsAway);

      library.Run(library.DuplicatesStage(), a, b);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", "6-bit pair is not joined at default threshold 4.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions;") == 0, "6-bit pair is not a candidate at default threshold 4.");
    }

    // Threshold 6 in full sweep (both files swept together): found and joined.
    using (var library = new CopyStageTestLibrary())
    {
      SetThreshold(library, IntentSettings.PerceptualHammingThreshold, 6);
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", scene);
      library.SetTier("b", scene);
      SetDhash(library, "a", baseHash);
      SetDhash(library, "b", sixBitsAway);

      library.Run(library.DuplicatesStage(), a, b);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "Full sweep with threshold 6 joins the 6-bit spread pair.");
      Require(library.Scalar<string>("SELECT source || '|' || outcome FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "dhash_index|joined", "Full sweep finds the 6-bit pair through dhash_index.");
    }

    // Threshold 6 in incremental sweep (a swept earlier, then b swept alone): found and joined.
    using (var library = new CopyStageTestLibrary())
    {
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      library.SetTier("a", scene);
      SetDhash(library, "a", baseHash);
      library.Run(library.DuplicatesStage(), a);

      SetThreshold(library, IntentSettings.PerceptualHammingThreshold, 6);
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("b", scene);
      SetDhash(library, "b", sixBitsAway);

      library.Run(library.DuplicatesStage(), b);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "Incremental sweep with threshold 6 joins the 6-bit spread pair.");
    }

    // Threshold 6 in JoinNearDuplicatesStage: early join also uses t + 1 segments.
    using (var library = new CopyStageTestLibrary())
    {
      SetThreshold(library, IntentSettings.PerceptualHammingThreshold, 6);
      library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", scene);
      library.SetTier("b", scene);
      SetDhash(library, "a", baseHash);
      SetDhash(library, "b", sixBitsAway);

      var result = library.Run(library.NearStage(), b).Single().Result;
      Require(result.Success && library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "JoinNearDuplicatesStage with threshold 6 finds and joins the 6-bit spread pair.");
    }
  }

  private static void DhashIndexWithTPlusOneSegmentsMatchesBruteForceForZeroFourSixAndTwenty()
  {
    var rng = new Random(122);
    var hashes = new long[200];
    for (var i = 0; i < 40; i++)
    {
      hashes[i] = NextInt64(rng);
    }

    // Plant neighbors at controlled Hamming distances (0, 1, 2, 4, 6, 10, 15, 20, 25) plus random hashes.
    var plantedDistances = new[] { 0, 1, 2, 4, 6, 10, 15, 20, 25 };
    for (var i = 40; i < 160; i++)
    {
      var anchor = hashes[rng.Next(40)];
      var flipCount = plantedDistances[i % plantedDistances.Length];
      hashes[i] = FlipBits(anchor, flipCount, rng);
    }

    for (var i = 160; i < 200; i++)
    {
      hashes[i] = NextInt64(rng);
    }

    foreach (var t in new[] { 0, 4, 6, 20 })
    {
      var index = new DhashIndex(hashes, int.MaxValue, t + 1);
      var seen = new int[hashes.Length];
      var stamp = 0;
      var totalMatches = 0;

      for (var i = 0; i < hashes.Length; i++)
      {
        var actual = index.Near(new[] { hashes[i] }, i, t, int.MaxValue, seen, ++stamp);
        var expected = new List<(int Position, int Distance)>();
        for (var j = 0; j < hashes.Length; j++)
        {
          if (j == i)
          {
            continue;
          }

          var dist = BitOperations.PopCount((ulong)(hashes[i] ^ hashes[j]));
          if (dist <= t)
          {
            expected.Add((j, dist));
          }
        }

        expected.Sort((left, right) => left.Distance != right.Distance ? left.Distance.CompareTo(right.Distance) : left.Position.CompareTo(right.Position));
        totalMatches += expected.Count;
        Require(actual.SequenceEqual(expected), $"DhashIndex(t={t}, segments={t + 1}) mismatch for query {i}: actual={actual.Count}, expected={expected.Count}.");
      }

      Require(totalMatches > 0, $"Test dataset must contain matches for t={t}.");
    }

    RequireThrows<ArgumentOutOfRangeException>(() => new DhashIndex(hashes, int.MaxValue, 0), "segmentCount = 0 must throw.");
    RequireThrows<ArgumentOutOfRangeException>(() => new DhashIndex(hashes, int.MaxValue, 65), "segmentCount = 65 must throw.");
  }

  private static void DhashIndexRevisitUpdatesMinimumDistanceWithAndWithoutSlot()
  {
    const long anchor = 0x1234_5678_9ABC_DEF0L;
    var hashes = new[]
    {
      anchor,
      anchor ^ 0x0FL,       // 4 bits from query0, 1 bit from query1
      anchor ^ 0x03L,       // 2 bits from query0, 1 bit from query1
      anchor ^ 0x07L,       // 3 bits from query0, 0 bits from query1
      ~anchor,              // 64 bits away (out of range)
    };
    var queries = new[] { anchor, anchor ^ 0x07L };
    var index = new DhashIndex(hashes, int.MaxValue, segmentCount: 5);

    var seenWithSlot = new int[hashes.Length];
    var slot = new int[hashes.Length];
    var withSlot = index.Near(queries, self: 0, maximumDistance: 4, limit: 10, seenWithSlot, stamp: 1, slot: slot);

    var seenNoSlot = new int[hashes.Length];
    var withoutSlot = index.Near(queries, self: 0, maximumDistance: 4, limit: 10, seenNoSlot, stamp: 1);

    var expected = new[] { (3, 0), (1, 1), (2, 1) };
    Require(withSlot.SequenceEqual(expected), $"DhashIndex.Near with slot mismatch: [{string.Join(", ", withSlot)}].");
    Require(withoutSlot.SequenceEqual(expected), $"DhashIndex.Near without slot mismatch: [{string.Join(", ", withoutSlot)}].");

    RequireThrows<ArgumentException>(() => index.Near(queries, 0, 4, 10, new int[hashes.Length - 1], 1), "Short seen array must throw.");
    RequireThrows<ArgumentException>(() => index.Near(queries, 0, 4, 10, new int[hashes.Length], 1, new int[hashes.Length - 1]), "Short slot array must throw.");
  }

  private static void JoinNearDuplicatesReusesHighThresholdIndexAcrossBatchAndRebuildsWhenHashesChange()
  {
    const long spreadMask = (1L << 52) | (1L << 39) | (1L << 26) | (1L << 13) | (1L << 1) | 1L;
    const long base1 = 0x0101_0101_0101_0101L;
    const long base2 = 0x0F0F_F0F0_0F0F_F0F0L;
    const long base3 = 0x3333_CCCC_3333_CCCCL;
    const long baseDel = 0x5555_AAAA_5555_AAAAL;
    const long base4 = 0x7777_1111_EEEE_8888L;

    var scene1 = CopyStageTestLibrary.Scene(512, 384, seed: 211);
    var scene2 = CopyStageTestLibrary.Scene(512, 384, seed: 212);
    var scene3 = CopyStageTestLibrary.Scene(512, 384, seed: 213);
    var scene4 = CopyStageTestLibrary.Scene(512, 384, seed: 214);

    using var library = new CopyStageTestLibrary();
    SetThreshold(library, IntentSettings.PerceptualHammingThreshold, 6);

    library.AddFile("a1", "Photos/a1.jpg", CaptureOn("2020-01-01T10:00:00"));
    library.AddFile("a2", "Photos/a2.jpg", CaptureOn("2020-01-02T10:00:00"));
    library.AddFile("a3", "Photos/a3.jpg", CaptureOn("2020-01-03T10:00:00"));
    library.AddFile("del", "Photos/del.jpg", CaptureOn("2020-01-04T10:00:00"));
    var b1 = library.AddFile("b1", "Copy/b1.jpg", CaptureOn("2020-02-01T10:00:00"));
    var b2 = library.AddFile("b2", "Copy/b2.jpg", CaptureOn("2020-02-02T10:00:00"));
    var b3 = library.AddFile("b3", "Copy/b3.jpg", CaptureOn("2020-02-03T10:00:00"));
    var bDel = library.AddFile("bdel", "Copy/bdel.jpg", CaptureOn("2020-02-04T10:00:00"));

    library.SetTier("a1", scene1);
    library.SetTier("b1", scene1);
    library.SetTier("a2", scene2);
    library.SetTier("b2", scene2);
    library.SetTier("a3", scene3);
    library.SetTier("b3", scene3);
    library.SetTier("del", scene1);
    library.SetTier("bdel", scene1);

    SetDhash(library, "a1", base1);
    SetDhash(library, "b1", base1 ^ spreadMask);
    SetDhash(library, "a2", base2);
    SetDhash(library, "b2", base2 ^ spreadMask);
    SetDhash(library, "a3", base3);
    SetDhash(library, "b3", base3 ^ spreadMask);
    SetDhash(library, "del", baseDel);
    SetDhash(library, "bdel", baseDel ^ spreadMask);
    library.MinnexItems.Delete("minnex_item_del");

    var stage = library.NearStage();
    var context = new StageLaneContext(
        library.DatabasePath,
        CopyStageTestLibrary.JobId,
        LibraryTestRecords.SubtaskId(CopyStageTestLibrary.JobId, stage.StageId.Value),
        stage.StageId,
        PipelineExecutionClass.StreamingItemWorker,
        System.Text.Json.JsonDocument.Parse("{}").RootElement,
        0,
        (_, _) => { });

    void RunOnLane(IStageLane lane, params PipelineWorkItem[] batch)
    {
      var commit = lane.ExecuteBatch(batch, CancellationToken.None);
      using var connection = library.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var results = commit(command);
      transaction.Commit();
      Require(results.Count == batch.Length && results.All(r => r.Result.Success), $"Expected all {batch.Length} items to succeed; got {results.Count}.");
    }

    using var lane = stage.OpenLane(context);

    // Batch 1 (2 files): builds the high-threshold index once and reuses it across both files in the batch.
    RunOnLane(lane, b1, b2);
    Require(stage.HighThresholdIndexBuilds == 1, $"Expected 1 index build across batch 1; got {stage.HighThresholdIndexBuilds}.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b1';") == "minnex_item_a1", "b1 joins a1 at threshold 6.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b2';") == "minnex_item_a2", "b2 joins a2 at threshold 6.");

    // Batch 2 (2 files, unchanged hashes): reuses the lane index with zero additional builds, and ignores deleted photo.
    RunOnLane(lane, b3, bDel);
    Require(stage.HighThresholdIndexBuilds == 1, $"Expected lane index reuse across unchanged batch 2; got {stage.HighThresholdIndexBuilds} builds.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b3';") == "minnex_item_a3", "b3 joins a3 via the reused lane index.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_bdel';") == "minnex_item_bdel", "Deleted minnex item is excluded at threshold 6.");

    // Batch 3 after new hashes arrive: generation changes, so the lane rebuilds once and joins against the new photo.
    library.AddFile("a4", "Photos/a4.jpg", CaptureOn("2020-01-05T10:00:00"));
    var b4 = library.AddFile("b4", "Copy/b4.jpg", CaptureOn("2020-02-05T10:00:00"));
    library.SetTier("a4", scene4);
    library.SetTier("b4", scene4);
    SetDhash(library, "a4", base4);
    SetDhash(library, "b4", base4 ^ spreadMask);

    RunOnLane(lane, b4);
    Require(stage.HighThresholdIndexBuilds == 2, $"Expected rebuild after new hashes landed; got {stage.HighThresholdIndexBuilds} builds.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b4';") == "minnex_item_a4", "b4 joins newly hashed a4 after cache refresh.");
  }

  private static void HighHammingThresholdEmitsWarningOnceAndDefaultEmitsNone()
  {
    var sceneA = CopyStageTestLibrary.Scene(512, 384, seed: 81);
    var sceneB = CopyStageTestLibrary.Scene(512, 384, seed: 82);

    // Threshold 6: emits the warning once across a multi-item lane run (DetectDuplicates and JoinNearDuplicates).
    using (var library = new CopyStageTestLibrary())
    {
      SetThreshold(library, IntentSettings.PerceptualHammingThreshold, 6);
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", sceneA);
      library.SetTier("b", sceneB);

      var dupResults = library.Run(library.DuplicatesStage(), a, b);
      var dupWarnings = dupResults.SelectMany(r => r.Result.Warnings ?? Array.Empty<StageExecutionWarning>()).ToArray();
      Require(
          dupWarnings.Length == 1
              && dupWarnings[0].WarningType == CopyThresholds.HighHammingThresholdWarning
              && dupWarnings[0].Message == "Hamming threshold 6 likely produces false positives",
          $"DetectDuplicates at threshold 6 must emit one warning; got [{string.Join(", ", dupWarnings.Select(w => $"{w.WarningType}:{w.Message}"))}].");

      var nearResults = library.Run(library.NearStage(), a, b);
      var nearWarnings = nearResults.SelectMany(r => r.Result.Warnings ?? Array.Empty<StageExecutionWarning>()).ToArray();
      Require(
          nearWarnings.Length == 1
              && nearWarnings[0].WarningType == CopyThresholds.HighHammingThresholdWarning
              && nearWarnings[0].Message == "Hamming threshold 6 likely produces false positives",
          $"JoinNearDuplicates at threshold 6 must emit one warning; got [{string.Join(", ", nearWarnings.Select(w => $"{w.WarningType}:{w.Message}"))}].");
    }

    // Threshold 4 (default): zero warnings.
    using (var library = new CopyStageTestLibrary())
    {
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", sceneA);
      library.SetTier("b", sceneB);

      var dupWarnings = library.Run(library.DuplicatesStage(), a, b).SelectMany(r => r.Result.Warnings ?? Array.Empty<StageExecutionWarning>()).ToArray();
      var nearWarnings = library.Run(library.NearStage(), a, b).SelectMany(r => r.Result.Warnings ?? Array.Empty<StageExecutionWarning>()).ToArray();
      Require(dupWarnings.Length == 0 && nearWarnings.Length == 0, "Threshold 4 must emit no high-threshold warning.");
    }
  }

  private static void AnyDayLookAlikeCosineThresholdControlsDifferentDayCandidates()
  {
    var scene = CopyStageTestLibrary.Scene(512, 384, seed: 91);

    // Default (0.95): two files on different days with look-alike cosine 0.96 are candidates and join.
    using (var library = new CopyStageTestLibrary())
    {
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-06-15T10:00:00"));
      library.SetTier("a", scene);
      library.SetTier("b", scene);
      SetDhash(library, "a", 0L);
      SetDhash(library, "b", -1L); // 64 bits apart so dHash index cannot find them.
      SeedSimilar(library, "minnex_item_a", "minnex_item_b", 0.96f);

      library.Run(library.DuplicatesStage(), a, b);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "Cosine 0.96 on different days joins under default anyDayLookAlikeCosine 0.95.");
      Require(library.Scalar<string>("SELECT source || '|' || outcome FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "look_alike|joined", "Pair was proposed via look_alike.");
    }

    // Raised to 0.97: cosine 0.96 on different days is not a candidate.
    using (var library = new CopyStageTestLibrary())
    {
      SetThreshold(library, IntentSettings.AnyDayLookAlikeCosine, 0.97);
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-06-15T10:00:00"));
      library.SetTier("a", scene);
      library.SetTier("b", scene);
      SetDhash(library, "a", 0L);
      SetDhash(library, "b", -1L);
      SeedSimilar(library, "minnex_item_a", "minnex_item_b", 0.96f);

      library.Run(library.DuplicatesStage(), a, b);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", "Cosine 0.96 on different days is not joined when anyDayLookAlikeCosine is 0.97.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions;") == 0, "Cosine 0.96 is not a candidate when anyDayLookAlikeCosine is 0.97.");
    }
  }

  private static void SameShotThresholdControlsPixelJoin()
  {
    var files = new[]
    {
      new CopyEvidence { FileCopyId = "a", Dhash = 0L },
      new CopyEvidence { FileCopyId = "b", Dhash = 0L },
    };
    var candidates = new[] { CopyCandidate.Create("a", "b", CopyCandidateSource.DhashIndex) };

    var defaultResult = CopyDetection.Run(files, candidates, (_, _) => 0.86);
    Require(defaultResult.Decisions.Single() is { Outcome: CopyPairOutcome.Joined, Signal: CopyPairSignal.Pixels }, "Score 0.86 joins under default sameShotThreshold 0.85.");
    Require(defaultResult.Groups.Count == 1, "Score 0.86 produces one joined group under default threshold.");

    var stricterResult = CopyDetection.Run(files, candidates, (_, _) => 0.86, sameShotThreshold: 0.90);
    Require(stricterResult.Decisions.Single() is { Outcome: CopyPairOutcome.Refused, Signal: CopyPairSignal.VetoedByPixels }, "Score 0.86 is refused when sameShotThreshold is 0.90.");
    Require(stricterResult.Groups.Count == 0, "Score 0.86 produces no group when sameShotThreshold is 0.90.");

    // End-to-end stage check with real pixel pictures whose SameShotScore lies between 0.85 and 0.99.
    var original = CopyStageTestLibrary.Scene(512, 384, seed: 103);
    using var slightlyChanged = original.Gaussblur(2.0);
    using (var library = new CopyStageTestLibrary())
    {
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", original);
      library.SetTier("b", slightlyChanged);
      SetDhash(library, "a", 0x1111L);
      SetDhash(library, "b", 0x1111L);

      library.Run(library.DuplicatesStage(), a, b);
      var score = library.Scalar<double>("SELECT score FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';");
      Require(score >= 0.85 && score < 0.99, $"Expected real SameShotScore between 0.85 and 0.99; got {score}.");
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "Real pair joins at default sameShotThreshold 0.85.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      SetThreshold(library, IntentSettings.SameShotThreshold, 0.99);
      var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
      var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
      library.SetTier("a", original);
      library.SetTier("b", slightlyChanged);
      SetDhash(library, "a", 0x1111L);
      SetDhash(library, "b", 0x1111L);

      library.Run(library.DuplicatesStage(), a, b);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", "Real pair is refused when sameShotThreshold is 0.99.");
      Require(library.Scalar<string>("SELECT outcome || '|' || signal FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "refused|vetoed_by_pixels", "Stricter sameShotThreshold records a pixel veto.");
    }
  }

  private static void ExistingJoinedPhotoSurvivesStricterThresholdSweep()
  {
    const long baseHash = 0x5555_5555_5555_5555L;
    const long fourBitsAway = baseHash ^ 0x0FL;
    var scene = CopyStageTestLibrary.Scene(512, 384, seed: 115);

    using var library = new CopyStageTestLibrary();
    var a = library.AddFile("a", "Photos/a.jpg", CaptureOn("2020-01-01T10:00:00"));
    var b = library.AddFile("b", "Photos/b.jpg", CaptureOn("2020-02-01T10:00:00"));
    library.SetTier("a", scene);
    library.SetTier("b", scene);
    SetDhash(library, "a", baseHash);
    SetDhash(library, "b", fourBitsAway);

    library.Run(library.DuplicatesStage(), a, b);
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "Initial sweep joins a and b.");

    // Make thresholds maximally strict and sweep again with a new file.
    SetThreshold(library, IntentSettings.PerceptualHammingThreshold, 0);
    SetThreshold(library, IntentSettings.SameShotThreshold, 0.99);
    var c = library.AddFile("c", "Photos/c.jpg", CaptureOn("2020-03-01T10:00:00"));
    library.SetTier("c", scene);
    SetDhash(library, "c", baseHash ^ 0x03L); // 2 bits away from a -> rejected at threshold 0.

    library.Run(library.DuplicatesStage(), a, b, c);
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_a';") == "minnex_item_a", "file_copy_a stays in minnex_item_a.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "file_copy_b stays joined to minnex_item_a after stricter thresholds.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_c", "New file c is governed by the stricter threshold and stays separate.");
  }

  private static FileCopyCapture CaptureOn(string localTime) =>
      CopyStageTestLibrary.Capture(time: localTime, width: 512, height: 384, origin: CaptureOrigins.Camera);

  private static void SetThreshold(CopyStageTestLibrary library, string key, object value) =>
      library.Command("settings.set", new { key, value });

  private static void SetDhash(CopyStageTestLibrary library, string key, long dhash) =>
      library.Execute(
          "UPDATE perceptual_hashes SET dhash = $dhash WHERE revision_id = $revisionId;",
          ("$dhash", dhash),
          ("$revisionId", $"{FileCopyRevisions.IdPrefix}{key}"));

  private static void SeedSimilar(CopyStageTestLibrary library, string itemA, string itemB, float cosine)
  {
    var ordinalA = library.Scalar<long>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", itemA));
    var ordinalB = library.Scalar<long>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", itemB));
    library.Execute(
        """
        INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, near_duplicate_group, found_at)
        VALUES ($id, 'test-model', 'rev', $neighbors, NULL, '2026-09-29T10:00:00Z');
        """,
        ("$id", itemA),
        ("$neighbors", SimilarItemsStore.Encode(new[] { (ordinalB, cosine) })));
    library.Execute(
        """
        INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, near_duplicate_group, found_at)
        VALUES ($id, 'test-model', 'rev', $neighbors, NULL, '2026-09-29T10:00:00Z');
        """,
        ("$id", itemB),
        ("$neighbors", SimilarItemsStore.Encode(new[] { (ordinalA, cosine) })));
  }

  private static long NextInt64(Random rng)
  {
    Span<byte> bytes = stackalloc byte[8];
    rng.NextBytes(bytes);
    return BitConverter.ToInt64(bytes);
  }

  private static long FlipBits(long value, int count, Random rng)
  {
    var chosen = new HashSet<int>();
    while (chosen.Count < count)
    {
      chosen.Add(rng.Next(64));
    }

    var result = (ulong)value;
    foreach (var bit in chosen)
    {
      result ^= 1UL << bit;
    }

    return unchecked((long)result);
  }

  private static void RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
