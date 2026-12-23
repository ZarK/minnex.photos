// The searches of the library (engine contract 3.3): picture words (search.photos), "looks like
// this photo" (search.like), words written in the photos (search.textInPhotos) and a colour match
// (search.color). A search gives each matching minnex item a score; the library query then takes the
// matches as its scope and ranks them into match tiers.
//
// Picture searches scan every stored image embedding of the current image model. The embeddings
// are held in memory as int8 rows by minnex item ordinal (768 bytes per item for the base model) and
// kept current as the feed refreshes items; a scan of a million rows runs in parallel over chunks.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The matches of a search, or why the search cannot run.</summary>
internal sealed record LibrarySearchResult(bool Available, string? Reason, int[] Ordinals, float[] Scores, MatchTierRule Tiers)
{
  public static LibrarySearchResult NotAvailable(string reason, MatchTierRule tiers) => new(false, reason, Array.Empty<int>(), Array.Empty<float>(), tiers);

  public LibrarySearch ToSearch() => new(Ordinals, Scores, Tiers);
}

/// <summary>Image embeddings of one model in memory, as int8 rows by minnex item ordinal.</summary>
internal sealed class ImageEmbeddingMatrix
{
  public const int RowsPerChunk = 8_192;

  private readonly ReaderWriterLockSlim gate = new(LockRecursionPolicy.NoRecursion);
  private readonly List<sbyte[]> chunks = new();
  private readonly List<float[]> inverseNorms = new();
  private readonly List<ulong[]> present = new();
  private int count;

  public ImageEmbeddingMatrix(string modelId, int dimension)
  {
    ModelId = modelId;
    Dimension = dimension;
    Stride = (dimension + 31) / 32 * 32;
  }

  public string ModelId { get; }

  public int Dimension { get; }

  /// <summary>The bytes of one row: the dimension rounded up to whole 32-byte vectors, zero padded.</summary>
  public int Stride { get; }

  public int Count
  {
    get
    {
      gate.EnterReadLock();
      try
      {
        return count;
      }
      finally
      {
        gate.ExitReadLock();
      }
    }
  }

  public long MemoryBytes
  {
    get
    {
      gate.EnterReadLock();
      try
      {
        return (long)chunks.Count * RowsPerChunk * (Stride + 4);
      }
      finally
      {
        gate.ExitReadLock();
      }
    }
  }

  /// <summary>
  /// Stores the embedding of a minnex item; a vector of another length is ignored. True when the
  /// stored row changed: it was not there or held another vector.
  /// </summary>
  public bool Set(int ordinal, ReadOnlySpan<sbyte> vector)
  {
    if (vector.Length != Dimension || ordinal < 0)
    {
      return false;
    }

    gate.EnterWriteLock();
    try
    {
      var chunk = ordinal / RowsPerChunk;
      while (chunks.Count <= chunk)
      {
        chunks.Add(new sbyte[RowsPerChunk * Stride]);
        inverseNorms.Add(new float[RowsPerChunk]);
        present.Add(new ulong[RowsPerChunk / 64]);
      }

      var row = ordinal % RowsPerChunk;
      var target = chunks[chunk].AsSpan(row * Stride, Stride);
      ref var word = ref present[chunk][row >> 6];
      if ((word & (1UL << row)) != 0 && target[..Dimension].SequenceEqual(vector))
      {
        return false;
      }

      vector.CopyTo(target);
      target[Dimension..].Clear();
      long squares = 0;
      foreach (var value in vector)
      {
        squares += value * value;
      }

      inverseNorms[chunk][row] = squares == 0 ? 0 : (float)(1 / Math.Sqrt(squares));
      if ((word & (1UL << row)) == 0)
      {
        word |= 1UL << row;
        count++;
      }

      return true;
    }
    finally
    {
      gate.ExitWriteLock();
    }
  }

  /// <summary>Forgets the embedding of a minnex item.</summary>
  public void Clear(int ordinal)
  {
    gate.EnterWriteLock();
    try
    {
      var chunk = ordinal / RowsPerChunk;
      if (ordinal < 0 || chunk >= chunks.Count)
      {
        return;
      }

      var row = ordinal % RowsPerChunk;
      ref var word = ref present[chunk][row >> 6];
      if ((word & (1UL << row)) != 0)
      {
        word &= ~(1UL << row);
        count--;
      }
    }
    finally
    {
      gate.ExitWriteLock();
    }
  }

