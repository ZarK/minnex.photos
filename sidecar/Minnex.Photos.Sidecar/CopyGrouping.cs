namespace Minnex.Photos.Sidecar;

/// <summary>
/// A candidate pair with the veto that refused it before the pixel test, and its same-shot score when it has one: from
/// this sweep's pixel test, or stored with an earlier refusal of the pair.
/// </summary>
public readonly record struct ScoredCopyPair(CopyCandidate Candidate, CopyPairSignal? Veto, double? Score);

/// <summary>
/// A pair refused before this sweep: a compared refusal a sweep stored at the revisions both files have now, with
/// its same-shot score when it was scored, or the user's "not the same photo".
/// </summary>
public readonly record struct RefusedCopyPair(string First, string Second, CopyPairSignal Signal, double? Score = null);

/// <summary>
/// Joins file copies into minnex items with union-find. Files with the same bytes join first, whatever else is said.
/// Then candidate pairs join in descending same-shot score, so a doubtful pair meets groups that stronger pairs
/// have settled; pairs without a score come last and the pixel veto refuses them. Two groups join only when no
/// compared pair across them was refused (complete link).
/// Groups only grow, so an existing minnex item is never split, and the user's "not the same photo" blocks every
/// join across its pair, same bytes included. Equal scores join in the order of the lower file copy id, then the
/// higher, so a sweep over the same state gives the same groups.
/// </summary>
public sealed class CopyGrouping
{
  private readonly Dictionary<string, int> nodes = new(StringComparer.Ordinal);
  private readonly List<CopyEvidence> files = new();
  private readonly List<int> parent = new();
  private readonly Dictionary<int, List<int>> members = new();
  private readonly Dictionary<int, List<int>> refusedWith = new();
  private readonly HashSet<(int, int)> userSplits = new();

  public CopyGrouping(IEnumerable<CopyEvidence> evidence)
  {
    ArgumentNullException.ThrowIfNull(evidence);
    foreach (var file in evidence)
    {
      if (nodes.ContainsKey(file.FileCopyId))
      {
        throw new ArgumentException($"File copy {file.FileCopyId} is listed twice.", nameof(evidence));
      }

      var node = files.Count;
      nodes[file.FileCopyId] = node;
      files.Add(file);
      parent.Add(node);
      members[node] = new List<int> { node };
    }
  }

  /// <summary>File copies that already are one minnex item. They join without checks; sweeps never split them.</summary>
  public void AddExistingItem(IEnumerable<string> fileCopyIds)
  {
    ArgumentNullException.ThrowIfNull(fileCopyIds);
    var ids = fileCopyIds.Select(Node).ToArray();
    for (var index = 1; index < ids.Length; index++)
    {
      Union(Find(ids[0]), Find(ids[index]));
    }
  }

  /// <summary>
  /// A pair refused earlier (a stored decision) or split by the user. A refusal of the pair itself blocks every
  /// join across it; a group refusal (<see cref="CopyPairSignal.VetoedByGroup"/>) blocks nothing by itself.
  /// </summary>
  public void AddRefusedPair(string first, string second, CopyPairSignal signal)
  {
    var (a, b) = (Node(first), Node(second));
    if (signal == CopyPairSignal.UserSplit)
    {
      userSplits.Add(Key(a, b));
    }

    if (Blocks(signal))
    {
      Refuse(a, b);
    }
  }

