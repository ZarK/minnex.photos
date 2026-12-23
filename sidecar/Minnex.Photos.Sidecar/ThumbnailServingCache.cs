using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>One stored thumbnail tier belonging to a minnex item's shown revision.</summary>
public sealed record ThumbnailTierRoute(string SizeTier, string StoredFilePath, string Format, string? ContentSha256);

/// <summary>Cached thumbnail routing metadata for one active minnex item at a specific cache version.</summary>
public sealed record ThumbnailRouteEntry(
    int QuarterTurns,
    ThumbnailTierRoute? Small,
    ThumbnailTierRoute? Medium,
    ThumbnailTierRoute? Large)
{
  /// <summary>Selects the requested tier or its nearest fallback using the canonical tier order.</summary>
  public ThumbnailTierRoute? SelectTier(string sizeTier) => sizeTier switch
  {
    ThumbnailTiers.Small => Small ?? Medium ?? Large,
    ThumbnailTiers.Medium => Medium ?? Large ?? Small,
    ThumbnailTiers.Large => Large ?? Medium ?? Small,
    _ => throw new ArgumentOutOfRangeException(nameof(sizeTier), $"Unknown thumbnail size tier '{sizeTier}'."),
  };

  /// <summary>True when at least one thumbnail tier is present.</summary>
  public bool HasAnyTier => Small is not null || Medium is not null || Large is not null;

  public static ThumbnailRouteEntry FromTiers(int quarterTurns, IEnumerable<ThumbnailTierRoute> tiers)
  {
    ThumbnailTierRoute? small = null;
    ThumbnailTierRoute? medium = null;
    ThumbnailTierRoute? large = null;
    foreach (var tier in tiers)
    {
      switch (tier.SizeTier)
      {
        case ThumbnailTiers.Small:
          small = tier;
          break;
        case ThumbnailTiers.Medium:
          medium = tier;
          break;
        case ThumbnailTiers.Large:
          large = tier;
          break;
      }
    }

    return new ThumbnailRouteEntry(quarterTurns, small, medium, large);
  }
}

/// <summary>
/// Bounded in-memory LRU mapping canonical <c>(minnexItemId, cacheVersion)</c> to thumbnail tier paths, hashes,
/// and quarter turns. Tracks a monotonic invalidation generation so in-flight SQLite reads started before an
/// eviction or clear never resurrect stale or deleted routes.
/// </summary>
public sealed class ThumbnailServingCache
{
  public const int DefaultMaxRoutes = 32_768;

  private readonly int maxRoutes;
  private readonly object gate = new();
  private readonly Dictionary<RouteKey, LinkedListNode<(RouteKey Key, ThumbnailRouteEntry Entry)>> routes;
  // Stores a boxed RouteKey for the common 1-version-per-item case, promoting to HashSet<RouteKey> only on a 2nd version.
  private readonly Dictionary<string, object> keysByItem;
  private readonly LinkedList<(RouteKey Key, ThumbnailRouteEntry Entry)> order = new();
  private long generation;

  public ThumbnailServingCache(int maxRoutes = DefaultMaxRoutes)
  {
    if (maxRoutes <= 0)
    {
      throw new ArgumentOutOfRangeException(nameof(maxRoutes), "Cache capacity must be positive.");
    }

    this.maxRoutes = maxRoutes;
    var initial = Math.Min(maxRoutes, 1024);
    routes = new Dictionary<RouteKey, LinkedListNode<(RouteKey Key, ThumbnailRouteEntry Entry)>>(initial);
    keysByItem = new Dictionary<string, object>(initial, StringComparer.Ordinal);
  }

  public int Count
  {
    get
    {
      lock (gate)
      {
        return routes.Count;
      }
    }
  }

  /// <summary>Captures the current invalidation generation before starting a SQLite read.</summary>
  public long CaptureGeneration() => Volatile.Read(ref generation);

  public bool TryGet(string minnexItemId, string version, [NotNullWhen(true)] out ThumbnailRouteEntry? entry)
  {
    if (string.IsNullOrEmpty(minnexItemId) || string.IsNullOrEmpty(version))
    {
      entry = null;
      return false;
    }

    var key = new RouteKey(minnexItemId, version);
    lock (gate)
    {
      if (!routes.TryGetValue(key, out var node))
      {
        entry = null;
        return false;
      }

      if (!ReferenceEquals(order.First, node))
      {
        order.Remove(node);
        order.AddFirst(node);
      }

      entry = node.Value.Entry;
      return true;
    }
  }

  public void Set(string minnexItemId, string version, ThumbnailRouteEntry entry)
  {
    if (string.IsNullOrEmpty(minnexItemId) || string.IsNullOrEmpty(version) || entry is null || !entry.HasAnyTier)
    {
      return;
    }

    lock (gate)
    {
      SetLocked(new RouteKey(minnexItemId, version), entry);
    }
  }

  /// <summary>Inserts a route only if no invalidation occurred since <paramref name="capturedGeneration"/>.</summary>
  public bool SetIfUnchanged(string minnexItemId, string version, ThumbnailRouteEntry entry, long capturedGeneration)
  {
    if (string.IsNullOrEmpty(minnexItemId) || string.IsNullOrEmpty(version) || entry is null || !entry.HasAnyTier)
    {
      return false;
    }

    lock (gate)
    {
      if (generation != capturedGeneration)
      {
        return false;
      }

      SetLocked(new RouteKey(minnexItemId, version), entry);
      return true;
    }
  }

