using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Exact int8 dot products with int32 sums, over rows padded to whole 32-byte vectors.
/// With AVX2 each 32-byte step multiplies |q| as unsigned bytes by the other row carrying the sign of
/// q (vpsignb, vpmaddubsw); no value is -128, so a pair of products stays within int16, and vpmaddwd
/// widens the pairs to int32. The tiled kernels keep four query rows against one or two other rows in
/// registers so every loaded vector is used several times. Without AVX2 a portable 128-bit path widens
/// to int16 products, which are exact for values in ±127.
/// </summary>
internal static class Int8Dot
{
  /// <summary>Whether the AVX2 kernels run; tests switch it off to check the portable path.</summary>
  internal static bool UseAvx2 { get; set; } = Avx2.IsSupported;

  /// <summary>Writes |value| of each byte of <paramref name="source"/>, the unsigned half of the AVX2 kernels.</summary>
  public static void Absolute(ReadOnlySpan<sbyte> source, Span<byte> destination)
  {
    for (var index = 0; index < source.Length; index++)
    {
      destination[index] = (byte)Math.Abs((int)source[index]);
    }
  }

  public static int Dot(ref sbyte left, ref sbyte right, int stride)
  {
    if (UseAvx2)
    {
      var ones = Vector256.Create((short)1);
      var sum = Vector256<int>.Zero;
      for (nuint offset = 0; offset < (nuint)stride; offset += 32)
      {
        var a = Vector256.LoadUnsafe(ref left, offset);
        var b = Vector256.LoadUnsafe(ref right, offset);
        sum = Avx2.Add(sum, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Avx2.Abs(a), Avx2.Sign(b, a)), ones));
      }