  /// <summary>Joins the file copies and returns the decision of every same-bytes pair and every given pair.</summary>
  public IReadOnlyList<CopyPairDecision> Join(IEnumerable<ScoredCopyPair> pairs, double sameShotThreshold = SameShotScore.Threshold)
  {
    ArgumentNullException.ThrowIfNull(pairs);
    var decisions = new List<CopyPairDecision>();

    // The same bytes: one photo whatever else is said; only the user's "not the same photo" keeps them apart.
    var sameBytesDecided = new HashSet<(int, int)>();
    foreach (var sameBytes in files.Where(file => !string.IsNullOrEmpty(file.ContentHash)).GroupBy(file => file.ContentHash, StringComparer.Ordinal))
    {
      var group = sameBytes.OrderBy(file => file.FileCopyId, StringComparer.Ordinal).ToArray();
      for (var index = 1; index < group.Length; index++)
      {
        var (a, b) = (nodes[group[0].FileCopyId], nodes[group[index].FileCopyId]);
        var split = SplitAcross(Find(a), Find(b));
        if (!split)
        {
          Union(Find(a), Find(b));
        }

        sameBytesDecided.Add(Key(a, b));
        decisions.Add(new CopyPairDecision(
                group[0].FileCopyId,
                group[index].FileCopyId,
                null,
                null,
                split ? CopyPairOutcome.Refused : CopyPairOutcome.Joined,
                split ? CopyPairSignal.UserSplit : CopyPairSignal.SameBytes,
                Compared: false));
      }
    }

    // Every refusal of a pair itself is known before any join, so a later, weaker pair cannot slip past it.
    var passing = new List<ScoredCopyPair>();
    foreach (var pair in pairs)
    {
      var (a, b) = (Node(pair.Candidate.First), Node(pair.Candidate.Second));
      if (SameBytes(a, b))
      {
        // Decided by the same bytes above, never by a veto or the pixels: one decision per pair.
        if (sameBytesDecided.Add(Key(a, b)))
        {
          var joined = Find(a) == Find(b);
          decisions.Add(new CopyPairDecision(
                  pair.Candidate.First,
                  pair.Candidate.Second,
                  pair.Candidate.Source,
                  null,
                  joined ? CopyPairOutcome.Joined : CopyPairOutcome.Refused,
                  joined ? CopyPairSignal.SameBytes : CopyPairSignal.UserSplit,
                  Compared: false));
        }

        continue;
      }

      var signal = userSplits.Contains(Key(a, b))
              ? CopyPairSignal.UserSplit
              : pair.Veto ?? (pair.Score is null || pair.Score < sameShotThreshold ? CopyPairSignal.VetoedByPixels : null);
      if (signal is { } refused)
      {
        Refuse(a, b);
        decisions.Add(new CopyPairDecision(pair.Candidate.First, pair.Candidate.Second, pair.Candidate.Source, pair.Score, CopyPairOutcome.Refused, refused, Compared: true));
      }
      else
      {
        passing.Add(pair);
      }
    }

    foreach (var pair in passing
            .OrderByDescending(pair => pair.Score!.Value)
            .ThenBy(pair => pair.Candidate.First, StringComparer.Ordinal)
            .ThenBy(pair => pair.Candidate.Second, StringComparer.Ordinal))
    {
      var (x, y) = (Find(Node(pair.Candidate.First)), Find(Node(pair.Candidate.Second)));
      CopyPairSignal signal;
      if (x == y)
      {
        signal = CopyPairSignal.Pixels;
      }
      else if (RefusedAcross(x, y))
      {
        signal = CopyPairSignal.VetoedByGroup;
      }
      else
      {
        Union(x, y);
        signal = CopyPairSignal.Pixels;
      }

      decisions.Add(new CopyPairDecision(
              pair.Candidate.First,
              pair.Candidate.Second,
              pair.Candidate.Source,
              pair.Score,
              signal == CopyPairSignal.Pixels ? CopyPairOutcome.Joined : CopyPairOutcome.Refused,
              signal,
              Compared: true));
    }

    return decisions;
  }

  /// <summary>The groups of two or more file copies, each ordered by file copy id, ordered by their first id.</summary>
  public IReadOnlyList<IReadOnlyList<string>> Groups() =>
          members
                  .Where(group => group.Value.Count > 1)
                  .Select(group => (IReadOnlyList<string>)group.Value.Select(node => files[node].FileCopyId).OrderBy(id => id, StringComparer.Ordinal).ToArray())
                  .OrderBy(group => group[0], StringComparer.Ordinal)
                  .ToArray();

