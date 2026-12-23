// Lazy per-sort column and cached display order for a FacetIndex flat attribute sort.
// Allocated only when a query first requests that sort; never persisted in snapshots.

namespace Minnex.Photos.Sidecar;

/// <summary>The total display order of every minnex item for one flat attribute sort and direction, with each ordinal's rank.</summary>
internal readonly record struct FileSortOrder(int[] Order, int[] Ranks);

/// <summary>
/// Holds one flat attribute sort's per-ordinal value array and cached display order (natural and,
/// on first reversed request, reversed with missing values kept last and equal-value ties in id order).
/// </summary>
internal sealed class FileSortColumn
{
  private const int MergeThreshold = 65_536;

  private readonly bool isNumeric;
  private readonly bool isCamera;
  private readonly bool poolsText;
  private readonly object orderGate = new();
  private readonly HashSet<int> changed = new();
  private readonly Dictionary<string, string>? pool;

  private long[]? numbers;
  private string?[]? text;
  private string?[]? text2;
  private int[] order = Array.Empty<int>();
  private int[] ranks = Array.Empty<int>();
  private int populatedCount;
  private int[]? reversedOrder;
  private int[]? reversedRanks;
  private volatile bool stale = true;
  private bool rebuildAll = true;

  public FileSortColumn(FileSort sort, int capacity)
  {
    Sort = sort;
    isNumeric = FileSorts.IsNumeric(sort);
    isCamera = sort == FileSort.Camera;
    poolsText = FileSorts.PoolsText(sort);
    if (isNumeric)
    {
      numbers = new long[capacity];
      Array.Fill(numbers, FileSorts.MissingNumber);
    }
    else
    {
      text = new string?[capacity];
      if (isCamera)
      {
        text2 = new string?[capacity];
      }

      if (poolsText)
      {
        pool = new Dictionary<string, string>(StringComparer.Ordinal);
      }
    }
  }

  public FileSort Sort { get; }

  /// <summary>Returns the numeric value for <paramref name="ordinal"/>, or <see cref="FileSorts.MissingNumber"/> when absent or out of range.</summary>
  internal long NumberAt(int ordinal) =>
      numbers is not null && (uint)ordinal < (uint)numbers.Length ? numbers[ordinal] : FileSorts.MissingNumber;

  /// <summary>Returns the text value for <paramref name="ordinal"/>, or null when absent or out of range.</summary>
  internal string? TextAt(int ordinal) =>
      text is not null && (uint)ordinal < (uint)text.Length ? text[ordinal] : null;

  /// <summary>Returns the camera (make, model) pair for <paramref name="ordinal"/>, or (null, null) when absent or out of range.</summary>
  internal (string? Make, string? Model) CameraAt(int ordinal) =>
      text is not null && text2 is not null && (uint)ordinal < (uint)text.Length
          ? (text[ordinal], text2[ordinal])
          : (null, null);

  /// <summary>Loads initial values for active items into this column and marks the order stale.</summary>
  public void Load(IReadOnlyList<(int Ordinal, FileSortValues Values)> values, OrdinalBitmap items)
  {
    var capacity = isNumeric ? numbers!.Length : text!.Length;
    if (isNumeric)
    {
      Array.Fill(numbers!, FileSorts.MissingNumber);
    }
    else
    {
      Array.Clear(text!);
      if (isCamera)
      {
        Array.Clear(text2!);
      }
    }

    for (var i = 0; i < values.Count; i++)
    {
      var (ordinal, value) = values[i];
      if ((uint)ordinal >= (uint)capacity || !items.Contains(ordinal))
      {
        continue;
      }

      WriteSlot(ordinal, value);
    }

    changed.Clear();
    rebuildAll = true;
    stale = true;
    reversedOrder = null;
    reversedRanks = null;
  }

  /// <summary>Grows the value arrays to <paramref name="capacity"/> while holding the index write lock.</summary>
  public void Resize(int capacity)
  {
    if (isNumeric)
    {
      var start = numbers!.Length;
      if (capacity <= start)
      {
        return;
      }

      Array.Resize(ref numbers, capacity);
      Array.Fill(numbers, FileSorts.MissingNumber, start, capacity - start);
    }
    else
    {
      if (capacity <= text!.Length)
      {
        return;
      }

      Array.Resize(ref text, capacity);
      if (isCamera)
      {
        Array.Resize(ref text2, capacity);
      }
    }
  }

