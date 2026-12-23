/// <summary>
/// Deterministic shard parsing and exact-once partition invariants for <see cref="TestGroups"/>.
/// </summary>
internal static class TestGroupsTests
{
  public static void Run()
  {
    ParsesValidShardsAndRejectsMalformedValues();
    PartitionsGroupsExactlyOnceAcrossShards();
    Console.WriteLine("  TestGroups sharding: shard parser and exact-once serpentine partition verified.");
  }

  private static void ParsesValidShardsAndRejectsMalformedValues()
  {
    Require(TestGroups.ParseShard(null) is null, "Null shard spec should mean unsharded.");
    Require(TestGroups.ParseShard("   ") is null, "Whitespace shard spec should mean unsharded.");
    Require(TestGroups.ParseShard("0/1") == (0, 1), "0/1 should parse cleanly.");
    Require(TestGroups.ParseShard("2/6") == (2, 6), "2/6 should parse cleanly.");

    foreach (var bad in new[] { "0/0", "6/6", "7/6", "-1/6", "0/-2", "0", "0/2/3", "a/b", "1/" })
    {
      var threw = false;
      try
      {
        _ = TestGroups.ParseShard(bad);
      }
      catch (ArgumentException)
      {
        threw = true;
      }

      Require(threw, $"Malformed shard spec '{bad}' must fail with ArgumentException.");
    }
  }

  private static void PartitionsGroupsExactlyOnceAcrossShards()
  {
    var sampleGroups = new[]
    {
      "StoryStageTests",
      "HiddenSummaryTests",
      "LibraryMoveTests",
      "RawPairImportTests",
      "ExportJobTests",
      "AiTests",
      "LibraryIdentityTests",
      "ExportPreviewTests",
      "SidecarProcess",
      "AlphaUnitTests",
      "BetaUnitTests",
      "GammaUnitTests",
      "DeltaUnitTests",
      "BrandNewFutureTests",
    };

    foreach (var shardCount in new[] { 1, 2, 4, 6 })
    {
      var seenPerGroup = sampleGroups.ToDictionary(name => name, _ => 0, StringComparer.Ordinal);
      var heavyShards = new Dictionary<string, int>(StringComparer.Ordinal);

      for (var shard = 0; shard < shardCount; shard++)
      {
        var nextOther = 0;
        foreach (var group in sampleGroups)
        {
          var assigned = TestGroups.AssignShard(group, shardCount, ref nextOther);
          Require(assigned >= 0 && assigned < shardCount, $"Shard {assigned} out of bounds for count {shardCount}.");
          if (assigned == shard)
          {
            seenPerGroup[group]++;
            heavyShards[group] = shard;
          }
        }
      }

      foreach (var (group, count) in seenPerGroup)
      {
        Require(count == 1, $"Group '{group}' must run in exactly one shard for shardCount={shardCount}; got {count}.");
      }

      if (shardCount == 6)
      {
        // First 6 heavy groups must land on 6 distinct shards; 7th serpentine-wraps onto shard 5 (not shard 0).
        var firstSix = sampleGroups.Take(6).Select(name => heavyShards[name]).Distinct().Count();
        Require(firstSix == 6, $"First 6 heavy groups should spread across 6 distinct shards; got {firstSix}.");
        Require(heavyShards["LibraryIdentityTests"] == 5, $"7th heavy group should serpentine-wrap to shard 5; got {heavyShards["LibraryIdentityTests"]}.");
      }
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
