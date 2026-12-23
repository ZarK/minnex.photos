using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Minnex.Node.Runtime;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The default copy-detection picture distance (1 - cosine) measured for CopyNCE.</summary>
internal static class LibraryCopyDistance
{
  public const double Default = 0.598908;
}

/// <summary>The matches of a copy-descriptor distance query, or why it cannot run.</summary>
internal sealed record CopyDistanceResult(bool Available, string? Reason, int[] Ordinals, float[] Distances)
{
  public static CopyDistanceResult NotAvailable(string reason) =>
      new(false, reason, Array.Empty<int>(), Array.Empty<float>());
}

/// <summary>
/// In-memory index of stored copy-detection descriptors (<c>copy_descriptors</c>) for <see cref="ModelCatalog.CopyNceId"/>.
/// Loads lazily in the background on first use, tracks updates via <see cref="LibraryFeed.ItemsRefreshed"/> and
/// <see cref="LibraryFeed.ViewReplaced"/>, scans exact int8 cosines in parallel, and caches the last 8 queries.
/// </summary>
internal sealed class CopyDescriptorIndex : IDisposable
{
  public const string MissingDescriptorReason = "This photo has no copy-detection descriptor yet.";

  private const int CacheSize = 8;

  private readonly string databasePath;
  private readonly LibraryFeed feed;
  private readonly string modelId;
  private readonly object loadGate = new();
  private readonly object cacheGate = new();
  private readonly LinkedList<(int Ordinal, double Distance, long Version, CopyDistanceResult Result)> cache = new();
  private readonly List<FacetItem> pendingRefreshes = new();
  private volatile ImageEmbeddingMatrix? matrix;
  private Task? loading;
  private long descriptorsVersion;
  private long loadGeneration;
  private bool pendingReloadAll;

  public CopyDescriptorIndex(string databasePath, LibraryFeed feed, string? modelId = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(feed);
    this.databasePath = databasePath;
    this.feed = feed;
    this.modelId = string.IsNullOrWhiteSpace(modelId) ? ModelCatalog.CopyNceId : modelId;
    feed.ItemsRefreshed += OnItemsRefreshed;
    feed.ViewReplaced += OnViewReplaced;
  }

  public string ModelId => modelId;

  public long Version => Interlocked.Read(ref descriptorsVersion);

  /// <summary>
  /// Returns every active minnex item whose copy-detection descriptor lies within <paramref name="distance"/>
  /// (<c>1 - cosine &lt;= distance</c>) of <paramref name="minnexItemId"/>, with the photo itself first (distance 0).
  /// </summary>
  public async Task<CopyDistanceResult> WithinAsync(string minnexItemId, double distance, CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(minnexItemId);
    int ordinal;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var resolved = MinnexItems.ResolveId(connection, minnexItemId);
      if (resolved is null)
      {
        throw new LibraryQueryValidationException("distance.minnexItemId", $"Minnex item '{minnexItemId}' was not found.");
      }

      using var command = connection.CreateCommand();
      command.CommandText = "SELECT ordinal FROM minnex_items WHERE id = $id AND state = 'active';";
      command.Parameters.AddWithValue("$id", resolved);
      var found = command.ExecuteScalar();
      if (found is null or DBNull)
      {
        throw new LibraryQueryValidationException("distance.minnexItemId", $"Minnex item '{minnexItemId}' was not found.");
      }

      ordinal = Convert.ToInt32(found, CultureInfo.InvariantCulture);
    }

    var loaded = await EnsureMatrixAsync(cancellationToken).ConfigureAwait(false);
    var version = Version;
    if (Cached(ordinal, distance, version) is { } cached)
    {
      return cached;
    }

    if (loaded.RowOf(ordinal) is not { } row)
    {
      return CopyDistanceResult.NotAvailable(MissingDescriptorReason);
    }

    var floor = (float)(1.0 - distance) - 1e-6f;
    var scanned = loaded.ScanInt8(row, floor, cancellationToken);
    var others = new List<(int Ordinal, float Distance)>(scanned.Count);
    foreach (var match in scanned)
    {
      if (match.Ordinal == ordinal)
      {
        continue;
      }

      var itemDistance = Math.Max(0.0, 1.0 - match.Cosine);
      if (itemDistance <= distance)
      {
        others.Add((match.Ordinal, (float)itemDistance));
      }
    }