  /// <summary>Clears one ordinal's slot on item addition or removal and marks it changed.</summary>
  public void ClearSlot(int ordinal)
  {
    if (isNumeric)
    {
      numbers![ordinal] = FileSorts.MissingNumber;
    }
    else
    {
      text![ordinal] = null;
      if (isCamera)
      {
        text2![ordinal] = null;
      }
    }

    NoteChange(ordinal);
  }

  /// <summary>Updates one ordinal's slot from a refresh batch; returns whether the stored value changed.</summary>
  public bool SetValue(int ordinal, in FileSortValues values)
  {
    if (isNumeric)
    {
      var next = FileSorts.NumberOf(Sort, values);
      if (numbers![ordinal] == next)
      {
        return false;
      }

      numbers[ordinal] = next;
      NoteChange(ordinal);
      return true;
    }

    if (isCamera)
    {
      var nextMake = Intern(values.CameraMake);
      var nextModel = Intern(values.CameraModel);
      if (string.Equals(text![ordinal], nextMake, StringComparison.Ordinal)
          && string.Equals(text2![ordinal], nextModel, StringComparison.Ordinal))
      {
        return false;
      }

      text[ordinal] = nextMake;
      text2![ordinal] = nextModel;
      NoteChange(ordinal);
      return true;
    }

    var nextText = Intern(FileSorts.TextOf(Sort, values));
    if (string.Equals(text![ordinal], nextText, StringComparison.Ordinal))
    {
      return false;
    }

    text[ordinal] = nextText;
    NoteChange(ordinal);
    return true;
  }

  /// <summary>Records that an ordinal's sort value or tie-break key changed while holding the index write lock.</summary>
  public void NoteChange(int ordinal)
  {
    stale = true;
    if (rebuildAll)
    {
      return;
    }

    changed.Add(ordinal);
    if (changed.Count > MergeThreshold)
    {
      rebuildAll = true;
      changed.Clear();
    }
  }

  /// <summary>Returns the current display order for this sort (natural or reversed). Call while holding the index read lock.</summary>
  public FileSortOrder EnsureOrder(OrdinalBitmap items, ulong[] idOrders, int wordCount, int capacity, bool reversed)
  {
    if (!stale)
    {
      if (!reversed)
      {
        return new FileSortOrder(order, ranks);
      }

      var cachedRev = Volatile.Read(ref reversedOrder);
      var cachedRevRanks = Volatile.Read(ref reversedRanks);
      if (cachedRev is not null && cachedRevRanks is not null)
      {
        return new FileSortOrder(cachedRev, cachedRevRanks);
      }
    }

    lock (orderGate)
    {
      if (stale)
      {
        if (rebuildAll || order.Length == 0)
        {
          SortAll(items, idOrders, capacity);
        }
        else
        {
          MergeChanged(items, idOrders, wordCount, capacity);
        }

        changed.Clear();
        rebuildAll = false;
        Volatile.Write(ref reversedOrder, null);
        Volatile.Write(ref reversedRanks, null);
        stale = false;
      }

      if (!reversed)
      {
        return new FileSortOrder(order, ranks);
      }

      if (reversedOrder is null || reversedRanks is null)
      {
        BuildReversed(capacity);
      }

      return new FileSortOrder(reversedOrder!, reversedRanks!);
    }
  }

  /// <summary>Estimated bytes held by this column's value arrays and cached order arrays.</summary>
  public long MeasureBytes()
  {
    long valueBytes = isNumeric
        ? (long)(numbers?.Length ?? 0) * sizeof(long)
        : (long)(text?.Length ?? 0) * IntPtr.Size + (isCamera ? (long)(text2?.Length ?? 0) * IntPtr.Size : 0);
    long orderBytes = (long)order.Length * sizeof(int) + (long)ranks.Length * sizeof(int);
    var rev = Volatile.Read(ref reversedOrder);
    var revRanks = Volatile.Read(ref reversedRanks);
    if (rev is not null && revRanks is not null)
    {
      orderBytes += (long)rev.Length * sizeof(int) + (long)revRanks.Length * sizeof(int);
    }

    return valueBytes + orderBytes;
  }

  private void WriteSlot(int ordinal, in FileSortValues values)
  {
    if (isNumeric)
    {
      numbers![ordinal] = FileSorts.NumberOf(Sort, values);
    }
    else if (isCamera)
    {
      text![ordinal] = Intern(values.CameraMake);
      text2![ordinal] = Intern(values.CameraModel);
    }
    else
    {
      text![ordinal] = Intern(FileSorts.TextOf(Sort, values));
    }
  }