      return Vector256.Sum(sum);
    }

    return DotPortable(ref left, ref right, stride);
  }

  /// <summary>
  /// Four query rows, stored one after another at <paramref name="queries"/> with their absolute values at
  /// <paramref name="absolutes"/>, against rows <paramref name="row0"/> and <paramref name="row1"/>.
  /// <paramref name="dots"/>[2 × q + r] receives the dot of query q with row r.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  public static void Dot4x2(ref sbyte queries, ref byte absolutes, int stride, ref sbyte row0, ref sbyte row1, Span<int> dots)
  {
    if (!UseAvx2)
    {
      for (var query = 0; query < 4; query++)
      {
        ref var q = ref Unsafe.Add(ref queries, query * stride);
        dots[2 * query] = DotPortable(ref q, ref row0, stride);
        dots[(2 * query) + 1] = DotPortable(ref q, ref row1, stride);
      }

      return;
    }

    var width = (nuint)stride;
    ref var q0 = ref queries;
    ref var q1 = ref Unsafe.Add(ref queries, width);
    ref var q2 = ref Unsafe.Add(ref queries, 2 * width);
    ref var q3 = ref Unsafe.Add(ref queries, 3 * width);
    ref var u0 = ref absolutes;
    ref var u1 = ref Unsafe.Add(ref absolutes, width);
    ref var u2 = ref Unsafe.Add(ref absolutes, 2 * width);
    ref var u3 = ref Unsafe.Add(ref absolutes, 3 * width);
    var ones = Vector256.Create((short)1);
    var d00 = Vector256<int>.Zero;
    var d01 = Vector256<int>.Zero;
    var d10 = Vector256<int>.Zero;
    var d11 = Vector256<int>.Zero;
    var d20 = Vector256<int>.Zero;
    var d21 = Vector256<int>.Zero;
    var d30 = Vector256<int>.Zero;
    var d31 = Vector256<int>.Zero;
    for (nuint offset = 0; offset < width; offset += 32)
    {
      var b0 = Vector256.LoadUnsafe(ref row0, offset);
      var b1 = Vector256.LoadUnsafe(ref row1, offset);
      var sign = Vector256.LoadUnsafe(ref q0, offset);
      var size = Vector256.LoadUnsafe(ref u0, offset);
      d00 = Avx2.Add(d00, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(b0, sign)), ones));
      d01 = Avx2.Add(d01, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(b1, sign)), ones));
      sign = Vector256.LoadUnsafe(ref q1, offset);
      size = Vector256.LoadUnsafe(ref u1, offset);
      d10 = Avx2.Add(d10, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(b0, sign)), ones));
      d11 = Avx2.Add(d11, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(b1, sign)), ones));
      sign = Vector256.LoadUnsafe(ref q2, offset);
      size = Vector256.LoadUnsafe(ref u2, offset);
      d20 = Avx2.Add(d20, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(b0, sign)), ones));
      d21 = Avx2.Add(d21, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(b1, sign)), ones));
      sign = Vector256.LoadUnsafe(ref q3, offset);
      size = Vector256.LoadUnsafe(ref u3, offset);
      d30 = Avx2.Add(d30, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(b0, sign)), ones));
      d31 = Avx2.Add(d31, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(b1, sign)), ones));
    }

    dots[0] = Vector256.Sum(d00);
    dots[1] = Vector256.Sum(d01);
    dots[2] = Vector256.Sum(d10);
    dots[3] = Vector256.Sum(d11);
    dots[4] = Vector256.Sum(d20);
    dots[5] = Vector256.Sum(d21);
    dots[6] = Vector256.Sum(d30);
    dots[7] = Vector256.Sum(d31);
  }

  /// <summary>Four query rows against one row; <paramref name="dots"/>[q] receives the dot of query q.</summary>
  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  public static void Dot4x1(ref sbyte queries, ref byte absolutes, int stride, ref sbyte row, Span<int> dots)
  {
    if (!UseAvx2)
    {
      for (var query = 0; query < 4; query++)
      {
        dots[query] = DotPortable(ref Unsafe.Add(ref queries, query * stride), ref row, stride);
      }

      return;
    }

    var width = (nuint)stride;
    ref var q1 = ref Unsafe.Add(ref queries, width);
    ref var q2 = ref Unsafe.Add(ref queries, 2 * width);
    ref var q3 = ref Unsafe.Add(ref queries, 3 * width);
    ref var u1 = ref Unsafe.Add(ref absolutes, width);
    ref var u2 = ref Unsafe.Add(ref absolutes, 2 * width);
    ref var u3 = ref Unsafe.Add(ref absolutes, 3 * width);
    var ones = Vector256.Create((short)1);
    var d0 = Vector256<int>.Zero;
    var d1 = Vector256<int>.Zero;
    var d2 = Vector256<int>.Zero;
    var d3 = Vector256<int>.Zero;
    for (nuint offset = 0; offset < width; offset += 32)
    {
      var b = Vector256.LoadUnsafe(ref row, offset);
      d0 = Avx2.Add(d0, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref absolutes, offset), Avx2.Sign(b, Vector256.LoadUnsafe(ref queries, offset))), ones));
      d1 = Avx2.Add(d1, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref u1, offset), Avx2.Sign(b, Vector256.LoadUnsafe(ref q1, offset))), ones));
      d2 = Avx2.Add(d2, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref u2, offset), Avx2.Sign(b, Vector256.LoadUnsafe(ref q2, offset))), ones));
      d3 = Avx2.Add(d3, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref u3, offset), Avx2.Sign(b, Vector256.LoadUnsafe(ref q3, offset))), ones));
    }

    dots[0] = Vector256.Sum(d0);
    dots[1] = Vector256.Sum(d1);
    dots[2] = Vector256.Sum(d2);
    dots[3] = Vector256.Sum(d3);
  }

  /// <summary>One query row against four rows; <paramref name="dots"/>[r] receives the dot with row r.</summary>
  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  public static void Dot1x4(ref sbyte query, ref byte absolute, int stride, ref sbyte row0, ref sbyte row1, ref sbyte row2, ref sbyte row3, Span<int> dots)
  {
    if (!UseAvx2)
    {
      dots[0] = DotPortable(ref query, ref row0, stride);
      dots[1] = DotPortable(ref query, ref row1, stride);
      dots[2] = DotPortable(ref query, ref row2, stride);
      dots[3] = DotPortable(ref query, ref row3, stride);
      return;
    }

    var ones = Vector256.Create((short)1);
    var d0 = Vector256<int>.Zero;
    var d1 = Vector256<int>.Zero;
    var d2 = Vector256<int>.Zero;
    var d3 = Vector256<int>.Zero;
    for (nuint offset = 0; offset < (nuint)stride; offset += 32)
    {
      var sign = Vector256.LoadUnsafe(ref query, offset);
      var size = Vector256.LoadUnsafe(ref absolute, offset);
      d0 = Avx2.Add(d0, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(Vector256.LoadUnsafe(ref row0, offset), sign)), ones));
      d1 = Avx2.Add(d1, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(Vector256.LoadUnsafe(ref row1, offset), sign)), ones));
      d2 = Avx2.Add(d2, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(Vector256.LoadUnsafe(ref row2, offset), sign)), ones));
      d3 = Avx2.Add(d3, Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(size, Avx2.Sign(Vector256.LoadUnsafe(ref row3, offset), sign)), ones));
    }

    dots[0] = Vector256.Sum(d0);
    dots[1] = Vector256.Sum(d1);
    dots[2] = Vector256.Sum(d2);
    dots[3] = Vector256.Sum(d3);
  }

  private static int DotPortable(ref sbyte left, ref sbyte right, int stride)
  {
    var sum0 = Vector128<int>.Zero;
    var sum1 = Vector128<int>.Zero;
    for (nuint offset = 0; offset < (nuint)stride; offset += 16)
    {
      var (leftLow, leftHigh) = Vector128.Widen(Vector128.LoadUnsafe(ref left, offset));
      var (rightLow, rightHigh) = Vector128.Widen(Vector128.LoadUnsafe(ref right, offset));
      var (product0, product1) = Vector128.Widen(leftLow * rightLow);
      var (product2, product3) = Vector128.Widen(leftHigh * rightHigh);
      sum0 += product0 + product1;
      sum1 += product2 + product3;
    }

    return Vector128.Sum(sum0 + sum1);
  }
}