  /// <summary>A copy of a minnex item's stored row, or null when it has none.</summary>
  public sbyte[]? RowOf(int ordinal)
  {
    gate.EnterReadLock();
    try
    {
      var chunk = ordinal / RowsPerChunk;
      if (ordinal < 0 || chunk >= chunks.Count || (present[chunk][(ordinal % RowsPerChunk) >> 6] & (1UL << (ordinal % RowsPerChunk))) == 0)
      {
        return null;
      }

      return chunks[chunk].AsSpan(ordinal % RowsPerChunk * Stride, Stride).ToArray();
    }
    finally
    {
      gate.ExitReadLock();
    }
  }

  /// <summary>
  /// The minnex items whose stored embedding has a cosine with the unit <paramref name="query"/> of
  /// at least <paramref name="minimum"/>. The cosine of a stored row is its dot product with the
  /// query over 127, the scale the rows were quantized with.
  /// </summary>
  public List<(int Ordinal, float Cosine)> ScanFloat(ReadOnlySpan<float> query, float minimum, CancellationToken cancellationToken)
  {
    var padded = new float[Stride];
    query[..Math.Min(query.Length, Dimension)].CopyTo(padded);
    return Scan((rows, row) => DotFloat(padded, rows.AsSpan(row * Stride, Stride)) / 127f, minimum, cancellationToken);
  }

  /// <summary>The minnex items whose stored embedding has an exact cosine with the int8 <paramref name="query"/> of at least <paramref name="minimum"/>.</summary>
  public List<(int Ordinal, float Cosine)> ScanInt8(ReadOnlySpan<sbyte> query, float minimum, CancellationToken cancellationToken)
  {
    var padded = new sbyte[Stride];
    query[..Math.Min(query.Length, Stride)].CopyTo(padded);
    long squares = 0;
    foreach (var value in padded)
    {
      squares += value * value;
    }

    if (squares == 0)
    {
      return new List<(int, float)>();
    }

    var queryInverse = (float)(1 / Math.Sqrt(squares));
    return Scan(
        (rows, row) => Int8Dot.Dot(ref MemoryMarshal.GetArrayDataReference(padded), ref rows[row * Stride], Stride) * queryInverse,
        minimum,
        cancellationToken,
        scaleByRowNorm: true);
  }

  private List<(int Ordinal, float Cosine)> Scan(Func<sbyte[], int, float> score, float minimum, CancellationToken cancellationToken, bool scaleByRowNorm = false)
  {
    gate.EnterReadLock();
    try
    {
      var found = new List<(int, float)>[chunks.Count];
      Parallel.For(0, chunks.Count, new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
      {
        var rows = chunks[chunk];
        var norms = inverseNorms[chunk];
        var words = present[chunk];
        List<(int, float)>? matches = null;
        for (var word = 0; word < words.Length; word++)
        {
          var bits = words[word];
          while (bits != 0)
          {
            var row = (word << 6) + System.Numerics.BitOperations.TrailingZeroCount(bits);
            bits &= bits - 1;
            var cosine = score(rows, row);
            if (scaleByRowNorm)
            {
              cosine *= norms[row];
            }

            if (cosine >= minimum)
            {
              (matches ??= new List<(int, float)>()).Add((chunk * RowsPerChunk + row, cosine));
            }
          }
        }

        found[chunk] = matches ?? new List<(int, float)>();
      });
      var all = new List<(int, float)>(found.Sum(list => list.Count));
      foreach (var list in found)
      {
        all.AddRange(list);
      }

      return all;
    }
    finally
    {
      gate.ExitReadLock();
    }
  }

