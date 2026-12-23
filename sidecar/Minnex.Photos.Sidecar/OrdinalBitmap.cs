// A compressed set of minnex item ordinals. Ordinals are split into chunks of 65,536 by their high
// 16 bits. A chunk keeps its low 16 bits as a sorted array while it holds at most 4,096 values and
// as a 65,536-bit bitmap above that, so a sparse set costs two bytes per ordinal and a dense set
// eight kilobytes per chunk. Set operations run chunk by chunk and pick the algorithm that suits
// each pair of container kinds. Every chunk keeps its cardinality, so counting a set is a sum over
// at most a few dozen chunks. The query engine does its heavy work on DenseOrdinalSet and uses the
// methods here that read into or out of dense words.

namespace Minnex.Photos.Sidecar;

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

/// <summary>A compressed set of minnex item ordinals (non-negative integers).</summary>
internal sealed class OrdinalBitmap : IEquatable<OrdinalBitmap>
{
  /// <summary>The largest number of values a chunk keeps as a sorted array.</summary>
  internal const int ArrayLimit = 4096;

  /// <summary>The number of 64-bit words of one dense chunk.</summary>
  internal const int ChunkWords = 1024;

  /// <summary>The number of ordinals one chunk covers.</summary>
  internal const int ChunkSize = 65536;

  private const byte SerializationFormat = 1;
  private const byte ArrayKind = 0;
  private const byte BitmapKind = 1;

  private ushort[] keys;
  private Chunk[] chunks;
  private int size;

  public OrdinalBitmap()
  {
    keys = Array.Empty<ushort>();
    chunks = Array.Empty<Chunk>();
  }

  private OrdinalBitmap(int capacity)
  {
    keys = capacity == 0 ? Array.Empty<ushort>() : new ushort[capacity];
    chunks = capacity == 0 ? Array.Empty<Chunk>() : new Chunk[capacity];
  }

  /// <summary>The number of ordinals in the set.</summary>
  public int Cardinality
  {
    get
    {
      var total = 0;
      for (var i = 0; i < size; i++)
      {
        total += chunks[i].Cardinality;
      }

      return total;
    }
  }

  public bool IsEmpty => size == 0;

  /// <summary>The number of dense words that cover every chunk of the set.</summary>
  public int DenseWordCount => size == 0 ? 0 : (keys[size - 1] + 1) * ChunkWords;

  /// <summary>The number of bytes the containers take, without object headers.</summary>
  public long ContainerBytes
  {
    get
    {
      long total = size * 2L;
      for (var i = 0; i < size; i++)
      {
        total += chunks[i].Words is not null ? ChunkWords * 8L : chunks[i].Values!.Length * 2L;
      }

      return total;
    }
  }

  /// <summary>A set of strictly ascending, non-negative ordinals.</summary>
  public static OrdinalBitmap FromSorted(ReadOnlySpan<int> ordinals)
  {
    var result = new OrdinalBitmap();
    var start = 0;
    while (start < ordinals.Length)
    {
      var first = ordinals[start];
      if (first < 0)
      {
        throw new ArgumentOutOfRangeException(nameof(ordinals), "Ordinals must not be negative.");
      }

      var key = first >> 16;
      var end = start + 1;
      while (end < ordinals.Length && ordinals[end] >> 16 == key)
      {
        if (ordinals[end] <= ordinals[end - 1])
        {
          throw new ArgumentException("Ordinals must be strictly ascending.", nameof(ordinals));
        }

        end++;
      }

      if (end < ordinals.Length && ordinals[end] <= ordinals[end - 1])
      {
        throw new ArgumentException("Ordinals must be strictly ascending.", nameof(ordinals));
      }

      var run = ordinals[start..end];
      Chunk chunk;
      if (run.Length <= ArrayLimit)
      {
        var values = new ushort[run.Length];
        for (var i = 0; i < run.Length; i++)
        {
          values[i] = (ushort)run[i];
        }

        chunk = Chunk.FromArray(values, run.Length);
      }
      else
      {
        var words = new ulong[ChunkWords];
        foreach (var ordinal in run)
        {
          words[(ordinal & 0xFFFF) >> 6] |= 1UL << ordinal;
        }

        chunk = Chunk.FromWords(words, run.Length);
      }

      result.Append((ushort)key, chunk);
      start = end;
    }

    return result;
  }

  /// <summary>A set of ordinals in any order; duplicates are ignored.</summary>
  public static OrdinalBitmap FromUnsorted(IEnumerable<int> ordinals)
  {
    var list = ordinals.ToArray();
    Array.Sort(list);
    var distinct = 0;
    for (var i = 0; i < list.Length; i++)
    {
      if (i == 0 || list[i] != list[i - 1])
      {
        list[distinct++] = list[i];
      }
    }

    return FromSorted(list.AsSpan(0, distinct));
  }

