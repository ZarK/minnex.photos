using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The colour match (engine contract 3.3, <c>search.color</c>) over the palette colours of every
/// minnex item, held in memory as columns: the minnex item ordinal and L, a and b in tenths (the
/// stored values are rounded to 0.1, so the tenths are exact). A match tests the box of 25, 30 and
/// 30 around the chosen colour first, then CIEDE2000 10, on all cores. A common colour can match a
/// large share of the library, so the match reads the columns rather than the database. The owner
/// loads it once and refreshes the minnex items whose colour changed (<see cref="Refresh"/>).
/// </summary>
internal sealed class ColorMatchIndex
{
  private const int ChunkSize = 1 << 16;

  private readonly ReaderWriterLockSlim gate = new();
  private int[] ordinals = Array.Empty<int>();
  private short[] lightness = Array.Empty<short>();
  private short[] greenRed = Array.Empty<short>();
  private short[] blueYellow = Array.Empty<short>();
  private int count;
  private int removed;
  private int maxOrdinal;

  /// <summary>The palette colours held, removed ones included until the next compaction.</summary>
  public int Count
  {
    get
    {
      gate.EnterReadLock();
      try
      {
        return count - removed;
      }
      finally
      {
        gate.ExitReadLock();
      }
    }
  }

  /// <summary>The bytes of the columns.</summary>
  public long MemoryBytes => (long)ordinals.Length * (sizeof(int) + 3 * sizeof(short));

  /// <summary>Reads the palette colours of every minnex item.</summary>
  public static ColorMatchIndex Load(SqliteConnection connection, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var index = new ColorMatchIndex();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT ordinal, l, a, b FROM color_swatches;";
    index.gate.EnterWriteLock();
    try
    {
      index.Append(command, cancellationToken);
      index.Trim();
    }
    finally
    {
      index.gate.ExitWriteLock();
    }

    return index;
  }

  /// <summary>
  /// Replaces the palette colours of the given minnex items with the stored ones; an item without a
  /// profile any more (none, or retired by a merge) keeps none.
  /// </summary>
  public void Refresh(SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    if (items.Count == 0)
    {
      return;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT ordinal, l, a, b FROM color_swatches WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(items.Select(item => item.MinnexItemId)));
    var refreshed = items.Select(item => item.Ordinal).ToHashSet();
    gate.EnterWriteLock();
    try
    {
      for (var position = 0; position < count; position++)
      {
        if (ordinals[position] >= 0 && refreshed.Contains(ordinals[position]))
        {
          ordinals[position] = -1;
          removed++;
        }
      }

      Append(command, cancellationToken);
      if (removed > count / 4)
      {
        Compact();
      }
    }
    finally
    {
      gate.ExitWriteLock();
    }
  }

  /// <summary>
  /// The ordinals, in order and each once, of the minnex items with a palette colour of 8% or more
  /// that is not background, inside the box of 25, 30 and 30 around the chosen Lab colour and at
  /// CIEDE2000 10 or less.
  /// </summary>
  public int[] Match(double l, double a, double b, CancellationToken cancellationToken = default)
  {
    gate.EnterReadLock();
    try
    {
      var found = new ulong[(maxOrdinal >> 6) + 1];
      var chunks = (count + ChunkSize - 1) / ChunkSize;
      Parallel.For(0, chunks, new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
      {
        var end = Math.Min(count, (chunk + 1) * ChunkSize);
        for (var position = chunk * ChunkSize; position < end; position++)
        {
          var ordinal = ordinals[position];
          if (ordinal < 0)
          {
            continue;
          }

          var sl = lightness[position] / 10.0;
          var sa = greenRed[position] / 10.0;
          var sb = blueYellow[position] / 10.0;
          if (Math.Abs(sl - l) > ColorProfileStore.BoxL || Math.Abs(sa - a) > ColorProfileStore.BoxAb || Math.Abs(sb - b) > ColorProfileStore.BoxAb)
          {
            continue;
          }

          var bit = 1UL << (ordinal & 63);
          if ((Volatile.Read(ref found[ordinal >> 6]) & bit) != 0)
          {
            continue;
          }

          if (ColorSpaces.DeltaE00(sl, sa, sb, l, a, b) <= ColorProfileStore.MatchDistance)
          {
            Interlocked.Or(ref found[ordinal >> 6], bit);
          }
        }
      });

      var result = new List<int>();
      for (var word = 0; word < found.Length; word++)
      {
        var bits = found[word];
        while (bits != 0)
        {
          result.Add((word << 6) + System.Numerics.BitOperations.TrailingZeroCount(bits));
          bits &= bits - 1;
        }
      }

      return result.ToArray();
    }
    finally
    {
      gate.ExitReadLock();
    }
  }