  /// <summary>The dot product of a float vector with an int8 row of the same padded length.</summary>
  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  internal static float DotFloat(ReadOnlySpan<float> query, ReadOnlySpan<sbyte> row)
  {
    var length = row.Length;
    var index = 0;
    var sum = 0f;
    if (Vector256.IsHardwareAccelerated && length >= 32)
    {
      var acc0 = Vector256<float>.Zero;
      var acc1 = Vector256<float>.Zero;
      var acc2 = Vector256<float>.Zero;
      var acc3 = Vector256<float>.Zero;
      ref var rowStart = ref MemoryMarshal.GetReference(row);
      ref var queryStart = ref MemoryMarshal.GetReference(query);
      for (; index + 32 <= length; index += 32)
      {
        var bytes = Vector256.LoadUnsafe(ref rowStart, (nuint)index);
        var low = Vector256.WidenLower(bytes);
        var high = Vector256.WidenUpper(bytes);
        acc0 += Vector256.ConvertToSingle(Vector256.WidenLower(low)) * Vector256.LoadUnsafe(ref queryStart, (nuint)index);
        acc1 += Vector256.ConvertToSingle(Vector256.WidenUpper(low)) * Vector256.LoadUnsafe(ref queryStart, (nuint)(index + 8));
        acc2 += Vector256.ConvertToSingle(Vector256.WidenLower(high)) * Vector256.LoadUnsafe(ref queryStart, (nuint)(index + 16));
        acc3 += Vector256.ConvertToSingle(Vector256.WidenUpper(high)) * Vector256.LoadUnsafe(ref queryStart, (nuint)(index + 24));
      }

      sum = Vector256.Sum(acc0 + acc1 + acc2 + acc3);
    }

    for (; index < length; index++)
    {
      sum += query[index] * row[index];
    }

    return sum;
  }
}

/// <summary>The searches of the library, with a small cache of recent results.</summary>
internal sealed class LibrarySearches
{
  /// <summary>Picture words: an item matches with a probability of at least this.</summary>
  public const double PictureMatchFloor = 0.005;

  /// <summary>"Looks like this photo": items at a cosine of at least max(this, best − <see cref="LooksLikeBelowBest"/>).</summary>
  public const float LooksLikeFloor = 0.5f;

  public const float LooksLikeBelowBest = 0.2f;

  private const int CacheSize = 8;

  /// <summary>Text rows per range of a text search; a search of fewer runs as one.</summary>
  private const long TextRowsPerRange = 40_000;

  private const int MaxTextRanges = 4;

  private readonly string databasePath;
  private readonly LibraryFeed feed;
  private readonly ISearchTextEncoder? encoder;
  private readonly IImageEmbeddingSource? embeddings;
  private readonly IColorMatcher? colors;
  private readonly object cacheGate = new();
  private readonly LinkedList<(string Key, long Version, LibrarySearchResult Result)> cache = new();
  private readonly object loadGate = new();
  private volatile ImageEmbeddingMatrix? matrix;
  private Task? loading;
  private long embeddingsVersion;

  public LibrarySearches(string databasePath, LibraryFeed feed, ISearchTextEncoder? encoder, IImageEmbeddingSource? embeddings, IColorMatcher? colors)
  {
    this.databasePath = databasePath;
    this.feed = feed;
    this.encoder = encoder;
    this.embeddings = embeddings;
    this.colors = colors;
    feed.ItemsRefreshed += OnItemsRefreshed;
  }

  /// <summary>Why a picture search cannot run in this library, or null when it can.</summary>
  public string? PictureSearchUnavailable => encoder is null
      ? "Picture search needs the text model of the image model, which is not available."
      : encoder.Unavailable is { } reason
      ? $"Picture search needs the text model, which cannot run here. {reason}"
      : embeddings is null
          ? "Picture search needs image embeddings, which this library does not store."
          : null;

  public bool TextInPhotosAvailable => true;

  public string? ColorMatchUnavailable => colors is null ? "Colour matching needs the colour analysis, which this library does not have." : null;

  public ImageEmbeddingMatrix? Matrix => matrix;

  /// <summary>Clears cached embeddings and search results after a library reset.</summary>
  public void Reset()
  {
    lock (loadGate)
    {
      matrix = null;
      loading = null;
      Interlocked.Increment(ref embeddingsVersion);
    }

    lock (cacheGate)
    {
      cache.Clear();
    }
  }

