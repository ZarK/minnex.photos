namespace Minnex.Photos.Sidecar;

/// <summary>
/// A catalogue read indexed once for fast per-file lookups: inside-catalogue records by normalized relative path
/// (both case-insensitive and case-sensitive) and outside-catalogue records grouped by case-insensitive trailing filename.
/// </summary>
internal sealed class IndexedCatalogueRead
{
  private readonly Dictionary<string, List<CatalogueRecord>> insideCaseInsensitive;
  private readonly Dictionary<string, List<CatalogueRecord>> insideCaseSensitive;
  private readonly Dictionary<string, List<CatalogueRecord>> outsideByFileNameInsensitive;

  public IndexedCatalogueRead(CatalogueRead read)
  {
    ArgumentNullException.ThrowIfNull(read);
    Problem = read.Problem;
    Records = read.Records;

    insideCaseInsensitive = new Dictionary<string, List<CatalogueRecord>>(StringComparer.Ordinal);
    insideCaseSensitive = new Dictionary<string, List<CatalogueRecord>>(StringComparer.Ordinal);
    outsideByFileNameInsensitive = new Dictionary<string, List<CatalogueRecord>>(StringComparer.Ordinal);

    foreach (var record in read.Records)
    {
      if (record.InsidePath is not null)
      {
        Add(insideCaseInsensitive, PathKeys.Key(record.InsidePath, ignoresCase: true), record);
        Add(insideCaseSensitive, PathKeys.Key(record.InsidePath, ignoresCase: false), record);
      }

      if (record.OutsidePath is not null && CatalogueReaders.TryNormalizeSafePath(record.OutsidePath, out var normalizedOutside))
      {
        var (_, fileName) = PathKeys.Split(normalizedOutside);
        if (fileName.Length > 0)
        {
          Add(outsideByFileNameInsensitive, PathKeys.Key(fileName, ignoresCase: true), record);
        }
      }
    }
  }

  public string? Problem { get; }

  public IReadOnlyList<CatalogueRecord> Records { get; }

  public IReadOnlyList<CatalogueRecord> FindInside(string subPath, bool ignoresCase)
  {
    ArgumentNullException.ThrowIfNull(subPath);
    var key = PathKeys.Key(subPath, ignoresCase);
    var map = ignoresCase ? insideCaseInsensitive : insideCaseSensitive;
    return map.TryGetValue(key, out var matches) ? matches : Array.Empty<CatalogueRecord>();
  }

  public IReadOnlyList<CatalogueRecord> FindOutsideCandidates(string fileRelativePath)
  {
    ArgumentNullException.ThrowIfNull(fileRelativePath);
    var normalized = fileRelativePath.IndexOf('\\') >= 0 ? fileRelativePath.Replace('\\', '/') : fileRelativePath;
    var (_, fileName) = PathKeys.Split(normalized);
    if (fileName.Length == 0)
    {
      return Array.Empty<CatalogueRecord>();
    }

    var key = PathKeys.Key(fileName, ignoresCase: true);
    return outsideByFileNameInsensitive.TryGetValue(key, out var matches) ? matches : Array.Empty<CatalogueRecord>();
  }

  private static void Add(Dictionary<string, List<CatalogueRecord>> map, string key, CatalogueRecord record)
  {
    if (!map.TryGetValue(key, out var list))
    {
      map[key] = list = new List<CatalogueRecord>();
    }

    list.Add(record);
  }
}

/// <summary>
/// Shares one indexed catalogue read across concurrent lanes for the same catalogue path and record-file sizes/mtimes,
/// replacing stale stamps in-place, bounding total retained entries, isolating per-caller cancellation, and cancelling
/// an in-flight read only when its last active waiter leaves.
/// </summary>
internal sealed class CatalogueRecordCache
{
  private const int MaxEntries = 32;
  private readonly object gate = new();
  private readonly Dictionary<string, (string Stamp, SharedRead Shared, LinkedListNode<string> OrderNode)> entries = new(HostPaths.Comparer);
  private readonly LinkedList<string> order = new();