    others.Sort(static (left, right) =>
    {
      var compare = left.Distance.CompareTo(right.Distance);
      return compare != 0 ? compare : left.Ordinal.CompareTo(right.Ordinal);
    });

    var ordinals = new int[others.Count + 1];
    var distances = new float[others.Count + 1];
    ordinals[0] = ordinal;
    distances[0] = 0f;
    for (var index = 0; index < others.Count; index++)
    {
      ordinals[index + 1] = others[index].Ordinal;
      distances[index + 1] = others[index].Distance;
    }

    var result = new CopyDistanceResult(true, null, ordinals, distances);
    Remember(ordinal, distance, version, result);
    return result;
  }

  public void Dispose()
  {
    feed.ItemsRefreshed -= OnItemsRefreshed;
    feed.ViewReplaced -= OnViewReplaced;
  }

  private Task<ImageEmbeddingMatrix> EnsureMatrixAsync(CancellationToken cancellationToken)
  {
    if (matrix is { } loaded)
    {
      return Task.FromResult(loaded);
    }

    Task task;
    lock (loadGate)
    {
      if (matrix is { } ready)
      {
        return Task.FromResult(ready);
      }

      var generation = loadGeneration;
      loading ??= Task.Run(() =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        LoadMatrix(generation);
      }, CancellationToken.None);
      task = loading;
    }

    return WaitForMatrixAsync(task, cancellationToken);
  }

  private async Task<ImageEmbeddingMatrix> WaitForMatrixAsync(Task task, CancellationToken cancellationToken)
  {
    await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    return matrix ?? await EnsureMatrixAsync(cancellationToken).ConfigureAwait(false);
  }

  private void LoadMatrix(long generation)
  {
    try
    {
      var ready = ReadAllMatrix();
      for (var pass = 0; pass < 2; pass++)
      {
        List<FacetItem>? drained = null;
        var reloadAll = false;
        lock (loadGate)
        {
          if (generation != loadGeneration)
          {
            return;
          }

          reloadAll = pendingReloadAll;
          pendingReloadAll = false;
          if (!reloadAll && pendingRefreshes.Count > 0)
          {
            drained = new List<FacetItem>(pendingRefreshes);
          }

          pendingRefreshes.Clear();
          if (!reloadAll && drained is null)
          {
            matrix = ready;
            loading = null;
            Interlocked.Increment(ref descriptorsVersion);
            return;
          }
        }

        if (reloadAll)
        {
          ready = ReadAllMatrix();
        }
        else if (drained is { Count: > 0 })
        {
          ApplyRefreshedItemsTo(ref ready, drained, publishToField: false);
        }
      }

      List<FacetItem>? tail = null;
      lock (loadGate)
      {
        if (generation != loadGeneration)
        {
          return;
        }

        matrix = ready;
        loading = null;
        if (!pendingReloadAll && pendingRefreshes.Count > 0)
        {
          tail = new List<FacetItem>(pendingRefreshes);
        }

        var fullReloadNeeded = pendingReloadAll;
        pendingReloadAll = false;
        pendingRefreshes.Clear();
        Interlocked.Increment(ref descriptorsVersion);
        if (fullReloadNeeded)
        {
          matrix = null;
          loadGeneration++;
          return;
        }
      }

      if (tail is { Count: > 0 })
      {
        ApplyRefreshedItems(ready, tail);
      }
    }
    catch
    {
      lock (loadGate)
      {
        if (generation == loadGeneration)
        {
          loading = null;
          pendingRefreshes.Clear();
          pendingReloadAll = false;
        }
      }

      throw;
    }
  }

  private ImageEmbeddingMatrix ReadAllMatrix()
  {
    ImageEmbeddingMatrix? built = null;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      ReadStored(connection, modelId, null, (ordinal, vector) =>
      {
        built ??= new ImageEmbeddingMatrix(modelId, vector.Length);
        built.Set(ordinal, vector);
      }, CancellationToken.None);
    }

    return built ?? new ImageEmbeddingMatrix(modelId, CopyDescriptorEncoder.Dimensions);
  }

  private void OnViewReplaced(LibraryView _)
  {
    lock (loadGate)
    {
      loadGeneration++;
      matrix = null;
      loading = null;
      pendingRefreshes.Clear();
      pendingReloadAll = false;
      Interlocked.Increment(ref descriptorsVersion);
    }
  }

  private void OnItemsRefreshed(LibraryView view, IReadOnlyList<FacetItem> items)
  {
    if (items.Count == 0)
    {
      return;
    }

    ImageEmbeddingMatrix? loaded;
    lock (loadGate)
    {
      loaded = matrix;
      if (loaded is null)
      {
        if (loading is not null)
        {
          const int MaxQueuedRefreshes = 50_000;
          if (pendingReloadAll || pendingRefreshes.Count + items.Count > MaxQueuedRefreshes)
          {
            pendingReloadAll = true;
            pendingRefreshes.Clear();
          }
          else
          {
            pendingRefreshes.AddRange(items);
          }
        }

        return;
      }
    }

    ApplyRefreshedItems(loaded, items);
  }

  private void ApplyRefreshedItems(ImageEmbeddingMatrix loaded, IReadOnlyList<FacetItem> items)
  {
    var current = loaded;
    ApplyRefreshedItemsTo(ref current, items, publishToField: true);
  }

  private void ApplyRefreshedItemsTo(ref ImageEmbeddingMatrix loaded, IReadOnlyList<FacetItem> items, bool publishToField)
  {
    var seen = new HashSet<int>();
    var changed = false;
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var current = loaded;
    ReadStored(connection, current.ModelId, items, (ordinal, vector) =>
    {
      if (vector.Length != current.Dimension && current.Count == 0)
      {
        var resized = new ImageEmbeddingMatrix(current.ModelId, vector.Length);
        if (publishToField)
        {
          lock (loadGate)
          {
            if (ReferenceEquals(matrix, current))
            {
              matrix = resized;
            }
          }
        }

        current = resized;
      }

      changed |= current.Set(ordinal, vector);
      seen.Add(ordinal);
    }, CancellationToken.None);

    foreach (var item in items)
    {
      if (!seen.Contains(item.Ordinal) && current.RowOf(item.Ordinal) is not null)
      {
        current.Clear(item.Ordinal);
        changed = true;
      }
    }

    loaded = current;
    if (changed && publishToField)
    {
      Interlocked.Increment(ref descriptorsVersion);
    }
  }

  private CopyDistanceResult? Cached(int ordinal, double distance, long version)
  {
    lock (cacheGate)
    {
      for (var node = cache.First; node is not null; node = node.Next)
      {
        if (node.Value.Ordinal == ordinal && node.Value.Distance.Equals(distance) && node.Value.Version == version)
        {
          cache.Remove(node);
          cache.AddFirst(node);
          return node.Value.Result;
        }
      }
    }

    return null;
  }

  private void Remember(int ordinal, double distance, long version, CopyDistanceResult result)
  {
    lock (cacheGate)
    {
      cache.AddFirst((ordinal, distance, version, result));
      while (cache.Count > CacheSize)
      {
        cache.RemoveLast();
      }
    }
  }

  private static void ReadStored(SqliteConnection connection, string modelId, IReadOnlyList<FacetItem>? items, Action<int, ReadOnlySpan<sbyte>> sink, CancellationToken cancellationToken)
  {
    if (!Exists(connection) || items is { Count: 0 })
    {
      return;
    }

    using var command = connection.CreateCommand();
    command.CommandText = items is null
        ? """
          SELECT m.ordinal, d.descriptor FROM copy_descriptors AS d
          JOIN minnex_items AS m ON m.id = d.minnex_item_id
          WHERE d.model_id = $model AND d.state = 'read' AND m.state = 'active';
          """
        : """
          SELECT m.ordinal, d.descriptor FROM copy_descriptors AS d
          JOIN minnex_items AS m ON m.id = d.minnex_item_id
          WHERE d.minnex_item_id IN (SELECT value FROM json_each($ids)) AND d.model_id = $model AND d.state = 'read' AND m.state = 'active';
          """;
    command.Parameters.AddWithValue("$model", modelId);
    if (items is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(items.Select(item => item.MinnexItemId)));
    }

    var buffer = Array.Empty<byte>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      var length = (int)reader.GetBytes(1, 0, null, 0, 0);
      if (buffer.Length < length)
      {
        buffer = new byte[length];
      }

      reader.GetBytes(1, 0, buffer, 0, length);
      sink(reader.GetInt32(0), MemoryMarshal.Cast<byte, sbyte>(buffer.AsSpan(0, length)));
    }
  }

  private static bool Exists(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'copy_descriptors');";
    return command.ExecuteScalar() is long exists && exists == 1;
  }
}
