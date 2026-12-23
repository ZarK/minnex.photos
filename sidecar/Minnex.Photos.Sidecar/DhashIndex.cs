using System.Numerics;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Finds dHashes within a configured Hamming distance of a query. Each 64-bit dHash is cut into
/// <c>segmentCount</c> segments as evenly as possible, wider segments first (five segments gives
/// 13, 13, 13, 13 and 12 bits): by the pigeonhole principle, two hashes at most <c>t</c> bits
/// apart share at least one of <c>t + 1</c> segments exactly. Narrow segments (at most 16 bits)
/// use a counting sort; wider segments (up to 64 bits, e.g. <c>t = 0</c>) use a hash map so
/// bucket arrays never overflow.
/// </summary>
internal sealed class DhashIndex
{
  private const int MaxCountingSortBits = 16;
  private readonly (int Shift, int Bits, ulong Mask)[] segments;
  private readonly long[] hashes;
  private readonly int[]?[] order;
  private readonly int[]?[] runStart;
  private readonly Dictionary<ulong, List<int>>?[] wideBuckets;
  private readonly int bucketLimit;

  /// <param name="hashes">The indexed dHashes; results name them by position.</param>
  /// <param name="bucketLimit">A run longer than this is a segment value too common to say anything and is skipped.</param>
  /// <param name="segmentCount">Number of bit segments to split each 64-bit dHash into (1 to 64; default 5).</param>
  public DhashIndex(long[] hashes, int bucketLimit, int segmentCount = 5)
  {
    ArgumentNullException.ThrowIfNull(hashes);
    if (segmentCount < 1 || segmentCount > 64)
    {
      throw new ArgumentOutOfRangeException(nameof(segmentCount), segmentCount, "Segment count must be between 1 and 64.");
    }

    this.hashes = hashes;
    this.bucketLimit = bucketLimit;
    segments = BuildSegments(segmentCount);
    order = new int[]?[segments.Length];
    runStart = new int[]?[segments.Length];
    wideBuckets = new Dictionary<ulong, List<int>>?[segments.Length];

    for (var segment = 0; segment < segments.Length; segment++)
    {
      var bits = segments[segment].Bits;
      if (bits <= MaxCountingSortBits)
      {
        // A counting sort by segment value: runStart[value] .. runStart[value + 1] - 1 are the positions with that value.
        var values = 1 << bits;
        var starts = new int[values + 1];
        foreach (var hash in hashes)
        {
          starts[(int)Value(hash, segment) + 1]++;
        }

        for (var value = 0; value < values; value++)
        {
          starts[value + 1] += starts[value];
        }

        var sorted = new int[hashes.Length];
        var next = (int[])starts.Clone();
        for (var position = 0; position < hashes.Length; position++)
        {
          sorted[next[(int)Value(hashes[position], segment)]++] = position;
        }

        order[segment] = sorted;
        runStart[segment] = starts;
      }
      else
      {
        var buckets = new Dictionary<ulong, List<int>>();
        for (var position = 0; position < hashes.Length; position++)
        {
          var key = Value(hashes[position], segment);
          if (!buckets.TryGetValue(key, out var list))
          {
            list = new List<int>();
            buckets[key] = list;
          }

          list.Add(position);
        }

        wideBuckets[segment] = buckets;
      }
    }
  }

  /// <summary>
  /// The positions of the hashes within <paramref name="maximumDistance"/> bits of any of <paramref name="queries"/>,
  /// nearest first (then by position), at most <paramref name="limit"/>, leaving out <paramref name="self"/>.
  /// <paramref name="seen"/> and optional <paramref name="slot"/> are scratch arrays of at least the index's size,
  /// owned by the calling thread; <paramref name="stamp"/> is a number no earlier call on <paramref name="seen"/> used.
  /// </summary>
  public List<(int Position, int Distance)> Near(
      ReadOnlySpan<long> queries,
      int self,
      int maximumDistance,
      int limit,
      int[] seen,
      int stamp,
      int[]? slot = null)
  {
    ArgumentNullException.ThrowIfNull(seen);
    ArgumentOutOfRangeException.ThrowIfNegative(limit);
    if (seen.Length < hashes.Length)
    {
      throw new ArgumentException($"Scratch array '{nameof(seen)}' length ({seen.Length}) must be at least the index size ({hashes.Length}).", nameof(seen));
    }

    if (slot is not null && slot.Length < hashes.Length)
    {
      throw new ArgumentException($"Scratch array '{nameof(slot)}' length ({slot.Length}) must be at least the index size ({hashes.Length}).", nameof(slot));
    }

    var found = new List<(int Position, int Distance)>();
    var positions = slot is null ? new Dictionary<int, int>() : null;
    foreach (var query in queries)
    {
      for (var segment = 0; segment < segments.Length; segment++)
      {
        var key = Value(query, segment);
        if (order[segment] is { } sorted && runStart[segment] is { } starts)
        {
          var value = (int)key;
          var start = starts[value];
          var end = starts[value + 1];
          if (end - start > bucketLimit)
          {
            continue;
          }

          for (var index = start; index < end; index++)
          {
            Consider(query, sorted[index], self, maximumDistance, seen, slot, positions, stamp, found);
          }
        }
        else if (wideBuckets[segment] is { } buckets && buckets.TryGetValue(key, out var list))
        {
          if (list.Count > bucketLimit)
          {
            continue;
          }

          foreach (var position in list)
          {
            Consider(query, position, self, maximumDistance, seen, slot, positions, stamp, found);
          }
        }
      }
    }

    if (found.Count > 1)
    {
      found.Sort((left, right) => left.Distance != right.Distance ? left.Distance.CompareTo(right.Distance) : left.Position.CompareTo(right.Position));
    }

    if (found.Count > limit)
    {
      found.RemoveRange(limit, found.Count - limit);
    }

    return found;
  }

  private void Consider(
      long query,
      int position,
      int self,
      int maximumDistance,
      int[] seen,
      int[]? slot,
      Dictionary<int, int>? positions,
      int stamp,
      List<(int Position, int Distance)> found)
  {
    if (position == self)
    {
      return;
    }

    var distance = BitOperations.PopCount((ulong)(query ^ hashes[position]));
    if (distance > maximumDistance)
    {
      return;
    }

    if (seen[position] != stamp)
    {
      seen[position] = stamp;
      if (slot is not null)
      {
        slot[position] = found.Count;
      }
      else
      {
        positions![position] = found.Count;
      }

      found.Add((position, distance));
    }
    else
    {
      var known = slot is not null ? slot[position] : positions![position];
      if (distance < found[known].Distance)
      {
        found[known] = (position, distance);
      }
    }
  }

  private static (int Shift, int Bits, ulong Mask)[] BuildSegments(int segmentCount)
  {
    var result = new (int Shift, int Bits, ulong Mask)[segmentCount];
    var baseBits = 64 / segmentCount;
    var wider = 64 % segmentCount;
    var shift = 64;
    for (var i = 0; i < segmentCount; i++)
    {
      var bits = baseBits + (i < wider ? 1 : 0);
      shift -= bits;
      var mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
      result[i] = (shift, bits, mask);
    }

    return result;
  }

  private ulong Value(long hash, int segment)
  {
    var (shift, _, mask) = segments[segment];
    return ((ulong)hash >> shift) & mask;
  }
}