  private string? Intern(string? value)
  {
    if (value is null || !poolsText)
    {
      return value;
    }

    if (pool!.TryGetValue(value, out var existing))
    {
      return existing;
    }

    pool[value] = value;
    return value;
  }

  private bool HasValue(int ordinal) =>
      isNumeric ? numbers![ordinal] != FileSorts.MissingNumber
      : isCamera ? text![ordinal] is not null || text2![ordinal] is not null
      : text![ordinal] is not null;

  private int CompareNatural(int left, int right, ulong[] idOrders)
  {
    var leftHas = HasValue(left);
    var rightHas = HasValue(right);
    if (!leftHas || !rightHas)
    {
      if (leftHas != rightHas)
      {
        return leftHas ? -1 : 1;
      }

      return CompareTie(left, right, idOrders);
    }

    var byValue = CompareValueNatural(left, right);
    return byValue != 0 ? byValue : CompareTie(left, right, idOrders);
  }

  private int CompareValueNatural(int left, int right)
  {
    if (isNumeric)
    {
      var l = numbers![left];
      var r = numbers[right];
      return FileSorts.NaturalDirection(Sort) == SortDirection.Descending ? r.CompareTo(l) : l.CompareTo(r);
    }

    if (isCamera)
    {
      var lMake = text![left];
      var lModel = text2![left];
      var rMake = text[right];
      var rModel = text2[right];
      if (ReferenceEquals(lMake, rMake) && ReferenceEquals(lModel, rModel))
      {
        return 0;
      }

      return FileSorts.CompareCamera(lMake, lModel, rMake, rModel);
    }

    var lText = text![left]!;
    var rText = text[right]!;
    return ReferenceEquals(lText, rText) ? 0 : FileSorts.CompareText(Sort, lText, rText);
  }

  private static int CompareTie(int left, int right, ulong[] idOrders)
  {
    var byId = idOrders[left].CompareTo(idOrders[right]);
    return byId != 0 ? byId : left.CompareTo(right);
  }

  private void SortAll(OrdinalBitmap items, ulong[] idOrders, int capacity)
  {
    var count = items.Cardinality;
    if (count == 0)
    {
      Publish(Array.Empty<int>(), 0, capacity);
      return;
    }

    var all = new int[count];
    items.CopyTo(all);
    if (isNumeric)
    {
      SortAllNumeric(all, idOrders, capacity);
    }
    else if (isCamera)
    {
      SortAllCamera(all, idOrders, capacity);
    }
    else if (poolsText)
    {
      SortAllPooledText(all, idOrders, capacity);
    }
    else
    {
      SortAllUnpooledText(all, idOrders, capacity);
    }
  }

  private void SortAllNumeric(int[] all, ulong[] idOrders, int capacity)
  {
    var count = all.Length;
    var sorted = new int[count];
    var keys = new long[count];
    var pop = 0;
    var miss = count;
    var values = numbers!;
    for (var i = 0; i < count; i++)
    {
      var ordinal = all[i];
      var value = values[ordinal];
      if (value != FileSorts.MissingNumber)
      {
        sorted[pop] = ordinal;
        keys[pop] = value;
        pop++;
      }
      else
      {
        sorted[--miss] = ordinal;
      }
    }

    if (pop > 1)
    {
      Array.Sort(keys, sorted, 0, pop);
      if (FileSorts.NaturalDirection(Sort) == SortDirection.Descending)
      {
        Array.Reverse(keys, 0, pop);
        Array.Reverse(sorted, 0, pop);
      }

      var run = 0;
      while (run < pop)
      {
        var end = run + 1;
        while (end < pop && keys[end] == keys[run])
        {
          end++;
        }

        if (end - run > 1)
        {
          sorted.AsSpan(run, end - run).Sort((a, b) => CompareTie(a, b, idOrders));
        }

        run = end;
      }
    }

    if (count - pop > 1)
    {
      sorted.AsSpan(pop, count - pop).Sort((a, b) => CompareTie(a, b, idOrders));
    }

    Publish(sorted, pop, capacity);
  }