  /// <summary>
  /// Loads the image embeddings, and with them the text model's session, in the background, so the
  /// first picture search waits for neither. A library without embeddings loads no text model.
  /// </summary>
  public async Task WarmUpAsync(CancellationToken cancellationToken)
  {
    if (PictureSearchUnavailable is not null)
    {
      return;
    }

    try
    {
      var loaded = await EnsureMatrixAsync(cancellationToken).ConfigureAwait(false);
      if (loaded.Count > 0)
      {
        await encoder!.EmbedQueryAsync(string.Empty, cancellationToken).ConfigureAwait(false);
      }
    }
    catch (Exception ex) when (ex is ModelUnavailableException or ModelSessionException)
    {
      // A search reports the model's state when it is asked for.
    }
  }

  public async Task<LibrarySearchResult> PhotosAsync(string text, CancellationToken cancellationToken)
  {
    if (PictureSearchUnavailable is { } reason)
    {
      return LibrarySearchResult.NotAvailable(reason, MatchTierRule.PictureWords);
    }

    var key = "photos\n" + SiglipTextEncoder.SearchPrompt(text);
    var version = EmbeddingsVersion;
    if (Cached(key, version) is { } cached)
    {
      return cached;
    }

    float[] query;
    try
    {
      query = await encoder!.EmbedQueryAsync(text, cancellationToken).ConfigureAwait(false);
    }
    catch (ModelUnavailableException ex)
    {
      return LibrarySearchResult.NotAvailable($"Picture search needs the text model, which is {ex.State.ToString().ToLowerInvariant()}: {ex.Message}", MatchTierRule.PictureWords);
    }
    catch (ModelSessionException ex)
    {
      return LibrarySearchResult.NotAvailable($"Picture search needs the text model, which cannot run here: {ex.Message}", MatchTierRule.PictureWords);
    }

    var loaded = await EnsureMatrixAsync(cancellationToken).ConfigureAwait(false);
    // p >= floor, with p = sigmoid(scale × cosine + bias), is a cosine of at least (logit(floor) − bias) / scale.
    var minimum = (float)((Math.Log(PictureMatchFloor / (1 - PictureMatchFloor)) - encoder.LogitBias) / encoder.LogitScale);
    var matches = loaded.ScanFloat(query, minimum - 1e-6f, cancellationToken);
    var ordinals = new int[matches.Count];
    var scores = new float[matches.Count];
    var kept = 0;
    foreach (var (ordinal, cosine) in matches)
    {
      var probability = 1 / (1 + Math.Exp(-((encoder.LogitScale * cosine) + encoder.LogitBias)));
      if (probability >= PictureMatchFloor)
      {
        ordinals[kept] = ordinal;
        scores[kept] = (float)probability;
        kept++;
      }
    }

    var result = new LibrarySearchResult(true, null, ordinals[..kept], scores[..kept], MatchTierRule.PictureWords);
    Remember(key, version, result);
    return result;
  }

  public async Task<LibrarySearchResult> LikeAsync(string minnexItemId, CancellationToken cancellationToken)
  {
    if (embeddings is null)
    {
      return LibrarySearchResult.NotAvailable("Looks-like search needs image embeddings, which this library does not store.", MatchTierRule.LooksLike);
    }

    int ordinal;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var resolved = MinnexItems.ResolveId(connection, minnexItemId);
      if (resolved is null)
      {
        throw new LibraryQueryValidationException("search.value", $"Minnex item '{minnexItemId}' was not found.");
      }

      using var command = connection.CreateCommand();
      command.CommandText = "SELECT ordinal FROM minnex_items WHERE id = $id;";
      command.Parameters.AddWithValue("$id", resolved);
      ordinal = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    var key = "like\n" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
    var version = EmbeddingsVersion;
    if (Cached(key, version) is { } cached)
    {
      return cached;
    }

    var loaded = await EnsureMatrixAsync(cancellationToken).ConfigureAwait(false);
    if (loaded.RowOf(ordinal) is not { } row)
    {
      return LibrarySearchResult.NotAvailable("This photo has no image embedding yet.", MatchTierRule.LooksLike);
    }

    var matches = loaded.ScanInt8(row, LooksLikeFloor, cancellationToken);
    var best = matches.Where(match => match.Ordinal != ordinal).Select(match => match.Cosine).DefaultIfEmpty(0).Max();
    var minimum = Math.Max(LooksLikeFloor, best - LooksLikeBelowBest);
    var kept = matches.Where(match => match.Ordinal != ordinal && match.Cosine >= minimum).OrderByDescending(match => match.Cosine).ToList();
    // The photo itself comes first: it scores above every other match.
    var ordinals = new int[kept.Count + 1];
    var scores = new float[kept.Count + 1];
    ordinals[0] = ordinal;
    scores[0] = Math.Max(1f, best + 1e-3f);
    for (var index = 0; index < kept.Count; index++)
    {
      ordinals[index + 1] = kept[index].Ordinal;
      scores[index + 1] = kept[index].Cosine;
    }

    var result = new LibrarySearchResult(true, null, ordinals, scores, MatchTierRule.LooksLike);
    Remember(key, version, result);
    return result;
  }

