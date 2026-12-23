using Minnex.Photos.Sidecar;

internal static class OrdinalBitmapTests
{
  /// <summary>An ordinal near the top of the range a library can use.</summary>
  private const int FarOrdinal = (1 << 30) - 1;

  public static void Run()
  {
    KeepsSparseChunksAsArraysAndDenseChunksAsBitmaps();
    SetOperationsMatchAReferenceSetForEveryContainerPair();
    AddAndRemoveCrossTheArrayLimitBothWays();
    RemoveAllAndUnionWithMatchAReferenceSet();
    DenseWordOperationsMatchAReferenceSet();
    UnionOfManySetsMatchesAReferenceSet();
    SerializationRoundTripsEveryShape();
    DeserializationRejectsMalformedBytes();
    DenseOrdinalSetOperationsMatchAReferenceSet();
  }

  private static void KeepsSparseChunksAsArraysAndDenseChunksAsBitmaps()
  {
    var atLimit = OrdinalBitmap.FromSorted(Enumerable.Range(0, OrdinalBitmap.ArrayLimit).Select(i => i * 3).ToArray());
    var overLimit = OrdinalBitmap.FromSorted(Enumerable.Range(0, OrdinalBitmap.ArrayLimit + 1).Select(i => i * 3).ToArray());
    Require(ChunkKinds(atLimit).SequenceEqual(new byte[] { 0 }), "A chunk of 4,096 ordinals should stay a sorted array.");
    Require(ChunkKinds(overLimit).SequenceEqual(new byte[] { 1 }), "A chunk of 4,097 ordinals should become a bitmap.");

    // Removing one ordinal from a bitmap chunk of 4,097 brings it back to an array.
    overLimit.Remove(0);
    Require(ChunkKinds(overLimit).SequenceEqual(new byte[] { 0 }), "A bitmap chunk that drops to 4,096 ordinals should become an array again.");
    overLimit.Add(0);
    Require(ChunkKinds(overLimit).SequenceEqual(new byte[] { 1 }), "An array chunk that grows past 4,096 ordinals should become a bitmap again.");

    // An intersection of two dense chunks that leaves few ordinals is stored as an array.
    var evens = OrdinalBitmap.FromSorted(Enumerable.Range(0, 65536).Select(i => i * 2).ToArray());
    var odds = OrdinalBitmap.FromSorted(Enumerable.Range(0, 65536).Select(i => i * 2 + 1).ToArray());
    var none = OrdinalBitmap.And(evens, odds);
    Require(none.IsEmpty && none.Cardinality == 0, "Evens and odds should not intersect.");
    var oddsAndSixteenths = OrdinalBitmap.FromUnsorted(Enumerable.Range(0, 65536).Select(i => i * 2 + 1).Concat(Enumerable.Range(0, 8192).Select(i => i * 16)));
    Require(ChunkKinds(evens).All(kind => kind == 1) && ChunkKinds(oddsAndSixteenths).All(kind => kind == 1), "Both inputs should be dense chunks.");
    var few = OrdinalBitmap.And(evens, oddsAndSixteenths);
    Require(ChunkKinds(few).SequenceEqual(new byte[] { 0, 0 }) && few.Cardinality == 8192, "A dense intersection that leaves 4,096 ordinals per chunk should be stored as arrays.");
  }

  private static void SetOperationsMatchAReferenceSetForEveryContainerPair()
  {
    var random = new Random(20260929);
    var shapes = Shapes(random);
    foreach (var (leftName, left) in shapes)
    {
      foreach (var (rightName, right) in shapes)
      {
        var a = OrdinalBitmap.FromSorted(left);
        var b = OrdinalBitmap.FromSorted(right);
        var leftSet = new HashSet<int>(left);
        var expectedAnd = left.Where(right.Contains).ToArray();
        var expectedOr = left.Union(right).OrderBy(value => value).ToArray();
        var expectedAndNot = left.Where(value => !right.Contains(value)).ToArray();
        var label = $"{leftName} with {rightName}";

        Require(OrdinalBitmap.And(a, b).ToArray().SequenceEqual(expectedAnd), $"AND of {label} should match the reference.");
        Require(OrdinalBitmap.Or(a, b).ToArray().SequenceEqual(expectedOr), $"OR of {label} should match the reference.");
        Require(OrdinalBitmap.AndNot(a, b).ToArray().SequenceEqual(expectedAndNot), $"AND NOT of {label} should match the reference.");
        Require(OrdinalBitmap.AndCardinality(a, b) == expectedAnd.Length, $"AND cardinality of {label} should match the reference.");
        Require(OrdinalBitmap.And(a, b).Cardinality == expectedAnd.Length, $"The cardinality of the AND of {label} should be kept.");
        Require(OrdinalBitmap.Or(a, b).Cardinality == expectedOr.Length, $"The cardinality of the OR of {label} should be kept.");
        Require(a.ToArray().SequenceEqual(left) && b.ToArray().SequenceEqual(right), $"Operations on {label} must not change their inputs.");
        Require(OrdinalBitmap.And(a, b).Equals(OrdinalBitmap.FromSorted(expectedAnd)), $"The AND of {label} should equal the set built from the reference.");

        foreach (var probe in right.Take(50).Concat(left.Take(50)).Append(-1).Append(int.MaxValue))
        {
          Require(a.Contains(probe) == leftSet.Contains(probe), $"Contains({probe}) on {leftName} should match the reference.");
        }
      }
    }
  }