  /// <summary>The set of ordinals whose bits are set in dense words (bit i of word w is ordinal 64w + i).</summary>
  public static OrdinalBitmap FromDense(ReadOnlySpan<ulong> words)
  {
    var result = new OrdinalBitmap();
    for (var chunkStart = 0; chunkStart < words.Length; chunkStart += ChunkWords)
    {
      var length = Math.Min(ChunkWords, words.Length - chunkStart);
      var span = words.Slice(chunkStart, length);
      var cardinality = PopCount(span);
      if (cardinality == 0)
      {
        continue;
      }

      var key = (ushort)(chunkStart / ChunkWords);
      if (cardinality <= ArrayLimit)
      {
        var values = new ushort[cardinality];
        var n = 0;
        for (var w = 0; w < length; w++)
        {
          var word = span[w];
          while (word != 0)
          {
            values[n++] = (ushort)((w << 6) + BitOperations.TrailingZeroCount(word));
            word &= word - 1;
          }
        }

        result.Append(key, Chunk.FromArray(values, cardinality));
      }
      else
      {
        var copy = new ulong[ChunkWords];
        span.CopyTo(copy);
        result.Append(key, Chunk.FromWords(copy, cardinality));
      }
    }

    return result;
  }

  public bool Contains(int ordinal)
  {
    if (ordinal < 0)
    {
      return false;
    }

    var index = FindKey((ushort)(ordinal >> 16));
    return index >= 0 && chunks[index].Contains((ushort)ordinal);
  }

  /// <summary>Adds an ordinal. Returns false when it was already in the set.</summary>
  public bool Add(int ordinal)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    var key = (ushort)(ordinal >> 16);
    var index = FindKey(key);
    if (index < 0)
    {
      Insert(~index, key, Chunk.FromArray(new[] { (ushort)ordinal }, 1));
      return true;
    }