  public LibrarySearchResult TextInPhotos(string text, CancellationToken cancellationToken)
  {
    var key = "text\n" + text.Trim();
    using var connection = OpenSearchConnection();
    // Only the read text changes what a text search finds: new readings take new row ids, and a
    // removed reading lowers the count.
    var span = TextInPhotoSearch.RowIdSpan(connection);
    var version = span is { } held ? HashCode.Combine(held.First, held.Last, TextRows(connection)) : 0L;
    if (Cached(key, version) is { } cached)
    {
      return cached;
    }

    IReadOnlyList<(int Ordinal, double Score)> matches;
    var rows = span is { } known ? known.Last - known.First + 1 : 0;
    var ranges = (int)Math.Clamp(rows / TextRowsPerRange, 1, MaxTextRanges);
    if (ranges == 1)
    {
      matches = TextInPhotoSearch.SearchOrdinals(connection, text, cancellationToken);
    }
    else
    {
      // A library with many texts is searched in row id ranges at once, each on its own connection;
      // the whole-word matches of every range still come first.
      var first = span!.Value.First;
      var parts = new IReadOnlyList<(int Ordinal, double Score)>[ranges];
      Parallel.For(0, ranges, new ParallelOptions { CancellationToken = cancellationToken }, range =>
      {
        using var own = range == 0 ? null : OpenSearchConnection();
        parts[range] = TextInPhotoSearch.SearchOrdinals(own ?? connection, text, first + rows * range / ranges, first + rows * (range + 1) / ranges - 1, cancellationToken);
      });
      matches = parts.SelectMany(part => part.Where(match => match.Score == TextInPhotoSearch.WholeWordScore))
          .Concat(parts.SelectMany(part => part.Where(match => match.Score != TextInPhotoSearch.WholeWordScore)))
          .ToArray();
    }

    var result = new LibrarySearchResult(true, null, matches.Select(match => match.Ordinal).ToArray(), matches.Select(match => (float)match.Score).ToArray(), MatchTierRule.TextInPhotos);
    Remember(key, version, result);
    return result;
  }

  /// <summary>The minnex items whose palette holds a colour close to a Lab colour, as a scope set; null when colours cannot be matched.</summary>
  public LibrarySearchResult Color((double L, double A, double B) lab, CancellationToken cancellationToken)
  {
    if (colors is null)
    {
      return LibrarySearchResult.NotAvailable(ColorMatchUnavailable!, MatchTierRule.Uncalibrated);
    }

    var key = FormattableString.Invariant($"color\n{lab.L:F3},{lab.A:F3},{lab.B:F3}");
    var version = feed.View.Index.Version;
    if (Cached(key, version) is { } cached)
    {
      return cached;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    var matches = colors.Match(connection, lab.L, lab.A, lab.B, cancellationToken);
    var result = new LibrarySearchResult(true, null, matches.Select(match => match.Ordinal).ToArray(), matches.Select(match => match.Distance).ToArray(), MatchTierRule.Uncalibrated);
    Remember(key, version, result);
    return result;
  }

  private SqliteConnection OpenSearchConnection()
  {
    var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    // Result rows come from the full-text indexes; memory-mapped pages halve their cost.
    command.CommandText = "PRAGMA mmap_size = 1073741824;";
    command.ExecuteNonQuery();
    return connection;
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
      loading ??= Task.Run(() =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        LoadMatrix();
      }, CancellationToken.None);
      task = loading;
    }