  /// <summary>Whether two file copies are in one group now.</summary>
  public bool AreJoined(string first, string second) => Find(Node(first)) == Find(Node(second));

  private static bool Blocks(CopyPairSignal signal) =>
          signal is CopyPairSignal.VetoedByPixels or CopyPairSignal.VetoedByFaces or CopyPairSignal.UserSplit;

  private static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);

  /// <summary>Whether two file copies hold the same bytes (equal complete content hashes).</summary>
  internal static bool SameBytes(CopyEvidence first, CopyEvidence second) =>
          !string.IsNullOrEmpty(first.ContentHash) && string.Equals(first.ContentHash, second.ContentHash, StringComparison.Ordinal);

  private bool SameBytes(int a, int b) => SameBytes(files[a], files[b]);

  private int Node(string fileCopyId) =>
          nodes.TryGetValue(fileCopyId, out var node)
                  ? node
                  : throw new ArgumentException($"File copy {fileCopyId} has no evidence in this grouping.", nameof(fileCopyId));

  private void Refuse(int a, int b)
  {
    (refusedWith.TryGetValue(a, out var left) ? left : refusedWith[a] = new List<int>()).Add(b);
    (refusedWith.TryGetValue(b, out var right) ? right : refusedWith[b] = new List<int>()).Add(a);
  }

  /// <summary>Whether a file of one group was refused with a file of the other.</summary>
  private bool RefusedAcross(int x, int y)
  {
    var (small, other) = members[x].Count <= members[y].Count ? (x, y) : (y, x);
    foreach (var node in members[small])
    {
      if (refusedWith.TryGetValue(node, out var partners) && partners.Any(partner => Find(partner) == other))
      {
        return true;
      }
    }

    return false;
  }

  private bool SplitAcross(int x, int y)
  {
    if (x == y || userSplits.Count == 0)
    {
      return false;
    }

    foreach (var a in members[x])
    {
      foreach (var b in members[y])
      {
        if (userSplits.Contains(Key(a, b)))
        {
          return true;
        }
      }
    }

    return false;
  }

  private int Find(int node)
  {
    while (parent[node] != node)
    {
      parent[node] = parent[parent[node]];
      node = parent[node];
    }

    return node;
  }

  private void Union(int x, int y)
  {
    if (x == y)
    {
      return;
    }

    var (root, child) = members[x].Count >= members[y].Count ? (x, y) : (y, x);
    parent[child] = root;
    members[root].AddRange(members[child]);
    members.Remove(child);
  }
}

/// <summary>What one copy sweep decided: every pair's decision and the groups of file copies that are one photo.</summary>
public sealed record CopyDetectionResult(IReadOnlyList<CopyPairDecision> Decisions, IReadOnlyList<IReadOnlyList<string>> Groups);