  private void SortAllPooledText(int[] all, ulong[] idOrders, int capacity)
  {
    var count = all.Length;
    var sorted = new int[count];
    var values = text!;
    var pop = 0;
    var miss = count;
    var distinctMap = new Dictionary<string, int>(ReferenceEqualityComparer.Instance);
    var distinctList = new List<string>();
    var rawBuckets = new int[count];
    for (var i = 0; i < count; i++)
    {
      var ordinal = all[i];
      var value = values[ordinal];
      if (value is not null)
      {
        if (!distinctMap.TryGetValue(value, out var index))
        {
          index = distinctList.Count;
          distinctMap[value] = index;
          distinctList.Add(value);
        }

        rawBuckets[pop] = index;
        all[pop] = ordinal;
        pop++;
      }
      else
      {
        sorted[--miss] = ordinal;
      }
    }

    if (pop > 0)
    {
      var distinctCount = distinctList.Count;
      var distinctOrder = new int[distinctCount];
      for (var i = 0; i < distinctCount; i++)
      {
        distinctOrder[i] = i;
      }

      Array.Sort(distinctOrder, (a, b) => FileSorts.CompareText(Sort, distinctList[a], distinctList[b]));
      var rankOfDistinct = new int[distinctCount];
      var bucketCount = 1;
      rankOfDistinct[distinctOrder[0]] = 0;
      for (var i = 1; i < distinctCount; i++)
      {
        var prev = distinctList[distinctOrder[i - 1]];
        var curr = distinctList[distinctOrder[i]];
        if (FileSorts.CompareText(Sort, prev, curr) != 0)
        {
          bucketCount++;
        }

        rankOfDistinct[distinctOrder[i]] = bucketCount - 1;
      }

      var starts = new int[bucketCount + 1];
      for (var i = 0; i < pop; i++)
      {
        var bucket = rankOfDistinct[rawBuckets[i]];
        rawBuckets[i] = bucket;
        starts[bucket + 1]++;
      }

      for (var b = 0; b < bucketCount; b++)
      {
        starts[b + 1] += starts[b];
      }

      var cursors = new int[bucketCount];
      Array.Copy(starts, cursors, bucketCount);
      for (var i = 0; i < pop; i++)
      {
        sorted[cursors[rawBuckets[i]]++] = all[i];
      }

      for (var b = 0; b < bucketCount; b++)
      {
        var len = starts[b + 1] - starts[b];
        if (len > 1)
        {
          sorted.AsSpan(starts[b], len).Sort((a, bOrdinal) => CompareTie(a, bOrdinal, idOrders));
        }
      }
    }

    if (count - pop > 1)
    {
      sorted.AsSpan(pop, count - pop).Sort((a, b) => CompareTie(a, b, idOrders));
    }

    Publish(sorted, pop, capacity);
  }

  private void SortAllCamera(int[] all, ulong[] idOrders, int capacity)
  {
    var count = all.Length;
    var sorted = new int[count];
    var makes = text!;
    var models = text2!;
    var pop = 0;
    var miss = count;
    var distinctMap = new Dictionary<(string? Make, string? Model), int>();
    var distinctList = new List<(string? Make, string? Model)>();
    var rawBuckets = new int[count];
    for (var i = 0; i < count; i++)
    {
      var ordinal = all[i];
      var make = makes[ordinal];
      var model = models[ordinal];
      if (make is not null || model is not null)
      {
        var pair = (make, model);
        if (!distinctMap.TryGetValue(pair, out var index))
        {
          index = distinctList.Count;
          distinctMap[pair] = index;
          distinctList.Add(pair);
        }

        rawBuckets[pop] = index;
        all[pop] = ordinal;
        pop++;
      }
      else
      {
        sorted[--miss] = ordinal;
      }
    }

    if (pop > 0)
    {
      var distinctCount = distinctList.Count;
      var distinctOrder = new int[distinctCount];
      for (var i = 0; i < distinctCount; i++)
      {
        distinctOrder[i] = i;
      }

      Array.Sort(distinctOrder, (a, b) =>
      {
        var left = distinctList[a];
        var right = distinctList[b];
        return FileSorts.CompareCamera(left.Make, left.Model, right.Make, right.Model);
      });
      var rankOfDistinct = new int[distinctCount];
      var bucketCount = 1;
      rankOfDistinct[distinctOrder[0]] = 0;
      for (var i = 1; i < distinctCount; i++)
      {
        var prev = distinctList[distinctOrder[i - 1]];
        var curr = distinctList[distinctOrder[i]];
        if (FileSorts.CompareCamera(prev.Make, prev.Model, curr.Make, curr.Model) != 0)
        {
          bucketCount++;
        }

        rankOfDistinct[distinctOrder[i]] = bucketCount - 1;
      }

      var starts = new int[bucketCount + 1];
      for (var i = 0; i < pop; i++)
      {
        var bucket = rankOfDistinct[rawBuckets[i]];
        rawBuckets[i] = bucket;
        starts[bucket + 1]++;
      }

      for (var b = 0; b < bucketCount; b++)
      {
        starts[b + 1] += starts[b];
      }

      var cursors = new int[bucketCount];
      Array.Copy(starts, cursors, bucketCount);
      for (var i = 0; i < pop; i++)
      {
        sorted[cursors[rawBuckets[i]]++] = all[i];
      }

      for (var b = 0; b < bucketCount; b++)
      {
        var len = starts[b + 1] - starts[b];
        if (len > 1)
        {
          sorted.AsSpan(starts[b], len).Sort((a, bOrdinal) => CompareTie(a, bOrdinal, idOrders));
        }
      }
    }

    if (count - pop > 1)
    {
      sorted.AsSpan(pop, count - pop).Sort((a, b) => CompareTie(a, b, idOrders));
    }

    Publish(sorted, pop, capacity);
  }