  private static void AddAndRemoveCrossTheArrayLimitBothWays()
  {
    var random = new Random(7);
    var bitmap = new OrdinalBitmap();
    var reference = new HashSet<int>();
    for (var step = 0; step < 60000; step++)
    {
      // Grow a chunk past the array limit, then shrink it below again, with values in two chunks.
      var growing = step < 30000;
      var ordinal = random.Next(0, 9000) + (random.Next(0, 2) == 0 ? 0 : 65536);
      if (growing || random.Next(0, 3) == 0)
      {
        Require(bitmap.Add(ordinal) == reference.Add(ordinal), $"Add({ordinal}) should report whether the ordinal was new.");
      }
      else
      {
        Require(bitmap.Remove(ordinal) == reference.Remove(ordinal), $"Remove({ordinal}) should report whether the ordinal was there.");
      }

      if (step % 997 == 0)
      {
        Require(bitmap.ToArray().SequenceEqual(reference.OrderBy(value => value)), $"The set after {step} steps should match the reference.");
        Require(bitmap.Cardinality == reference.Count, $"The cardinality after {step} steps should match the reference.");
      }
    }

    foreach (var ordinal in reference.ToArray())
    {
      bitmap.Remove(ordinal);
    }

    Require(bitmap.IsEmpty && bitmap.Cardinality == 0, "Removing every ordinal should leave an empty set with no chunks.");
    Require(!bitmap.Remove(5) && !bitmap.Contains(5), "An empty set should hold nothing.");
  }

  private static void RemoveAllAndUnionWithMatchAReferenceSet()
  {
    var random = new Random(11);
    var shapes = Shapes(random, farOrdinals: false);
    foreach (var (leftName, left) in shapes)
    {
      foreach (var (rightName, right) in shapes)
      {
        var removing = OrdinalBitmap.FromSorted(left);
        var dense = new ulong[DenseOrdinalSet.WordCountFor(Math.Max(1, right.DefaultIfEmpty(0).Max() + 1))];
        foreach (var value in right)
        {
          dense[value >> 6] |= 1UL << value;
        }

        var removed = removing.RemoveAll(dense);
        var expected = left.Where(value => !right.Contains(value)).ToArray();
        Require(removing.ToArray().SequenceEqual(expected), $"RemoveAll of {rightName} from {leftName} should match the reference.");
        Require(removed == left.Length - expected.Length, $"RemoveAll of {rightName} from {leftName} should report the number removed.");

        var growing = OrdinalBitmap.FromSorted(left);
        growing.UnionWith(OrdinalBitmap.FromSorted(right));
        Require(growing.ToArray().SequenceEqual(left.Union(right).OrderBy(value => value)), $"UnionWith of {rightName} into {leftName} should match the reference.");
      }
    }
  }