  /// <summary>
  /// The same match with the CIEDE2000 difference of each minnex item's closest matching palette
  /// colour, in ordinal order.
  /// </summary>
  public IReadOnlyList<ColorMatch> MatchDistances(double l, double a, double b, CancellationToken cancellationToken = default)
  {
    gate.EnterReadLock();
    try
    {
      var closest = new System.Collections.Concurrent.ConcurrentDictionary<int, float>();
      var chunks = (count + ChunkSize - 1) / ChunkSize;
      Parallel.For(0, chunks, new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
      {
        var end = Math.Min(count, (chunk + 1) * ChunkSize);
        for (var position = chunk * ChunkSize; position < end; position++)
        {
          var ordinal = ordinals[position];
          if (ordinal < 0)
          {
            continue;
          }

          var sl = lightness[position] / 10.0;
          var sa = greenRed[position] / 10.0;
          var sb = blueYellow[position] / 10.0;
          if (Math.Abs(sl - l) > ColorProfileStore.BoxL || Math.Abs(sa - a) > ColorProfileStore.BoxAb || Math.Abs(sb - b) > ColorProfileStore.BoxAb)
          {
            continue;
          }

          var distance = (float)ColorSpaces.DeltaE00(sl, sa, sb, l, a, b);
          if (distance <= ColorProfileStore.MatchDistance)
          {
            closest.AddOrUpdate(ordinal, distance, (_, held) => Math.Min(held, distance));
          }
        }
      });

      return closest.OrderBy(match => match.Key).Select(match => new ColorMatch(match.Key, match.Value)).ToArray();
    }
    finally
    {
      gate.ExitReadLock();
    }
  }

  /// <summary>The match as a scope set of the library query (engine contract 3.4, <c>LibraryScope.Sets</c>).</summary>
  public OrdinalBitmap MatchSet(double l, double a, double b, CancellationToken cancellationToken = default) =>
      OrdinalBitmap.FromSorted(Match(l, a, b, cancellationToken));

  private void Append(SqliteCommand command, CancellationToken cancellationToken)
  {
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if ((count & 0xFFFF) == 0)
      {
        cancellationToken.ThrowIfCancellationRequested();
      }

      if (count == ordinals.Length)
      {
        var capacity = Math.Max(1024, ordinals.Length * 2);
        Array.Resize(ref ordinals, capacity);
        Array.Resize(ref lightness, capacity);
        Array.Resize(ref greenRed, capacity);
        Array.Resize(ref blueYellow, capacity);
      }

      var ordinal = reader.GetInt32(0);
      ordinals[count] = ordinal;
      lightness[count] = Tenths(reader.GetDouble(1));
      greenRed[count] = Tenths(reader.GetDouble(2));
      blueYellow[count] = Tenths(reader.GetDouble(3));
      maxOrdinal = Math.Max(maxOrdinal, ordinal);
      count++;
    }
  }

  /// <summary>Gives the columns the length they hold, so a loaded index keeps no growth room.</summary>
  private void Trim()
  {
    Array.Resize(ref ordinals, count);
    Array.Resize(ref lightness, count);
    Array.Resize(ref greenRed, count);
    Array.Resize(ref blueYellow, count);
  }

  private void Compact()
  {
    var kept = 0;
    for (var position = 0; position < count; position++)
    {
      if (ordinals[position] < 0)
      {
        continue;
      }

      ordinals[kept] = ordinals[position];
      lightness[kept] = lightness[position];
      greenRed[kept] = greenRed[position];
      blueYellow[kept] = blueYellow[position];
      kept++;
    }

    count = kept;
    removed = 0;
  }

  private static short Tenths(double value) => (short)Math.Round(value * 10, MidpointRounding.AwayFromZero);
}