  private void SortAllUnpooledText(int[] all, ulong[] idOrders, int capacity)
  {
    var count = all.Length;
    var sorted = new int[count];
    var keys = new string?[count];
    var values = text!;
    var pop = 0;
    var miss = count;
    for (var i = 0; i < count; i++)
    {
      var ordinal = all[i];
      var value = values[ordinal];
      if (value is not null)
      {
        sorted[pop] = ordinal;
        keys[pop] = value;
        pop++;
      }
      else
      {
        sorted[--miss] = ordinal;
      }
    }

    if (pop > 1)
    {
      Array.Sort(keys, sorted, 0, pop, StringComparer.InvariantCulture);
      var run = 0;
      while (run < pop)
      {
        var end = run + 1;
        while (end < pop && StringComparer.InvariantCulture.Compare(keys[end], keys[run]) == 0)
        {
          end++;
        }

        if (end - run > 1)
        {
          sorted.AsSpan(run, end - run).Sort((a, b) => CompareTie(a, b, idOrders));
        }

        run = end;
      }
    }

    if (count - pop > 1)
    {
      sorted.AsSpan(pop, count - pop).Sort((a, b) => CompareTie(a, b, idOrders));
    }

    Publish(sorted, pop, capacity);
  }

  private void MergeChanged(OrdinalBitmap items, ulong[] idOrders, int wordCount, int capacity)
  {
    var dirty = new DenseOrdinalSet(wordCount);
    foreach (var ordinal in changed)
    {
      dirty.Add(ordinal);
    }

    var fresh = changed.Where(items.Contains).ToArray();
    Array.Sort(fresh, (a, b) => CompareNatural(a, b, idOrders));
    var merged = new int[items.Cardinality];
    var n = 0;
    var f = 0;
    foreach (var ordinal in order)
    {
      if (dirty.Contains(ordinal))
      {
        continue;
      }

      while (f < fresh.Length && CompareNatural(fresh[f], ordinal, idOrders) < 0)
      {
        merged[n++] = fresh[f++];
      }

      merged[n++] = ordinal;
    }

    while (f < fresh.Length)
    {
      merged[n++] = fresh[f++];
    }

    var pop = 0;
    while (pop < merged.Length && HasValue(merged[pop]))
    {
      pop++;
    }

    Publish(merged, pop, capacity);
  }

  private void Publish(int[] nextOrder, int nextPopulatedCount, int capacity)
  {
    if (ranks.Length < capacity)
    {
      ranks = new int[capacity];
    }

    for (var i = 0; i < nextOrder.Length; i++)
    {
      ranks[nextOrder[i]] = i;
    }

    order = nextOrder;
    populatedCount = nextPopulatedCount;
  }

  private void BuildReversed(int capacity)
  {
    var rev = new int[order.Length];
    Array.Copy(order, rev, order.Length);
    var pop = populatedCount;
    if (pop > 1)
    {
      Array.Reverse(rev, 0, pop);
      var run = 0;
      while (run < pop)
      {
        var end = run + 1;
        while (end < pop && CompareValueNatural(rev[run], rev[end]) == 0)
        {
          end++;
        }

        if (end - run > 1)
        {
          Array.Reverse(rev, run, end - run);
        }

        run = end;
      }
    }

    var revRanks = new int[capacity];
    for (var i = 0; i < rev.Length; i++)
    {
      revRanks[rev[i]] = i;
    }

    Volatile.Write(ref reversedRanks, revRanks);
    Volatile.Write(ref reversedOrder, rev);
  }
}