  private static void DenseWordOperationsMatchAReferenceSet()
  {
    var random = new Random(13);
    var shapes = Shapes(random, farOrdinals: false);
    var span = shapes.SelectMany(shape => shape.Values).DefaultIfEmpty(0).Max() + 1;
    var wordCount = DenseOrdinalSet.WordCountFor(span);
    foreach (var (leftName, left) in shapes)
    {
      foreach (var (rightName, right) in shapes)
      {
        var bitmap = OrdinalBitmap.FromSorted(left);
        var dense = new ulong[wordCount];
        foreach (var value in right)
        {
          dense[value >> 6] |= 1UL << value;
        }

        Require(bitmap.AndCardinality(dense) == left.Count(right.Contains), $"Dense AND cardinality of {leftName} with {rightName} should match the reference.");
        var both = new int[left.Length];
        var written = bitmap.CopyIntersectionTo(dense, both);
        Require(both.AsSpan(0, written).SequenceEqual(left.Where(right.Contains).ToArray()), $"The ordinals of {leftName} also in {rightName} should be written in ascending order.");

        var orInto = (ulong[])dense.Clone();
        bitmap.OrInto(orInto);
        Require(OrdinalBitmap.FromDense(orInto).ToArray().SequenceEqual(left.Union(right).OrderBy(value => value)), $"Dense OR of {leftName} into {rightName} should match the reference.");

        var andNotInto = (ulong[])dense.Clone();
        bitmap.AndNotInto(andNotInto);
        Require(OrdinalBitmap.FromDense(andNotInto).ToArray().SequenceEqual(right.Where(value => !left.Contains(value))), $"Dense AND NOT of {leftName} from {rightName} should match the reference.");

        var andInto = (ulong[])dense.Clone();
        bitmap.AndInto(andInto);
        Require(OrdinalBitmap.FromDense(andInto).ToArray().SequenceEqual(right.Where(left.Contains)), $"Dense AND of {leftName} into {rightName} should match the reference.");
      }
    }
  }

  private static void UnionOfManySetsMatchesAReferenceSet()
  {
    var random = new Random(17);
    var shapes = Shapes(random);
    var union = OrdinalBitmap.Union(shapes.Select(shape => OrdinalBitmap.FromSorted(shape.Values)).ToArray());
    var expected = shapes.SelectMany(shape => shape.Values).Distinct().OrderBy(value => value).ToArray();
    Require(union.ToArray().SequenceEqual(expected), "The union of every shape should match the reference.");
    Require(OrdinalBitmap.Union(Array.Empty<OrdinalBitmap>()).IsEmpty, "The union of no sets should be empty.");
    var single = OrdinalBitmap.FromSorted(new[] { 1, 2, 3 });
    var copy = OrdinalBitmap.Union(new[] { single });
    copy.Add(4);
    Require(!single.Contains(4), "The union of one set should be a copy, not the set itself.");
    Require(OrdinalBitmap.FromUnsorted(new[] { 5, 1, 5, 3, 1 }).ToArray().SequenceEqual(new[] { 1, 3, 5 }), "A set from unsorted ordinals should drop duplicates.");
  }

  private static void SerializationRoundTripsEveryShape()
  {
    var random = new Random(19);
    foreach (var (name, values) in Shapes(random))
    {
      var bitmap = OrdinalBitmap.FromSorted(values);
      var bytes = bitmap.Serialize();
      Require(bytes.Length == bitmap.SerializedLength, $"The serialized length of {name} should be reported exactly.");
      var restored = OrdinalBitmap.Deserialize(bytes);
      Require(restored.Equals(bitmap) && restored.ToArray().SequenceEqual(values), $"{name} should round-trip through bytes.");
      Require(restored.Cardinality == values.Length, $"{name} should keep its cardinality through bytes.");
    }
  }

  private static void DeserializationRejectsMalformedBytes()
  {
    var bytes = OrdinalBitmap.FromSorted(new[] { 1, 70000, 140000 }).Serialize();
    RequireFormatError(Array.Empty<byte>(), "empty bytes");
    RequireFormatError(bytes.Take(bytes.Length - 1).ToArray(), "truncated bytes");
    RequireFormatError(bytes.Append((byte)0).ToArray(), "trailing bytes");
    var wrongFormat = (byte[])bytes.Clone();
    wrongFormat[0] = 9;
    RequireFormatError(wrongFormat, "an unknown format byte");

    // Swap the keys of the first two chunks so they are no longer ascending.
    var unordered = (byte[])bytes.Clone();
    (unordered[5], unordered[5 + 9]) = (unordered[5 + 9], unordered[5]);
    RequireFormatError(unordered, "chunks out of order");

    var descendingValues = OrdinalBitmap.FromSorted(new[] { 1, 2 }).Serialize();
    (descendingValues[12], descendingValues[14]) = (descendingValues[14], descendingValues[12]);
    RequireFormatError(descendingValues, "values out of order");
  }