  /// <summary>
  /// Inserts a batch of routes under a single lock acquisition if no invalidation occurred since
  /// <paramref name="capturedGeneration"/>, skipping keys already present to minimize contention.
  /// </summary>
  public int SetBatchIfUnchanged(IReadOnlyList<(string MinnexItemId, string Version, ThumbnailRouteEntry Entry)> entries, long capturedGeneration)
  {
    if (entries is null || entries.Count == 0)
    {
      return 0;
    }

    var inserted = 0;
    lock (gate)
    {
      if (generation != capturedGeneration)
      {
        return 0;
      }

      foreach (var (minnexItemId, version, entry) in entries)
      {
        if (string.IsNullOrEmpty(minnexItemId) || string.IsNullOrEmpty(version) || entry is null || !entry.HasAnyTier)
        {
          continue;
        }

        var key = new RouteKey(minnexItemId, version);
        if (routes.ContainsKey(key))
        {
          continue;
        }

        SetLocked(key, entry);
        inserted++;
      }
    }

    return inserted;
  }

  public void Evict(string minnexItemId, string version)
  {
    if (string.IsNullOrEmpty(minnexItemId) || string.IsNullOrEmpty(version))
    {
      return;
    }

    var key = new RouteKey(minnexItemId, version);
    lock (gate)
    {
      if (routes.Remove(key, out var node))
      {
        order.Remove(node);
        UntrackItemKey(key);
      }
    }
  }

  /// <summary>Evicts every cached versioned route belonging to <paramref name="minnexItemId"/> and advances the invalidation epoch.</summary>
  public void EvictItem(string minnexItemId)
  {
    if (string.IsNullOrEmpty(minnexItemId))
    {
      return;
    }

    lock (gate)
    {
      Interlocked.Increment(ref generation);
      if (!keysByItem.Remove(minnexItemId, out var stored))
      {
        return;
      }

      if (stored is RouteKey single)
      {
        if (routes.Remove(single, out var node))
        {
          order.Remove(node);
        }

        return;
      }

      if (stored is HashSet<RouteKey> itemKeys)
      {
        foreach (var key in itemKeys)
        {
          if (routes.Remove(key, out var node))
          {
            order.Remove(node);
          }
        }
      }
    }
  }

  public void Clear()
  {
    lock (gate)
    {
      Interlocked.Increment(ref generation);
      routes.Clear();
      keysByItem.Clear();
      order.Clear();
    }
  }

  private void SetLocked(RouteKey key, ThumbnailRouteEntry entry)
  {
    if (routes.TryGetValue(key, out var existing))
    {
      existing.Value = (key, entry);
      if (!ReferenceEquals(order.First, existing))
      {
        order.Remove(existing);
        order.AddFirst(existing);
      }

      return;
    }

    while (routes.Count >= maxRoutes && order.Last is { } oldest)
    {
      order.RemoveLast();
      routes.Remove(oldest.Value.Key);
      UntrackItemKey(oldest.Value.Key);
    }

    var node = new LinkedListNode<(RouteKey Key, ThumbnailRouteEntry Entry)>((key, entry));
    order.AddFirst(node);
    routes[key] = node;
    TrackItemKey(key);
  }

  private void TrackItemKey(RouteKey key)
  {
    if (!keysByItem.TryGetValue(key.MinnexItemId, out var stored))
    {
      keysByItem[key.MinnexItemId] = key;
      return;
    }

    if (stored is RouteKey existing)
    {
      if (existing.Equals(key))
      {
        return;
      }

      keysByItem[key.MinnexItemId] = new HashSet<RouteKey> { existing, key };
      return;
    }

    ((HashSet<RouteKey>)stored).Add(key);
  }

  private void UntrackItemKey(RouteKey key)
  {
    if (!keysByItem.TryGetValue(key.MinnexItemId, out var stored))
    {
      return;
    }

    if (stored is RouteKey existing)
    {
      if (existing.Equals(key))
      {
        keysByItem.Remove(key.MinnexItemId);
      }

      return;
    }

    var set = (HashSet<RouteKey>)stored;
    set.Remove(key);
    if (set.Count == 0)
    {
      keysByItem.Remove(key.MinnexItemId);
    }
    else if (set.Count == 1)
    {
      foreach (var remaining in set)
      {
        keysByItem[key.MinnexItemId] = remaining;
      }
    }
  }

  /// <summary>Builds the canonical cache version string matching <see cref="LibraryQueries"/> tile URLs.</summary>
  public static string? BuildVersion(string? tierVersion, int quarterTurns)
  {
    if (string.IsNullOrEmpty(tierVersion))
    {
      return null;
    }

    var baseVersion = SidecarApi.CacheVersion(tierVersion);
    return quarterTurns > 0
        ? string.Concat(baseVersion, "t", quarterTurns.ToString(CultureInfo.InvariantCulture))
        : baseVersion;
  }

  private readonly record struct RouteKey(string MinnexItemId, string Version);
}
