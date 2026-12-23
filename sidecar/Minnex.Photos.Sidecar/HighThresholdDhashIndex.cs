using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// An in-memory <c>(t + 1)</c>-segment <see cref="DhashIndex"/> over active library dHashes for Hamming thresholds
/// above the stored five-segment index (<see cref="CopyCandidates.IndexDhashDistance"/>), together with its
/// single-threaded scratch buffers and snapshot generation so one lane can reuse it across files and batches.
/// </summary>
internal sealed class HighThresholdDhashIndex
{
  private readonly IReadOnlyList<(string FileCopyId, long Dhash)> entries;
  private readonly Dictionary<string, int> positionOf;
  private readonly DhashIndex? index;
  private readonly int[] seen;
  private readonly int[] slot;
  private int stamp;

  private HighThresholdDhashIndex(
      IReadOnlyList<(string FileCopyId, long Dhash)> entries,
      int maxDistance,
      DhashSegmentGeneration generation)
  {
    this.entries = entries;
    MaxDistance = maxDistance;
    Generation = generation;
    positionOf = new Dictionary<string, int>(entries.Count, StringComparer.Ordinal);
    if (entries.Count == 0)
    {
      seen = Array.Empty<int>();
      slot = Array.Empty<int>();
      return;
    }

    var hashes = new long[entries.Count];
    for (var i = 0; i < entries.Count; i++)
    {
      hashes[i] = entries[i].Dhash;
      positionOf[entries[i].FileCopyId] = i;
    }

    index = new DhashIndex(hashes, int.MaxValue, maxDistance + 1);
    seen = new int[entries.Count];
    slot = new int[entries.Count];
  }

  public int MaxDistance { get; }

  public DhashSegmentGeneration Generation { get; }

  public int EntryCount => entries.Count;

  public static HighThresholdDhashIndex Build(SqliteConnection connection, int maxDistance)
  {
    ArgumentNullException.ThrowIfNull(connection);
    if (maxDistance < 0 || maxDistance > 63)
    {
      throw new ArgumentOutOfRangeException(nameof(maxDistance), maxDistance, "Maximum Hamming distance must be between 0 and 63.");
    }

    var generation = DhashSegmentStore.Generation(connection);
    var entries = DhashSegmentStore.All(connection);
    return new HighThresholdDhashIndex(entries, maxDistance, generation);
  }

  public bool MatchesGeneration(DhashSegmentGeneration current) =>
      current.Filled && Generation.Filled && Generation == current;

  public bool ContainsCurrent(string fileCopyId, long dhash) =>
      positionOf.TryGetValue(fileCopyId, out var position) && entries[position].Dhash == dhash;

  public IReadOnlyList<(string First, string Second)> FindPairs(
      IReadOnlyList<SweepFile> withHash,
      IReadOnlyDictionary<string, IReadOnlyList<long>> turned,
      CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(withHash);
    ArgumentNullException.ThrowIfNull(turned);
    if (index is null || withHash.Count == 0)
    {
      return Array.Empty<(string, string)>();
    }

    var pairs = new List<(string First, string Second)>();
    foreach (var file in withHash)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (stamp == int.MaxValue)
      {
        Array.Clear(seen);
        stamp = 0;
      }

      if (file.Dhash is not { } dhash)
      {
        continue;
      }

      var self = positionOf.TryGetValue(file.FileCopyId, out var pos) ? pos : -1;
      var queries = (turned.GetValueOrDefault(file.FileCopyId) ?? Array.Empty<long>()).Prepend(dhash).ToArray();
      var near = index.Near(queries, self, MaxDistance, CopyCandidates.IndexNeighbors, seen, ++stamp, slot);
      foreach (var (other, _) in near)
      {
        pairs.Add((file.FileCopyId, entries[other].FileCopyId));
      }
    }

    return pairs;
  }
}

/// <summary>
/// Single-lane cache for <see cref="HighThresholdDhashIndex"/>: builds once per batch or across consecutive batches
/// while the stored segment index generation is unchanged, and rebuilds when hashes change or a queried file is missing.
/// </summary>
internal sealed class HighThresholdDhashCache
{
  private readonly Action? onBuild;
  private HighThresholdDhashIndex? current;
  private bool checkedThisBatch;

  public HighThresholdDhashCache(Action? onBuild = null)
  {
    this.onBuild = onBuild;
  }

  /// <summary>Number of times this cache built an in-memory index from the library.</summary>
  public int BuildCount { get; private set; }

  public void BeginBatch() => checkedThisBatch = false;

  public HighThresholdDhashIndex Get(SqliteConnection connection, int maxDistance, IReadOnlyList<SweepFile> withHash)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(withHash);
    if (current is not null && current.MaxDistance == maxDistance)
    {
      if (!checkedThisBatch)
      {
        checkedThisBatch = true;
        var generation = DhashSegmentStore.Generation(connection);
        if (!current.MatchesGeneration(generation))
        {
          return Rebuild(connection, maxDistance);
        }
      }

      var allPresent = true;
      foreach (var file in withHash)
      {
        if (file.Dhash is { } dhash && !current.ContainsCurrent(file.FileCopyId, dhash))
        {
          allPresent = false;
          break;
        }
      }

      if (allPresent)
      {
        return current;
      }
    }

    checkedThisBatch = true;
    return Rebuild(connection, maxDistance);
  }

  public void Clear()
  {
    current = null;
    checkedThisBatch = false;
  }

  private HighThresholdDhashIndex Rebuild(SqliteConnection connection, int maxDistance)
  {
    current = HighThresholdDhashIndex.Build(connection, maxDistance);
    BuildCount++;
    onBuild?.Invoke();
    return current;
  }
}