  private static void DenseOrdinalSetOperationsMatchAReferenceSet()
  {
    var random = new Random(23);
    var wordCount = DenseOrdinalSet.WordCountFor(300000);
    Require(wordCount == 5 * OrdinalBitmap.ChunkWords, "Dense sets should cover whole chunks.");
    var left = Enumerable.Range(0, 20000).Select(_ => random.Next(0, 300000)).Distinct().OrderBy(value => value).ToArray();
    var right = Enumerable.Range(0, 90000).Select(_ => random.Next(0, 300000)).Distinct().OrderBy(value => value).ToArray();
    var a = DenseOrdinalSet.From(OrdinalBitmap.FromSorted(left), wordCount);
    var b = DenseOrdinalSet.From(OrdinalBitmap.FromSorted(right), wordCount);
    Require(a.Count() == left.Length && a.ToArray().SequenceEqual(left), "A dense set should hold what its bitmap holds.");
    Require(a.CountIntersection(b) == left.Count(right.Contains), "A dense intersection count should match the reference.");

    var and = a.Clone();
    and.IntersectWith(b);
    Require(and.ToArray().SequenceEqual(left.Where(right.Contains)), "A dense intersection should match the reference.");
    var or = a.Clone();
    or.UnionWith(b);
    Require(or.ToArray().SequenceEqual(left.Union(right).OrderBy(value => value)), "A dense union should match the reference.");
    var except = a.Clone();
    except.ExceptWith(b);
    Require(except.ToArray().SequenceEqual(left.Where(value => !right.Contains(value))), "A dense difference should match the reference.");
    Require(except.ToBitmap().ToArray().SequenceEqual(except.ToArray()), "A dense set should compress to the same ordinals.");

    var filled = new DenseOrdinalSet(wordCount);
    filled.Fill();
    filled.ExceptWith(OrdinalBitmap.FromSorted(left));
    Require(filled.Count() == wordCount * 64 - left.Length && !left.Any(filled.Contains), "A full set minus a bitmap should drop exactly its ordinals.");
    Require(!a.Contains(-1) && !a.Contains(wordCount * 64), "A dense set should hold nothing outside its range.");
  }

  /// <summary>Sets that exercise every chunk kind and boundary: empty, one value, sparse, dense, full, chunk edges and far ordinals.</summary>
  private static List<(string Name, int[] Values)> Shapes(Random random, bool farOrdinals = true)
  {
    int[] Sorted(IEnumerable<int> values) => values.Distinct().OrderBy(value => value).ToArray();
    return new List<(string, int[])>
    {
      ("empty", Array.Empty<int>()),
      ("one ordinal", new[] { 65535 }),
      ("chunk edges", new[] { 0, 65535, 65536, 131071, 131072 }),
      ("sparse over many chunks", Sorted(Enumerable.Range(0, 3000).Select(_ => random.Next(0, 1_000_000)))),
      ("dense in one chunk", Sorted(Enumerable.Range(0, 30000).Select(_ => random.Next(65536, 131072)))),
      ("exactly the array limit", Enumerable.Range(0, OrdinalBitmap.ArrayLimit).Select(i => 131072 + i * 16).ToArray()),
      ("one past the array limit", Enumerable.Range(0, OrdinalBitmap.ArrayLimit + 1).Select(i => 131072 + i * 15).ToArray()),
      ("a full chunk", Enumerable.Range(196608, 65536).ToArray()),
      ("mixed dense and sparse", Sorted(Enumerable.Range(0, 20000).Select(_ => random.Next(0, 65536)).Concat(Enumerable.Range(0, 500).Select(_ => random.Next(200000, 400000))))),
      farOrdinals
          ? ("far ordinals", new[] { 5, FarOrdinal - 70000, FarOrdinal })
          : ("distant chunks", new[] { 5, 2_000_000, 4_999_999 }),
    };
  }

  private static byte[] ChunkKinds(OrdinalBitmap bitmap)
  {
    var bytes = bitmap.Serialize();
    var count = BitConverter.ToInt32(bytes, 1);
    var kinds = new byte[count];
    var offset = 5;
    for (var i = 0; i < count; i++)
    {
      kinds[i] = bytes[offset + 2];
      var cardinality = BitConverter.ToInt32(bytes, offset + 3);
      offset += 7 + (kinds[i] == 1 ? OrdinalBitmap.ChunkWords * 8 : cardinality * 2);
    }

    return kinds;
  }

  private static void RequireFormatError(byte[] bytes, string what)
  {
    try
    {
      OrdinalBitmap.Deserialize(bytes);
    }
    catch (FormatException)
    {
      return;
    }

    throw new InvalidOperationException($"Deserializing {what} should fail with a format error.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
