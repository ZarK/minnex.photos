namespace Minnex.Photos.Sidecar;

/// <summary>
/// The pictures a copy sweep's workers compare, kept while they are in use. A file copy appears in several
/// candidate pairs (about four per file), and pairs sorted by their first file copy meet the same pictures close
/// together, so each large tier is decoded about once per sweep. The least recently used pictures leave when the
/// cache holds more than its capacity. A picture that cannot be read is remembered as none, and every pair with it has
/// no score.
/// </summary>
public sealed class SameShotPictureCache
{
  private readonly object gate = new();
  private readonly Dictionary<string, LinkedListNode<(string Key, Lazy<SameShotPicture?> Picture)>> entries = new(StringComparer.Ordinal);
  private readonly LinkedList<(string Key, Lazy<SameShotPicture?> Picture)> recency = new();
  private readonly Func<string, SameShotPicture?> load;
  private int loads;

  /// <param name="load">
  /// Reads the picture of a file copy (its large tier), or returns null when it cannot be read, for example through
  /// <see cref="SameShotPicture.TryLoad"/>.
  /// </param>
  /// <param name="capacity">Pictures kept at most; 4,096 pictures of 768 × 576 take about 1.8 GB.</param>
  public SameShotPictureCache(Func<string, SameShotPicture?> load, int capacity = 4096)
  {
    ArgumentNullException.ThrowIfNull(load);
    ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);
    this.load = load;
    Capacity = capacity;
  }

  public int Capacity { get; }

  public int Count
  {
    get
    {
      lock (gate)
      {
        return entries.Count;
      }
    }
  }

  /// <summary>How many pictures were read, for measuring a sweep.</summary>
  public int Loads => Volatile.Read(ref loads);

  /// <summary>The picture of a file copy; two workers asking for one picture read it once.</summary>
  public SameShotPicture? Get(string fileCopyId)
  {
    ArgumentNullException.ThrowIfNull(fileCopyId);
    Lazy<SameShotPicture?> picture;
    lock (gate)
    {
      if (entries.TryGetValue(fileCopyId, out var node))
      {
        recency.Remove(node);
        recency.AddFirst(node);
        picture = node.Value.Picture;
      }
      else
      {
        picture = new Lazy<SameShotPicture?>(() => Read(fileCopyId), LazyThreadSafetyMode.ExecutionAndPublication);
        entries[fileCopyId] = recency.AddFirst((fileCopyId, picture));
        while (entries.Count > Capacity)
        {
          var last = recency.Last!;
          recency.RemoveLast();
          entries.Remove(last.Value.Key);
        }
      }
    }

    return picture.Value;
  }

  /// <summary>The same-shot score of two file copies' pictures, or no score when either cannot be read.</summary>
  public double? Score(string first, string second)
  {
    var a = Get(first);
    var b = Get(second);
    return a is null || b is null ? null : SameShotScore.Compute(a, b).Score;
  }

  private SameShotPicture? Read(string fileCopyId)
  {
    Interlocked.Increment(ref loads);
    return load(fileCopyId);
  }
}