    return chunks[index].Add((ushort)ordinal);
  }

  /// <summary>Removes an ordinal. Returns false when it was not in the set.</summary>
  public bool Remove(int ordinal)
  {
    if (ordinal < 0)
    {
      return false;
    }

    var index = FindKey((ushort)(ordinal >> 16));
    if (index < 0 || !chunks[index].Remove((ushort)ordinal))
    {
      return false;
    }

    if (chunks[index].Cardinality == 0)
    {
      RemoveAt(index);
    }

    return true;
  }

  /// <summary>Removes every ordinal whose bit is set in the dense words. Returns the number removed.</summary>
  public int RemoveAll(ReadOnlySpan<ulong> dense)
  {
    var removed = 0;
    var write = 0;
    for (var i = 0; i < size; i++)
    {
      var chunk = chunks[i];
      var start = keys[i] * ChunkWords;
      if (start < dense.Length)
      {
        var before = chunk.Cardinality;
        chunk.RemoveAll(dense.Slice(start, Math.Min(ChunkWords, dense.Length - start)));
        removed += before - chunk.Cardinality;
      }

      if (chunk.Cardinality > 0)
      {
        keys[write] = keys[i];
        chunks[write] = chunk;
        write++;
      }
    }

    Array.Clear(chunks, write, size - write);
    size = write;
    return removed;
  }

  /// <summary>Adds every ordinal of another set to this one. Dense chunks take the new ordinals in place.</summary>
  public void UnionWith(OrdinalBitmap other)
  {
    if (other.size == 0)
    {
      return;
    }

    if (size == 0)
    {
      CopyFrom(other);
      return;
    }

    for (var j = 0; j < other.size; j++)
    {
      var index = FindKey(other.keys[j]);
      if (index < 0)
      {
        Insert(~index, other.keys[j], other.chunks[j].Clone());
      }
      else
      {
        chunks[index] = Chunk.OrInPlace(chunks[index], other.chunks[j]);
      }
    }
  }

  /// <summary>Sets the bits of every ordinal of this set in the dense words.</summary>
  public void OrInto(Span<ulong> dense)
  {
    for (var i = 0; i < size; i++)
    {
      var start = keys[i] * ChunkWords;
      if (start >= dense.Length)
      {
        break;
      }

      chunks[i].OrInto(dense.Slice(start, Math.Min(ChunkWords, dense.Length - start)));
    }
  }

  /// <summary>Sets the bits of this set's ordinals of one chunk in that chunk's 1,024 dense words.</summary>
  private void OrChunkInto(ushort key, Span<ulong> chunkWords)
  {
    var index = FindKey(key);
    if (index >= 0)
    {
      chunks[index].OrInto(chunkWords);
    }
  }

  /// <summary>Clears the bits of every ordinal of this set in the dense words.</summary>
  public void AndNotInto(Span<ulong> dense)
  {
    for (var i = 0; i < size; i++)
    {
      var start = keys[i] * ChunkWords;
      if (start >= dense.Length)
      {
        break;
      }

      chunks[i].AndNotInto(dense.Slice(start, Math.Min(ChunkWords, dense.Length - start)));
    }
  }

  /// <summary>Clears the bits of every ordinal of the dense words that is not in this set.</summary>
  public void AndInto(Span<ulong> dense)
  {
    var next = 0;
    for (var i = 0; i < size && next < dense.Length; i++)
    {
      var start = keys[i] * ChunkWords;
      if (start >= dense.Length)
      {
        break;
      }

      dense[next..start].Clear();
      var length = Math.Min(ChunkWords, dense.Length - start);
      chunks[i].AndInto(dense.Slice(start, length));
      next = start + length;
    }

    if (next < dense.Length)
    {
      dense[next..].Clear();
    }
  }

  /// <summary>The number of ordinals of this set whose bits are set in the dense words.</summary>
  public int AndCardinality(ReadOnlySpan<ulong> dense)
  {
    var total = 0;
    for (var i = 0; i < size; i++)
    {
      var start = keys[i] * ChunkWords;
      if (start >= dense.Length)
      {
        break;
      }

      total += chunks[i].AndCardinality(dense.Slice(start, Math.Min(ChunkWords, dense.Length - start)));
    }

    return total;
  }

  /// <summary>Writes the ordinals of this set whose bits are set in the dense words, ascending, and returns how many were written.</summary>
  public int CopyIntersectionTo(ReadOnlySpan<ulong> dense, Span<int> destination)
  {
    var n = 0;
    for (var i = 0; i < size; i++)
    {
      var start = keys[i] * ChunkWords;
      if (start >= dense.Length)
      {
        break;
      }

      var high = keys[i] << 16;
      var slice = dense.Slice(start, Math.Min(ChunkWords, dense.Length - start));
      var chunk = chunks[i];
      if (chunk.Words is not null)
      {
        for (var w = 0; w < slice.Length; w++)
        {
          var word = chunk.Words[w] & slice[w];
          while (word != 0)
          {
            destination[n++] = high | (w << 6) | BitOperations.TrailingZeroCount(word);
            word &= word - 1;
          }
        }
      }
      else
      {
        var values = chunk.Values!;
        for (var v = 0; v < chunk.Cardinality; v++)
        {
          var value = values[v];
          var w = value >> 6;
          if (w < slice.Length && (slice[w] & (1UL << value)) != 0)
          {
            destination[n++] = high | value;
          }
        }
      }
    }

    return n;
  }

  public static OrdinalBitmap And(OrdinalBitmap left, OrdinalBitmap right)
  {
    var result = new OrdinalBitmap(Math.Min(left.size, right.size));
    int i = 0, j = 0;
    while (i < left.size && j < right.size)
    {
      if (left.keys[i] < right.keys[j])
      {
        i++;
      }
      else if (right.keys[j] < left.keys[i])
      {
        j++;
      }
      else
      {
        var chunk = Chunk.And(left.chunks[i], right.chunks[j]);
        if (chunk is not null)
        {
          result.Append(left.keys[i], chunk);
        }

        i++;
        j++;
      }
    }

    return result;
  }

  public static OrdinalBitmap Or(OrdinalBitmap left, OrdinalBitmap right)
  {
    var result = new OrdinalBitmap(left.size + right.size);
    int i = 0, j = 0;
    while (i < left.size || j < right.size)
    {
      if (j >= right.size || (i < left.size && left.keys[i] < right.keys[j]))
      {
        result.Append(left.keys[i], left.chunks[i].Clone());
        i++;
      }
      else if (i >= left.size || right.keys[j] < left.keys[i])
      {
        result.Append(right.keys[j], right.chunks[j].Clone());
        j++;
      }
      else
      {
        result.Append(left.keys[i], Chunk.Or(left.chunks[i], right.chunks[j]));
        i++;
        j++;
      }
    }

    return result;
  }

  /// <summary>The ordinals of the left set that are not in the right set.</summary>
  public static OrdinalBitmap AndNot(OrdinalBitmap left, OrdinalBitmap right)
  {
    var result = new OrdinalBitmap(left.size);
    int i = 0, j = 0;
    while (i < left.size)
    {
      if (j >= right.size || left.keys[i] < right.keys[j])
      {
        result.Append(left.keys[i], left.chunks[i].Clone());
        i++;
      }
      else if (right.keys[j] < left.keys[i])
      {
        j++;
      }
      else
      {
        var chunk = Chunk.AndNot(left.chunks[i], right.chunks[j]);
        if (chunk is not null)
        {
          result.Append(left.keys[i], chunk);
        }

        i++;
        j++;
      }
    }

    return result;
  }

  public static int AndCardinality(OrdinalBitmap left, OrdinalBitmap right)
  {
    var total = 0;
    int i = 0, j = 0;
    while (i < left.size && j < right.size)
    {
      if (left.keys[i] < right.keys[j])
      {
        i++;
      }
      else if (right.keys[j] < left.keys[i])
      {
        j++;
      }
      else
      {
        total += Chunk.AndCardinality(left.chunks[i], right.chunks[j]);
        i++;
        j++;
      }
    }

    return total;
  }

  /// <summary>The union of many sets, built in dense words and compressed once; many large sets split the work by chunk across cores.</summary>
  public static OrdinalBitmap Union(IReadOnlyList<OrdinalBitmap> sets)
  {
    if (sets.Count == 0)
    {
      return new OrdinalBitmap();
    }

    if (sets.Count == 1)
    {
      return sets[0].Clone();
    }

    var wordCount = 0;
    foreach (var set in sets)
    {
      wordCount = Math.Max(wordCount, set.DenseWordCount);
    }

    var dense = new ulong[wordCount];
    var chunkCount = wordCount / ChunkWords;
    if (sets.Count >= 64 && chunkCount >= 4)
    {
      Parallel.For(0, chunkCount, chunk =>
      {
        var slice = dense.AsSpan(chunk * ChunkWords, ChunkWords);
        foreach (var set in sets)
        {
          set.OrChunkInto((ushort)chunk, slice);
        }
      });
    }
    else
    {
      foreach (var set in sets)
      {
        set.OrInto(dense);
      }
    }

    return FromDense(dense);
  }

  public OrdinalBitmap Clone()
  {
    var copy = new OrdinalBitmap(size);
    for (var i = 0; i < size; i++)
    {
      copy.Append(keys[i], chunks[i].Clone());
    }

    return copy;
  }

  /// <summary>Writes the ordinals in ascending order and returns how many were written.</summary>
  public int CopyTo(Span<int> destination)
  {
    var n = 0;
    for (var i = 0; i < size; i++)
    {
      n += chunks[i].CopyTo(keys[i] << 16, destination[n..]);
    }

    return n;
  }

  public int[] ToArray()
  {
    var result = new int[Cardinality];
    CopyTo(result);
    return result;
  }

  /// <summary>The number of bytes <see cref="Serialize"/> writes.</summary>
  public int SerializedLength
  {
    get
    {
      var length = 1 + 4;
      for (var i = 0; i < size; i++)
      {
        length += 2 + 1 + 4 + (chunks[i].Words is not null ? ChunkWords * 8 : chunks[i].Cardinality * 2);
      }

      return length;
    }
  }

  /// <summary>
  /// Writes the set as bytes: a format byte, the chunk count, then per chunk its key, its kind,
  /// its cardinality and its values (two bytes per value) or its 1,024 words, all little-endian.
  /// </summary>
  public byte[] Serialize()
  {
    var buffer = new byte[SerializedLength];
    var span = buffer.AsSpan();
    span[0] = SerializationFormat;
    BinaryPrimitives.WriteInt32LittleEndian(span[1..], size);
    var offset = 5;
    for (var i = 0; i < size; i++)
    {
      var chunk = chunks[i];
      BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], keys[i]);
      span[offset + 2] = chunk.Words is not null ? BitmapKind : ArrayKind;
      BinaryPrimitives.WriteInt32LittleEndian(span[(offset + 3)..], chunk.Cardinality);
      offset += 7;
      if (chunk.Words is not null)
      {
        var bytes = MemoryMarshal.AsBytes(chunk.Words.AsSpan());
        if (BitConverter.IsLittleEndian)
        {
          bytes.CopyTo(span[offset..]);
        }
        else
        {
          for (var w = 0; w < ChunkWords; w++)
          {
            BinaryPrimitives.WriteUInt64LittleEndian(span[(offset + w * 8)..], chunk.Words[w]);
          }
        }

        offset += ChunkWords * 8;
      }
      else
      {
        var values = chunk.Values.AsSpan(0, chunk.Cardinality);
        if (BitConverter.IsLittleEndian)
        {
          MemoryMarshal.AsBytes(values).CopyTo(span[offset..]);
        }
        else
        {
          for (var v = 0; v < values.Length; v++)
          {
            BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + v * 2)..], values[v]);
          }
        }

        offset += values.Length * 2;
      }
    }

    return buffer;
  }

  public static OrdinalBitmap Deserialize(ReadOnlySpan<byte> bytes)
  {
    if (bytes.Length < 5 || bytes[0] != SerializationFormat)
    {
      throw new FormatException("The bytes are not an ordinal bitmap of a known format.");
    }

    var count = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
    if (count < 0 || count > ushort.MaxValue + 1)
    {
      throw new FormatException("The ordinal bitmap has an impossible chunk count.");
    }

    var result = new OrdinalBitmap(count);
    var offset = 5;
    var previousKey = -1;
    for (var i = 0; i < count; i++)
    {
      if (offset + 7 > bytes.Length)
      {
        throw new FormatException("The ordinal bitmap ends inside a chunk header.");
      }

      var key = BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
      var kind = bytes[offset + 2];
      var cardinality = BinaryPrimitives.ReadInt32LittleEndian(bytes[(offset + 3)..]);
      offset += 7;
      if (key <= previousKey)
      {
        throw new FormatException("The ordinal bitmap chunks are not in ascending order.");
      }

      previousKey = key;
      if (kind == BitmapKind)
      {
        if (offset + ChunkWords * 8 > bytes.Length || cardinality <= ArrayLimit || cardinality > ChunkSize)
        {
          throw new FormatException("The ordinal bitmap has a malformed dense chunk.");
        }

        var words = new ulong[ChunkWords];
        var source = bytes.Slice(offset, ChunkWords * 8);
        if (BitConverter.IsLittleEndian)
        {
          source.CopyTo(MemoryMarshal.AsBytes(words.AsSpan()));
        }
        else
        {
          for (var w = 0; w < ChunkWords; w++)
          {
            words[w] = BinaryPrimitives.ReadUInt64LittleEndian(source[(w * 8)..]);
          }
        }

        if (PopCount(words) != cardinality)
        {
          throw new FormatException("The ordinal bitmap has a dense chunk whose cardinality does not match its bits.");
        }

        offset += ChunkWords * 8;
        result.Append(key, Chunk.FromWords(words, cardinality));
      }
      else if (kind == ArrayKind)
      {
        if (cardinality < 1 || cardinality > ArrayLimit || offset + cardinality * 2 > bytes.Length)
        {
          throw new FormatException("The ordinal bitmap has a malformed sparse chunk.");
        }

        var values = new ushort[cardinality];
        var source = bytes.Slice(offset, cardinality * 2);
        if (BitConverter.IsLittleEndian)
        {
          source.CopyTo(MemoryMarshal.AsBytes(values.AsSpan()));
        }
        else
        {
          for (var v = 0; v < cardinality; v++)
          {
            values[v] = BinaryPrimitives.ReadUInt16LittleEndian(source[(v * 2)..]);
          }
        }

        for (var v = 1; v < cardinality; v++)
        {
          if (values[v] <= values[v - 1])
          {
            throw new FormatException("The ordinal bitmap has a sparse chunk that is not strictly ascending.");
          }
        }

        offset += cardinality * 2;
        result.Append(key, Chunk.FromArray(values, cardinality));
      }
      else
      {
        throw new FormatException("The ordinal bitmap has a chunk of an unknown kind.");
      }
    }

    if (offset != bytes.Length)
    {
      throw new FormatException("The ordinal bitmap has bytes after its last chunk.");
    }

    return result;
  }

  public bool Equals(OrdinalBitmap? other)
  {
    if (other is null || other.size != size)
    {
      return false;
    }

    for (var i = 0; i < size; i++)
    {
      if (keys[i] != other.keys[i] || !chunks[i].SameValues(other.chunks[i]))
      {
        return false;
      }
    }

    return true;
  }

  public override bool Equals(object? obj) => obj is OrdinalBitmap other && Equals(other);

  public override int GetHashCode() => HashCode.Combine(size, Cardinality);

  internal static int PopCount(ReadOnlySpan<ulong> words)
  {
    var total = 0;
    foreach (var word in words)
    {
      total += BitOperations.PopCount(word);
    }

    return total;
  }

  private void CopyFrom(OrdinalBitmap other)
  {
    keys = new ushort[other.size];
    chunks = new Chunk[other.size];
    size = 0;
    for (var i = 0; i < other.size; i++)
    {
      Append(other.keys[i], other.chunks[i].Clone());
    }
  }

  private int FindKey(ushort key)
  {
    int low = 0, high = size - 1;
    while (low <= high)
    {
      var middle = (low + high) >>> 1;
      var value = keys[middle];
      if (value < key)
      {
        low = middle + 1;
      }
      else if (value > key)
      {
        high = middle - 1;
      }
      else
      {
        return middle;
      }
    }

    return ~low;
  }

  private void Append(ushort key, Chunk chunk)
  {
    EnsureCapacity(size + 1);
    keys[size] = key;
    chunks[size] = chunk;
    size++;
  }

  private void Insert(int index, ushort key, Chunk chunk)
  {
    EnsureCapacity(size + 1);
    Array.Copy(keys, index, keys, index + 1, size - index);
    Array.Copy(chunks, index, chunks, index + 1, size - index);
    keys[index] = key;
    chunks[index] = chunk;
    size++;
  }

  private void RemoveAt(int index)
  {
    Array.Copy(keys, index + 1, keys, index, size - index - 1);
    Array.Copy(chunks, index + 1, chunks, index, size - index - 1);
    size--;
    chunks[size] = null!;
  }

  private void EnsureCapacity(int capacity)
  {
    if (keys.Length >= capacity)
    {
      return;
    }

    var next = Math.Max(capacity, Math.Max(4, keys.Length * 2));
    Array.Resize(ref keys, next);
    Array.Resize(ref chunks, next);
  }

  /// <summary>
  /// The low 16 bits of the ordinals of one chunk: a sorted array of at most <see cref="ArrayLimit"/>
  /// values, or 1,024 words once it holds more. Every operation leaves a chunk in that canonical form.
  /// </summary>
  private sealed class Chunk
  {
    public ushort[]? Values;
    public ulong[]? Words;
    public int Cardinality;

    public static Chunk FromArray(ushort[] values, int cardinality) => new() { Values = values, Cardinality = cardinality };

    public static Chunk FromWords(ulong[] words, int cardinality) => new() { Words = words, Cardinality = cardinality };

    public Chunk Clone() => Words is not null
        ? FromWords((ulong[])Words.Clone(), Cardinality)
        : FromArray(Values.AsSpan(0, Cardinality).ToArray(), Cardinality);

    public bool Contains(ushort value) => Words is not null
        ? (Words[value >> 6] & (1UL << value)) != 0
        : Values.AsSpan(0, Cardinality).BinarySearch(value) >= 0;

    public bool Add(ushort value)
    {
      if (Words is not null)
      {
        ref var word = ref Words[value >> 6];
        var bit = 1UL << value;
        if ((word & bit) != 0)
        {
          return false;
        }

        word |= bit;
        Cardinality++;
        return true;
      }

      var index = Values.AsSpan(0, Cardinality).BinarySearch(value);
      if (index >= 0)
      {
        return false;
      }

      index = ~index;
      if (Cardinality == ArrayLimit)
      {
        var words = new ulong[ChunkWords];
        foreach (var existing in Values!)
        {
          words[existing >> 6] |= 1UL << existing;
        }

        words[value >> 6] |= 1UL << value;
        Values = null;
        Words = words;
        Cardinality++;
        return true;
      }

      if (Cardinality == Values!.Length)
      {
        var grown = new ushort[Math.Min(ArrayLimit, Math.Max(4, Cardinality * 2))];
        Array.Copy(Values, grown, Cardinality);
        Values = grown;
      }

      Array.Copy(Values, index, Values, index + 1, Cardinality - index);
      Values[index] = value;
      Cardinality++;
      return true;
    }

    public bool Remove(ushort value)
    {
      if (Words is not null)
      {
        ref var word = ref Words[value >> 6];
        var bit = 1UL << value;
        if ((word & bit) == 0)
        {
          return false;
        }

        word &= ~bit;
        Cardinality--;
        if (Cardinality <= ArrayLimit)
        {
          ToArrayForm();
        }

        return true;
      }

      var index = Values.AsSpan(0, Cardinality).BinarySearch(value);
      if (index < 0)
      {
        return false;
      }

      Array.Copy(Values!, index + 1, Values!, index, Cardinality - index - 1);
      Cardinality--;
      return true;
    }

    public void RemoveAll(ReadOnlySpan<ulong> dense)
    {
      if (Words is not null)
      {
        for (var w = 0; w < dense.Length; w++)
        {
          Words[w] &= ~dense[w];
        }

        Cardinality = PopCount(Words);
        if (Cardinality <= ArrayLimit)
        {
          ToArrayForm();
        }

        return;
      }

      var values = Values!;
      var kept = 0;
      for (var v = 0; v < Cardinality; v++)
      {
        var value = values[v];
        var w = value >> 6;
        if (w >= dense.Length || (dense[w] & (1UL << value)) == 0)
        {
          values[kept++] = value;
        }
      }

      Cardinality = kept;
    }

    public void OrInto(Span<ulong> dense)
    {
      if (Words is not null)
      {
        var length = Math.Min(dense.Length, ChunkWords);
        OrWords(dense[..length], Words.AsSpan(0, length));
        return;
      }

      var values = Values!;
      for (var v = 0; v < Cardinality; v++)
      {
        var value = values[v];
        var w = value >> 6;
        if (w < dense.Length)
        {
          dense[w] |= 1UL << value;
        }
      }
    }

    public void AndNotInto(Span<ulong> dense)
    {
      if (Words is not null)
      {
        var length = Math.Min(dense.Length, ChunkWords);
        for (var w = 0; w < length; w++)
        {
          dense[w] &= ~Words[w];
        }

        return;
      }

      var values = Values!;
      for (var v = 0; v < Cardinality; v++)
      {
        var value = values[v];
        var w = value >> 6;
        if (w < dense.Length)
        {
          dense[w] &= ~(1UL << value);
        }
      }
    }

    public void AndInto(Span<ulong> dense)
    {
      if (Words is not null)
      {
        for (var w = 0; w < dense.Length; w++)
        {
          dense[w] &= Words[w];
        }

        return;
      }

      Span<ulong> mask = stackalloc ulong[ChunkWords];
      mask.Clear();
      var values = Values!;
      for (var v = 0; v < Cardinality; v++)
      {
        mask[values[v] >> 6] |= 1UL << values[v];
      }

      for (var w = 0; w < dense.Length; w++)
      {
        dense[w] &= mask[w];
      }
    }

    public int AndCardinality(ReadOnlySpan<ulong> dense)
    {
      if (Words is not null)
      {
        var length = Math.Min(dense.Length, ChunkWords);
        var total = 0;
        for (var w = 0; w < length; w++)
        {
          total += BitOperations.PopCount(Words[w] & dense[w]);
        }

        return total;
      }

      var count = 0;
      var values = Values!;
      for (var v = 0; v < Cardinality; v++)
      {
        var value = values[v];
        var w = value >> 6;
        if (w < dense.Length)
        {
          count += (int)((dense[w] >> value) & 1UL);
        }
      }

      return count;
    }

    public int CopyTo(int high, Span<int> destination)
    {
      if (Words is null)
      {
        var values = Values!;
        for (var v = 0; v < Cardinality; v++)
        {
          destination[v] = high | values[v];
        }

        return Cardinality;
      }

      var n = 0;
      for (var w = 0; w < ChunkWords; w++)
      {
        var word = Words[w];
        while (word != 0)
        {
          destination[n++] = high | (w << 6) | BitOperations.TrailingZeroCount(word);
          word &= word - 1;
        }
      }

      return n;
    }

    public bool SameValues(Chunk other)
    {
      if (Cardinality != other.Cardinality)
      {
        return false;
      }

      if (Words is not null && other.Words is not null)
      {
        return Words.AsSpan().SequenceEqual(other.Words);
      }

      if (Words is null && other.Words is null)
      {
        return Values.AsSpan(0, Cardinality).SequenceEqual(other.Values.AsSpan(0, other.Cardinality));
      }

      var array = Words is null ? this : other;
      var bitmap = Words is null ? other : this;
      for (var v = 0; v < array.Cardinality; v++)
      {
        if (!bitmap.Contains(array.Values![v]))
        {
          return false;
        }
      }

      return true;
    }

    public static Chunk? And(Chunk left, Chunk right)
    {
      if (left.Words is not null && right.Words is not null)
      {
        var words = new ulong[ChunkWords];
        var count = 0;
        for (var w = 0; w < ChunkWords; w++)
        {
          var word = left.Words[w] & right.Words[w];
          words[w] = word;
          count += BitOperations.PopCount(word);
        }

        return FromWordsCanonical(words, count);
      }

      if (left.Words is null && right.Words is null)
      {
        var a = left.Values.AsSpan(0, left.Cardinality);
        var b = right.Values.AsSpan(0, right.Cardinality);
        var buffer = new ushort[Math.Min(a.Length, b.Length)];
        var count = IntersectArrays(a, b, buffer);
        return count == 0 ? null : FromArray(buffer, count);
      }

      var array = left.Words is null ? left : right;
      var bitmap = left.Words is null ? right : left;
      var kept = new ushort[array.Cardinality];
      var n = 0;
      for (var v = 0; v < array.Cardinality; v++)
      {
        var value = array.Values![v];
        if ((bitmap.Words![value >> 6] & (1UL << value)) != 0)
        {
          kept[n++] = value;
        }
      }

      return n == 0 ? null : FromArray(kept, n);
    }

    /// <summary>The union of two chunks, written into the target when it is dense; otherwise a new chunk.</summary>
    public static Chunk OrInPlace(Chunk target, Chunk source)
    {
      if (target.Words is null)
      {
        return Or(target, source);
      }

      if (source.Words is not null)
      {
        OrWords(target.Words, source.Words);
        target.Cardinality = PopCount(target.Words);
        return target;
      }

      var values = source.Values!;
      for (var v = 0; v < source.Cardinality; v++)
      {
        var value = values[v];
        ref var word = ref target.Words[value >> 6];
        var bit = 1UL << value;
        if ((word & bit) == 0)
        {
          word |= bit;
          target.Cardinality++;
        }
      }

      return target;
    }

    public static Chunk Or(Chunk left, Chunk right)
    {
      if (left.Words is not null && right.Words is not null)
      {
        var words = new ulong[ChunkWords];
        var count = 0;
        for (var w = 0; w < ChunkWords; w++)
        {
          var word = left.Words[w] | right.Words[w];
          words[w] = word;
          count += BitOperations.PopCount(word);
        }

        return FromWords(words, count);
      }

      if (left.Words is null && right.Words is null && left.Cardinality + right.Cardinality <= ArrayLimit)
      {
        var buffer = new ushort[left.Cardinality + right.Cardinality];
        var count = UnionArrays(left.Values.AsSpan(0, left.Cardinality), right.Values.AsSpan(0, right.Cardinality), buffer);
        return FromArray(buffer, count);
      }

      var result = new ulong[ChunkWords];
      foreach (var source in new[] { left, right })
      {
        if (source.Words is not null)
        {
          OrWords(result, source.Words);
        }
        else
        {
          for (var v = 0; v < source.Cardinality; v++)
          {
            var value = source.Values![v];
            result[value >> 6] |= 1UL << value;
          }
        }
      }

      return FromWordsCanonical(result, PopCount(result))!;
    }

    public static Chunk? AndNot(Chunk left, Chunk right)
    {
      if (left.Words is not null)
      {
        var words = (ulong[])left.Words.Clone();
        if (right.Words is not null)
        {
          for (var w = 0; w < ChunkWords; w++)
          {
            words[w] &= ~right.Words[w];
          }
        }
        else
        {
          for (var v = 0; v < right.Cardinality; v++)
          {
            var value = right.Values![v];
            words[value >> 6] &= ~(1UL << value);
          }
        }

        return FromWordsCanonical(words, PopCount(words));
      }

      var kept = new ushort[left.Cardinality];
      var n = 0;
      if (right.Words is not null)
      {
        for (var v = 0; v < left.Cardinality; v++)
        {
          var value = left.Values![v];
          if ((right.Words[value >> 6] & (1UL << value)) == 0)
          {
            kept[n++] = value;
          }
        }
      }
      else
      {
        n = DifferenceArrays(left.Values.AsSpan(0, left.Cardinality), right.Values.AsSpan(0, right.Cardinality), kept);
      }

      return n == 0 ? null : FromArray(kept, n);
    }

    public static int AndCardinality(Chunk left, Chunk right)
    {
      if (left.Words is not null && right.Words is not null)
      {
        var total = 0;
        for (var w = 0; w < ChunkWords; w++)
        {
          total += BitOperations.PopCount(left.Words[w] & right.Words[w]);
        }

        return total;
      }

      if (left.Words is null && right.Words is null)
      {
        return CountIntersection(left.Values.AsSpan(0, left.Cardinality), right.Values.AsSpan(0, right.Cardinality));
      }

      var array = left.Words is null ? left : right;
      var bitmap = left.Words is null ? right : left;
      var count = 0;
      for (var v = 0; v < array.Cardinality; v++)
      {
        var value = array.Values![v];
        count += (int)((bitmap.Words![value >> 6] >> value) & 1UL);
      }

      return count;
    }

    private static Chunk? FromWordsCanonical(ulong[] words, int cardinality)
    {
      if (cardinality == 0)
      {
        return null;
      }

      var chunk = FromWords(words, cardinality);
      if (cardinality <= ArrayLimit)
      {
        chunk.ToArrayForm();
      }

      return chunk;
    }

    private void ToArrayForm()
    {
      var values = new ushort[Math.Max(Cardinality, 1)];
      var n = 0;
      for (var w = 0; w < ChunkWords; w++)
      {
        var word = Words![w];
        while (word != 0)
        {
          values[n++] = (ushort)((w << 6) + BitOperations.TrailingZeroCount(word));
          word &= word - 1;
        }
      }

      Values = values;
      Words = null;
    }

    private static void OrWords(Span<ulong> target, ReadOnlySpan<ulong> source)
    {
      var i = 0;
      if (Vector.IsHardwareAccelerated)
      {
        var width = Vector<ulong>.Count;
        for (; i + width <= target.Length; i += width)
        {
          var merged = new Vector<ulong>(target[i..]) | new Vector<ulong>(source[i..]);
          merged.CopyTo(target[i..]);
        }
      }

      for (; i < target.Length; i++)
      {
        target[i] |= source[i];
      }
    }

    private static int IntersectArrays(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, Span<ushort> destination)
    {
      if (a.Length > b.Length)
      {
        var swap = a;
        a = b;
        b = swap;
      }

      var n = 0;
      if (a.Length * 32 < b.Length)
      {
        // Galloping: look each value of the short array up in the rest of the long one.
        var from = 0;
        foreach (var value in a)
        {
          var index = b[from..].BinarySearch(value);
          if (index >= 0)
          {
            destination[n++] = value;
            from += index + 1;
          }
          else
          {
            from += ~index;
          }

          if (from >= b.Length)
          {
            break;
          }
        }

        return n;
      }

      int i = 0, j = 0;
      while (i < a.Length && j < b.Length)
      {
        if (a[i] < b[j])
        {
          i++;
        }
        else if (b[j] < a[i])
        {
          j++;
        }
        else
        {
          destination[n++] = a[i];
          i++;
          j++;
        }
      }

      return n;
    }

    private static int CountIntersection(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b)
    {
      if (a.Length > b.Length)
      {
        var swap = a;
        a = b;
        b = swap;
      }

      var n = 0;
      if (a.Length * 32 < b.Length)
      {
        var from = 0;
        foreach (var value in a)
        {
          var index = b[from..].BinarySearch(value);
          if (index >= 0)
          {
            n++;
            from += index + 1;
          }
          else
          {
            from += ~index;
          }

          if (from >= b.Length)
          {
            break;
          }
        }

        return n;
      }

      int i = 0, j = 0;
      while (i < a.Length && j < b.Length)
      {
        if (a[i] < b[j])
        {
          i++;
        }
        else if (b[j] < a[i])
        {
          j++;
        }
        else
        {
          n++;
          i++;
          j++;
        }
      }

      return n;
    }

    private static int UnionArrays(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, Span<ushort> destination)
    {
      int i = 0, j = 0, n = 0;
      while (i < a.Length && j < b.Length)
      {
        if (a[i] < b[j])
        {
          destination[n++] = a[i++];
        }
        else if (b[j] < a[i])
        {
          destination[n++] = b[j++];
        }
        else
        {
          destination[n++] = a[i];
          i++;
          j++;
        }
      }

      while (i < a.Length)
      {
        destination[n++] = a[i++];
      }

      while (j < b.Length)
      {
        destination[n++] = b[j++];
      }

      return n;
    }

    private static int DifferenceArrays(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, Span<ushort> destination)
    {
      int i = 0, j = 0, n = 0;
      while (i < a.Length)
      {
        if (j >= b.Length || a[i] < b[j])
        {
          destination[n++] = a[i++];
        }
        else if (b[j] < a[i])
        {
          j++;
        }
        else
        {
          i++;
          j++;
        }
      }

      return n;
    }
  }
}