/// <summary>
/// One copy sweep over plain inputs: the media-content face veto, the pixel test for the pairs no veto refused (in
/// parallel, through <c>sameShotScore</c>, which reads the pictures), and the grouping.
/// </summary>
public static class CopyDetection
{
  public static CopyDetectionResult Run(
          IReadOnlyCollection<CopyEvidence> files,
          IReadOnlyList<CopyCandidate> candidates,
          Func<string, string, double?> sameShotScore,
          IEnumerable<IReadOnlyCollection<string>>? existingItems = null,
          IEnumerable<RefusedCopyPair>? refusedPairs = null,
          int maxDegreeOfParallelism = -1,
          double sameShotThreshold = SameShotScore.Threshold)
  {
    ArgumentNullException.ThrowIfNull(sameShotScore);
    return Run(
            files,
            candidates,
            pairs =>
            {
              var scores = new double?[pairs.Count];
              Parallel.For(
                      0,
                      pairs.Count,
                      new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism },
                      index => scores[index] = sameShotScore(pairs[index].First, pairs[index].Second));
              return scores;
            },
            existingItems,
            refusedPairs,
            sameShotThreshold);
  }

  /// <summary>
  /// One copy sweep with the pixel test left to <paramref name="scorePairs"/>, which receives the pairs that neither
  /// the same bytes, a veto, a user split nor a stored score decided and returns their same-shot scores in order, so
  /// a sweep can run the test on the engine's CPU budget. Its decisions are those of the other overload. A candidate
  /// with a stored compared refusal (other than one through a group) keeps the same-shot score stored with it: a sweep
  /// never tests the pixels of a pair a second time. The vetoes are cheap and are asked again.
  /// </summary>
  public static CopyDetectionResult Run(
          IReadOnlyCollection<CopyEvidence> files,
          IReadOnlyList<CopyCandidate> candidates,
          Func<IReadOnlyList<CopyCandidate>, IReadOnlyList<double?>> scorePairs,
          IEnumerable<IReadOnlyCollection<string>>? existingItems = null,
          IEnumerable<RefusedCopyPair>? refusedPairs = null,
          double sameShotThreshold = SameShotScore.Threshold)
  {
    ArgumentNullException.ThrowIfNull(files);
    ArgumentNullException.ThrowIfNull(candidates);
    ArgumentNullException.ThrowIfNull(scorePairs);
    var grouping = new CopyGrouping(files);
    foreach (var item in existingItems ?? Array.Empty<IReadOnlyCollection<string>>())
    {
      grouping.AddExistingItem(item);
    }

    var byId = files.ToDictionary(file => file.FileCopyId, StringComparer.Ordinal);
    var splits = new HashSet<(string, string)>();
    var stored = new Dictionary<(string, string), RefusedCopyPair>();
    foreach (var refusal in refusedPairs ?? Array.Empty<RefusedCopyPair>())
    {
      var key = string.CompareOrdinal(refusal.First, refusal.Second) <= 0 ? (refusal.First, refusal.Second) : (refusal.Second, refusal.First);
      if (refusal.Signal is CopyPairSignal.VetoedByPixels or CopyPairSignal.VetoedByFaces)
      {
        stored[key] = refusal;
      }

      grouping.AddRefusedPair(refusal.First, refusal.Second, refusal.Signal);
      if (refusal.Signal == CopyPairSignal.UserSplit)
      {
        splits.Add(key);
      }
    }

    var scored = new ScoredCopyPair[candidates.Count];
    var toScore = new List<int>();
    for (var index = 0; index < candidates.Count; index++)
    {
      var candidate = candidates[index];
      var (first, second) = (byId[candidate.First], byId[candidate.Second]);
      if (CopyGrouping.SameBytes(first, second))
      {
        // The same bytes decide the pair; neither a veto nor the pixels are asked.
        scored[index] = new ScoredCopyPair(candidate, null, null);
        continue;
      }

      var key = (candidate.First, candidate.Second);
      var storedScore = stored.TryGetValue(key, out var refusal) ? refusal.Score : null;
      var veto = CopyVetoes.Check(first, second);
      if (veto is not null || splits.Contains(key))
      {
        // A pair the user split is never joined, so it is never scored either.
        scored[index] = new ScoredCopyPair(candidate, veto, storedScore);
        continue;
      }

      if (storedScore is not null)
      {
        // Scored before at the same revisions by the same pixel test: the score stands without reading the pixels again.
        scored[index] = new ScoredCopyPair(candidate, null, storedScore);
        continue;
      }

      toScore.Add(index);
    }

    var scores = scorePairs(toScore.Select(index => candidates[index]).ToArray());
    if (scores.Count != toScore.Count)
    {
      throw new InvalidOperationException($"The pixel test returned {scores.Count} scores for {toScore.Count} pairs.");
    }

    for (var position = 0; position < toScore.Count; position++)
    {
      scored[toScore[position]] = new ScoredCopyPair(candidates[toScore[position]], null, scores[position]);
    }

    var decisions = grouping.Join(scored, sameShotThreshold);
    return new CopyDetectionResult(decisions, grouping.Groups());
  }
}