    return WaitForMatrix(task, cancellationToken);
  }

  private async Task<ImageEmbeddingMatrix> WaitForMatrix(Task task, CancellationToken cancellationToken)
  {
    await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    return matrix!;
  }

  private void LoadMatrix()
  {
    var modelId = encoder!.ModelId;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    ImageEmbeddingMatrix? built = null;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      embeddings!.Read(connection, modelId, null, (ordinal, vector) =>
      {
        built ??= new ImageEmbeddingMatrix(modelId, vector.Length);
        built.Set(ordinal, vector);
      }, CancellationToken.None);
    }

    matrix = built ?? new ImageEmbeddingMatrix(modelId, 1);
    Interlocked.Increment(ref embeddingsVersion);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { @event = "library.embeddings.loaded", model = modelId, rows = matrix.Count, milliseconds = clock.ElapsedMilliseconds }));
  }

  private void OnItemsRefreshed(LibraryView view, IReadOnlyList<FacetItem> items)
  {
    if (matrix is not { } loaded || embeddings is null || items.Count == 0)
    {
      return;
    }

    var seen = new HashSet<int>();
    var changed = false;
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var current = loaded;
    embeddings.Read(connection, loaded.ModelId, items, (ordinal, vector) =>
    {
      if (vector.Length != current.Dimension && current.Count == 0)
      {
        // The first real embeddings of a library whose matrix started empty set its width.
        current = new ImageEmbeddingMatrix(current.ModelId, vector.Length);
        matrix = current;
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

    // Most refreshes are of other values; the searches change only when a vector came, went or changed.
    if (changed)
    {
      Interlocked.Increment(ref embeddingsVersion);
    }
  }

  /// <summary>
  /// What picture and looks-like searches find changes only with the image embeddings: the library
  /// query intersects a search's matches with what it shows, so minnex items added, removed or hidden
  /// need no new scan.
  /// </summary>
  private long EmbeddingsVersion => Interlocked.Read(ref embeddingsVersion);

  /// <summary>How many rows the text index holds.</summary>
  private static long TextRows(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM text_in_photos;";
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private LibrarySearchResult? Cached(string key, long version)
  {
    lock (cacheGate)
    {
      for (var node = cache.First; node is not null; node = node.Next)
      {
        if (node.Value.Key == key && node.Value.Version == version)
        {
          cache.Remove(node);
          cache.AddFirst(node);
          return node.Value.Result;
        }
      }
    }

    return null;
  }

  private void Remember(string key, long version, LibrarySearchResult result)
  {
    lock (cacheGate)
    {
      cache.AddFirst((key, version, result));
      while (cache.Count > CacheSize)
      {
        cache.RemoveLast();
      }
    }
  }
}

/// <summary>The production text encoder of picture searches: the SigLIP text model of the current image model, on the model runtime's interactive lane.</summary>
internal sealed class SiglipSearchTextEncoder : ISearchTextEncoder
{
  private readonly ModelRuntime runtime;
  private readonly object gate = new();
  private SiglipTextEncoder? encoder;

  public SiglipSearchTextEncoder(ModelRuntime runtime)
  {
    this.runtime = runtime;
    ModelId = runtime.Options.ImageModelId;
  }

  public string ModelId { get; }

  public string? Unavailable => runtime.UnavailableReason;

  public double LogitScale => Encoder().Model.LogitScale;

  public double LogitBias => Encoder().Model.LogitBias;

  /// <summary>
  /// The larger image model keeps its queries short only on the graphics adapter; the base model's
  /// text runs on the CPU lane, next to the image batches of the import.
  /// </summary>
  public Task<float[]> EmbedQueryAsync(string query, CancellationToken cancellationToken)
  {
    var loaded = Encoder();
    return loaded.EmbedSearchQueryAsync(query, cancellationToken, onCpu: loaded.Model.Dimension <= 768);
  }

  /// <summary>The encoder, loaded on first use; a model that is not installed is looked for again next time.</summary>
  private SiglipTextEncoder Encoder()
  {
    lock (gate)
    {
      return encoder ??= new SiglipTextEncoder(runtime, SiglipModel.Load(runtime.Registry.Verify(ModelId)));
    }
  }
}