  public IndexedCatalogueRead Read(
      ICatalogueReader reader,
      string catalogueAbsolutePath,
      CancellationToken cancellationToken,
      Dictionary<string, IndexedCatalogueRead>? batchCache = null)
  {
    ArgumentNullException.ThrowIfNull(reader);
    ArgumentException.ThrowIfNullOrWhiteSpace(catalogueAbsolutePath);
    cancellationToken.ThrowIfCancellationRequested();

    var fullPath = Path.GetFullPath(catalogueAbsolutePath);
    var slot = $"{reader.Kind}|{fullPath}";
    if (batchCache is not null && batchCache.TryGetValue(slot, out var cachedInBatch))
    {
      return cachedInBatch;
    }

    var stamp = CatalogueStamps.Of(reader, fullPath);
    SharedRead shared;
    bool attached;
    lock (gate)
    {
      if (entries.TryGetValue(slot, out var existing)
          && string.Equals(existing.Stamp, stamp, StringComparison.Ordinal)
          && existing.Shared.TryAttachWaiter(out attached))
      {
        order.Remove(existing.OrderNode);
        order.AddLast(existing.OrderNode);
        shared = existing.Shared;
      }
      else
      {
        if (existing.OrderNode is not null)
        {
          order.Remove(existing.OrderNode);
          entries.Remove(slot);
        }

        while (entries.Count >= MaxEntries && order.First is { } oldest)
        {
          order.RemoveFirst();
          entries.Remove(oldest.Value);
        }

        shared = new SharedRead(reader, fullPath, failed => EvictIfMatching(slot, failed));
        attached = true;
        var node = order.AddLast(slot);
        entries[slot] = (stamp, shared, node);
      }
    }

    try
    {
      var result = shared.ReadTask.WaitAsync(cancellationToken).GetAwaiter().GetResult();
      batchCache?[slot] = result;
      return result;
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch
    {
      EvictIfMatching(slot, shared);
      throw;
    }
    finally
    {
      if (attached && shared.DetachWaiter())
      {
        EvictIfMatching(slot, shared);
      }
    }
  }

  private void EvictIfMatching(string slot, SharedRead shared)
  {
    lock (gate)
    {
      if (entries.TryGetValue(slot, out var current) && ReferenceEquals(current.Shared, shared))
      {
        order.Remove(current.OrderNode);
        entries.Remove(slot);
      }
    }
  }

  private sealed class SharedRead
  {
    private readonly object waiterGate = new();
    private readonly CancellationTokenSource cts = new();
    private int activeWaiters = 1;
    private bool completed;
    private bool cancelling;
    private bool ctsDisposed;

    public SharedRead(ICatalogueReader reader, string fullPath, Action<SharedRead> onNonSuccess)
    {
      var token = cts.Token;
      ReadTask = Task.Run(() => new IndexedCatalogueRead(reader.Read(fullPath, token)));
      _ = ReadTask.ContinueWith(
          finished =>
          {
            _ = finished.Exception;
            if (!finished.IsCompletedSuccessfully)
            {
              onNonSuccess(this);
            }

            MarkCompleted();
          },
          CancellationToken.None,
          TaskContinuationOptions.ExecuteSynchronously,
          TaskScheduler.Default);
    }

    public Task<IndexedCatalogueRead> ReadTask { get; }

    public bool TryAttachWaiter(out bool attached)
    {
      lock (waiterGate)
      {
        if (completed)
        {
          attached = false;
          return ReadTask.IsCompletedSuccessfully;
        }

        if (cancelling || ctsDisposed || cts.IsCancellationRequested)
        {
          attached = false;
          return false;
        }

        activeWaiters++;
        attached = true;
        return true;
      }
    }

    /// <summary>
    /// Decrements the active waiter count and cancels the shared read if the last waiter left before completion.
    /// Returns true when cancellation was triggered so the cache can evict the slot immediately.
    /// </summary>
    public bool DetachWaiter()
    {
      var shouldCancel = false;
      lock (waiterGate)
      {
        if (activeWaiters > 0)
        {
          activeWaiters--;
          if (activeWaiters == 0 && !completed && !cancelling && !ctsDisposed)
          {
            shouldCancel = true;
            cancelling = true;
          }
        }
      }

      if (!shouldCancel)
      {
        return false;
      }

      try
      {
        cts.Cancel();
      }
      finally
      {
        lock (waiterGate)
        {
          cancelling = false;
          if (completed && !ctsDisposed)
          {
            ctsDisposed = true;
            cts.Dispose();
          }
        }
      }

      return true;
    }

    private void MarkCompleted()
    {
      lock (waiterGate)
      {
        completed = true;
        if (!cancelling && !ctsDisposed)
        {
          ctsDisposed = true;
          cts.Dispose();
        }
      }
    }
  }
}
