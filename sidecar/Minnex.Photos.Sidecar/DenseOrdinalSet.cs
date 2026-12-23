// A set of minnex item ordinals as one bit per ordinal of the library. The query engine builds its
// scope, the pass set of each dimension and the prefix and suffix intersections of cascading
// counts in this form: at a million minnex items a set is 128 KB and an intersection is a few
// thousand vector operations, whatever the sets hold.

namespace Minnex.Photos.Sidecar;

using System.Numerics;

/// <summary>A set of minnex item ordinals, one bit per ordinal, sized to whole bitmap chunks.</summary>
internal sealed class DenseOrdinalSet
{
  public DenseOrdinalSet(int wordCount)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(wordCount);
    Words = new ulong[wordCount];
  }

  private DenseOrdinalSet(ulong[] words) => Words = words;

  /// <summary>Bit i of word w is ordinal 64w + i.</summary>
  public ulong[] Words { get; }

  /// <summary>The number of words that cover ordinals below <paramref name="ordinalLimit"/>, in whole chunks.</summary>
  public static int WordCountFor(int ordinalLimit)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinalLimit);
    var chunks = (int)(((long)ordinalLimit + OrdinalBitmap.ChunkSize - 1) / OrdinalBitmap.ChunkSize);
    return chunks * OrdinalBitmap.ChunkWords;
  }

  public static DenseOrdinalSet From(OrdinalBitmap bitmap, int wordCount)
  {
    var set = new DenseOrdinalSet(wordCount);
    bitmap.OrInto(set.Words);
    return set;
  }

  public bool Contains(int ordinal) =>
      ordinal >= 0 && (ordinal >> 6) < Words.Length && (Words[ordinal >> 6] & (1UL << ordinal)) != 0;

  public void Add(int ordinal) => Words[ordinal >> 6] |= 1UL << ordinal;

  public void Remove(int ordinal) => Words[ordinal >> 6] &= ~(1UL << ordinal);

  public int Count() => OrdinalBitmap.PopCount(Words);

  public DenseOrdinalSet Clone() => new((ulong[])Words.Clone());

  public void Clear() => Array.Clear(Words);

  public void Fill() => Array.Fill(Words, ulong.MaxValue);

  /// <summary>Keeps the ordinals that are also in the other set.</summary>
  public void IntersectWith(DenseOrdinalSet other)
  {
    RequireSameSize(other);
    var target = Words.AsSpan();
    var source = other.Words.AsSpan();
    var i = 0;
    if (Vector.IsHardwareAccelerated)
    {
      var width = Vector<ulong>.Count;
      for (; i + width <= target.Length; i += width)
      {
        (new Vector<ulong>(target[i..]) & new Vector<ulong>(source[i..])).CopyTo(target[i..]);
      }
    }

    for (; i < target.Length; i++)
    {
      target[i] &= source[i];
    }
  }

  /// <summary>Adds the ordinals of the other set.</summary>
  public void UnionWith(DenseOrdinalSet other)
  {
    RequireSameSize(other);
    var target = Words.AsSpan();
    var source = other.Words.AsSpan();
    var i = 0;
    if (Vector.IsHardwareAccelerated)
    {
      var width = Vector<ulong>.Count;
      for (; i + width <= target.Length; i += width)
      {
        (new Vector<ulong>(target[i..]) | new Vector<ulong>(source[i..])).CopyTo(target[i..]);
      }
    }

    for (; i < target.Length; i++)
    {
      target[i] |= source[i];
    }
  }

  /// <summary>Removes the ordinals of the other set.</summary>
  public void ExceptWith(DenseOrdinalSet other)
  {
    RequireSameSize(other);
    var target = Words.AsSpan();
    var source = other.Words.AsSpan();
    var i = 0;
    if (Vector.IsHardwareAccelerated)
    {
      var width = Vector<ulong>.Count;
      for (; i + width <= target.Length; i += width)
      {
        Vector.AndNot(new Vector<ulong>(target[i..]), new Vector<ulong>(source[i..])).CopyTo(target[i..]);
      }
    }

    for (; i < target.Length; i++)
    {
      target[i] &= ~source[i];
    }
  }

  public void IntersectWith(OrdinalBitmap bitmap) => bitmap.AndInto(Words);

  public void UnionWith(OrdinalBitmap bitmap) => bitmap.OrInto(Words);

  public void ExceptWith(OrdinalBitmap bitmap) => bitmap.AndNotInto(Words);

  /// <summary>The number of ordinals in both sets.</summary>
  public int CountIntersection(DenseOrdinalSet other)
  {
    RequireSameSize(other);
    var total = 0;
    var left = Words;
    var right = other.Words;
    for (var i = 0; i < left.Length; i++)
    {
      total += BitOperations.PopCount(left[i] & right[i]);
    }

    return total;
  }

  public OrdinalBitmap ToBitmap() => OrdinalBitmap.FromDense(Words);

  /// <summary>Writes the ordinals in ascending order and returns how many were written.</summary>
  public int CopyTo(Span<int> destination)
  {
    var n = 0;
    for (var w = 0; w < Words.Length; w++)
    {
      var word = Words[w];
      while (word != 0)
      {
        destination[n++] = (w << 6) | BitOperations.TrailingZeroCount(word);
        word &= word - 1;
      }
    }

    return n;
  }

  public int[] ToArray()
  {
    var result = new int[Count()];
    CopyTo(result);
    return result;
  }

  private void RequireSameSize(DenseOrdinalSet other)
  {
    if (other.Words.Length != Words.Length)
    {
      throw new ArgumentException("Dense ordinal sets of one query must have the same size.", nameof(other));
    }
  }
}
