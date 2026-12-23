using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Complex single-precision FFTs of lengths whose only prime factors are 2, 3 and 5, in the Stockham
/// form (decimation in frequency, no bit reversal). A call transforms many interleaved sequences at once:
/// element i of sequence b sits at <c>[i × batch + b]</c>, so the columns of a row-major image are one
/// call, and the butterflies run across the batch eight values at a time. Transforms are unscaled.
/// </summary>
internal static class MixedRadixFft
{
  private static readonly ConcurrentDictionary<int, Plan> Plans = new();

  /// <summary>The smallest length of at least <paramref name="length"/> whose prime factors are 2, 3 and 5.</summary>
  public static int OptimalLength(int length)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
    for (var candidate = length; ; candidate++)
    {
      var rest = candidate;
      foreach (var factor in new[] { 2, 3, 5 })
      {
        while (rest % factor == 0)
        {
          rest /= factor;
        }
      }

      if (rest == 1)
      {
        return candidate;
      }
    }
  }

  /// <summary>
  /// Transforms <paramref name="batch"/> interleaved sequences of <paramref name="length"/> values in place.
  /// <paramref name="workReal"/> and <paramref name="workImaginary"/> hold at least as many values.
  /// </summary>
  public static void Transform(
          float[] real,
          float[] imaginary,
          int length,
          int batch,
          bool inverse,
          float[] workReal,
          float[] workImaginary)
  {
    var count = checked(length * batch);
    if (real.Length < count || imaginary.Length < count || workReal.Length < count || workImaginary.Length < count)
    {
      throw new ArgumentException("The buffers must hold length × batch values.");
    }

    if (length == 1)
    {
      return;
    }

    var plan = Plans.GetOrAdd(length, static n => new Plan(n));
    if (inverse)
    {
      // The inverse is the conjugate of the forward transform of the conjugate.
      Negate(imaginary.AsSpan(0, count));
    }

    var sourceReal = real;
    var sourceImaginary = imaginary;
    var targetReal = workReal;
    var targetImaginary = workImaginary;
    var stride = 1;
    var remaining = length;
    foreach (var stage in plan.Stages)
    {
      var m = remaining / stage.Radix;
      switch (stage.Radix)
      {
        case 2:
          Radix2(sourceReal, sourceImaginary, targetReal, targetImaginary, stage, m, stride, batch);
          break;
        case 3:
          Radix3(sourceReal, sourceImaginary, targetReal, targetImaginary, stage, m, stride, batch);
          break;
        case 4:
          Radix4(sourceReal, sourceImaginary, targetReal, targetImaginary, stage, m, stride, batch);
          break;
        default:
          Radix5(sourceReal, sourceImaginary, targetReal, targetImaginary, stage, m, stride, batch);
          break;
      }

      (sourceReal, targetReal) = (targetReal, sourceReal);
      (sourceImaginary, targetImaginary) = (targetImaginary, sourceImaginary);
      stride *= stage.Radix;
      remaining = m;
    }

    if (!ReferenceEquals(sourceReal, real))
    {
      Array.Copy(sourceReal, real, count);
      Array.Copy(sourceImaginary, imaginary, count);
    }

    if (inverse)
    {
      Negate(imaginary.AsSpan(0, count));
    }
  }

  private static void Negate(Span<float> values)
  {
    for (var index = 0; index < values.Length; index++)
    {
      values[index] = -values[index];
    }
  }

  // Each radix stage reads x[(s0 + stride × (q + m × j)) × batch + b] for j < radix and writes the radix-point
  // DFT of those values, times the twiddle w^(q × k), to y[(s0 + stride × (radix × q + k)) × batch + b].

  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  private static void Radix2(float[] xr, float[] xi, float[] yr, float[] yi, Stage stage, int m, int stride, int batch)
  {
    for (var q = 0; q < m; q++)
    {
      var wr = stage.TwiddleReal[q];
      var wi = stage.TwiddleImaginary[q];
      for (var s0 = 0; s0 < stride; s0++)
      {
        var in0 = (s0 + (stride * q)) * batch;
        var in1 = (s0 + (stride * (q + m))) * batch;
        var out0 = (s0 + (stride * 2 * q)) * batch;
        var out1 = out0 + (stride * batch);
        var b = 0;
        if (batch >= Vector256<float>.Count)
        {
          var vwr = Vector256.Create(wr);
          var vwi = Vector256.Create(wi);
          for (; b <= batch - Vector256<float>.Count; b += Vector256<float>.Count)
          {
            var ar = Load(xr, in0 + b);
            var ai = Load(xi, in0 + b);
            var br = Load(xr, in1 + b);
            var bi = Load(xi, in1 + b);
            Store(yr, out0 + b, ar + br);
            Store(yi, out0 + b, ai + bi);
            var dr = ar - br;
            var di = ai - bi;
            Store(yr, out1 + b, (dr * vwr) - (di * vwi));
            Store(yi, out1 + b, (dr * vwi) + (di * vwr));
          }
        }

        for (; b < batch; b++)
        {
          var ar = xr[in0 + b];
          var ai = xi[in0 + b];
          var br = xr[in1 + b];
          var bi = xi[in1 + b];
          yr[out0 + b] = ar + br;
          yi[out0 + b] = ai + bi;
          var dr = ar - br;
          var di = ai - bi;
          yr[out1 + b] = (dr * wr) - (di * wi);
          yi[out1 + b] = (dr * wi) + (di * wr);
        }
      }
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  private static void Radix3(float[] xr, float[] xi, float[] yr, float[] yi, Stage stage, int m, int stride, int batch)
  {
    const float Half = 0.5f;
    var sine = (float)Math.Sin(2 * Math.PI / 3);
    for (var q = 0; q < m; q++)
    {
      var w1r = stage.TwiddleReal[2 * q];
      var w1i = stage.TwiddleImaginary[2 * q];
      var w2r = stage.TwiddleReal[(2 * q) + 1];
      var w2i = stage.TwiddleImaginary[(2 * q) + 1];
      for (var s0 = 0; s0 < stride; s0++)
      {
        var in0 = (s0 + (stride * q)) * batch;
        var in1 = (s0 + (stride * (q + m))) * batch;
        var in2 = (s0 + (stride * (q + (2 * m)))) * batch;
        var out0 = (s0 + (stride * 3 * q)) * batch;
        var out1 = out0 + (stride * batch);
        var out2 = out1 + (stride * batch);
        var b = 0;
        if (batch >= Vector256<float>.Count)
        {
          var vHalf = Vector256.Create(Half);
          var vSine = Vector256.Create(sine);
          var v1r = Vector256.Create(w1r);
          var v1i = Vector256.Create(w1i);
          var v2r = Vector256.Create(w2r);
          var v2i = Vector256.Create(w2i);
          for (; b <= batch - Vector256<float>.Count; b += Vector256<float>.Count)
          {
            var a0r = Load(xr, in0 + b);
            var a0i = Load(xi, in0 + b);
            var a1r = Load(xr, in1 + b);
            var a1i = Load(xi, in1 + b);
            var a2r = Load(xr, in2 + b);
            var a2i = Load(xi, in2 + b);
            var tr = a1r + a2r;
            var ti = a1i + a2i;
            var cr = a0r - (tr * vHalf);
            var ci = a0i - (ti * vHalf);
            // -i × sin(60°) × (a1 - a2)
            var sr = (a1i - a2i) * vSine;
            var si = (a2r - a1r) * vSine;
            Store(yr, out0 + b, a0r + tr);
            Store(yi, out0 + b, a0i + ti);
            var x1r = cr + sr;
            var x1i = ci + si;
            var x2r = cr - sr;
            var x2i = ci - si;
            Store(yr, out1 + b, (x1r * v1r) - (x1i * v1i));
            Store(yi, out1 + b, (x1r * v1i) + (x1i * v1r));
            Store(yr, out2 + b, (x2r * v2r) - (x2i * v2i));
            Store(yi, out2 + b, (x2r * v2i) + (x2i * v2r));
          }
        }

        for (; b < batch; b++)
        {
          var a0r = xr[in0 + b];
          var a0i = xi[in0 + b];
          var a1r = xr[in1 + b];
          var a1i = xi[in1 + b];
          var a2r = xr[in2 + b];
          var a2i = xi[in2 + b];
          var tr = a1r + a2r;
          var ti = a1i + a2i;
          var cr = a0r - (tr * Half);
          var ci = a0i - (ti * Half);
          var sr = (a1i - a2i) * sine;
          var si = (a2r - a1r) * sine;
          yr[out0 + b] = a0r + tr;
          yi[out0 + b] = a0i + ti;
          var x1r = cr + sr;
          var x1i = ci + si;
          var x2r = cr - sr;
          var x2i = ci - si;
          yr[out1 + b] = (x1r * w1r) - (x1i * w1i);
          yi[out1 + b] = (x1r * w1i) + (x1i * w1r);
          yr[out2 + b] = (x2r * w2r) - (x2i * w2i);
          yi[out2 + b] = (x2r * w2i) + (x2i * w2r);
        }
      }
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  private static void Radix4(float[] xr, float[] xi, float[] yr, float[] yi, Stage stage, int m, int stride, int batch)
  {
    for (var q = 0; q < m; q++)
    {
      var w1r = stage.TwiddleReal[3 * q];
      var w1i = stage.TwiddleImaginary[3 * q];
      var w2r = stage.TwiddleReal[(3 * q) + 1];
      var w2i = stage.TwiddleImaginary[(3 * q) + 1];
      var w3r = stage.TwiddleReal[(3 * q) + 2];
      var w3i = stage.TwiddleImaginary[(3 * q) + 2];
      for (var s0 = 0; s0 < stride; s0++)
      {
        var in0 = (s0 + (stride * q)) * batch;
        var in1 = (s0 + (stride * (q + m))) * batch;
        var in2 = (s0 + (stride * (q + (2 * m)))) * batch;
        var in3 = (s0 + (stride * (q + (3 * m)))) * batch;
        var out0 = (s0 + (stride * 4 * q)) * batch;
        var out1 = out0 + (stride * batch);
        var out2 = out1 + (stride * batch);
        var out3 = out2 + (stride * batch);
        var b = 0;
        if (batch >= Vector256<float>.Count)
        {
          var v1r = Vector256.Create(w1r);
          var v1i = Vector256.Create(w1i);
          var v2r = Vector256.Create(w2r);
          var v2i = Vector256.Create(w2i);
          var v3r = Vector256.Create(w3r);
          var v3i = Vector256.Create(w3i);
          for (; b <= batch - Vector256<float>.Count; b += Vector256<float>.Count)
          {
            var a0r = Load(xr, in0 + b);
            var a0i = Load(xi, in0 + b);
            var a1r = Load(xr, in1 + b);
            var a1i = Load(xi, in1 + b);
            var a2r = Load(xr, in2 + b);
            var a2i = Load(xi, in2 + b);
            var a3r = Load(xr, in3 + b);
            var a3i = Load(xi, in3 + b);
            var s02r = a0r + a2r;
            var s02i = a0i + a2i;
            var d02r = a0r - a2r;
            var d02i = a0i - a2i;
            var s13r = a1r + a3r;
            var s13i = a1i + a3i;
            // -i × (a1 - a3)
            var d13r = a1i - a3i;
            var d13i = a3r - a1r;
            Store(yr, out0 + b, s02r + s13r);
            Store(yi, out0 + b, s02i + s13i);
            var x1r = d02r + d13r;
            var x1i = d02i + d13i;
            var x2r = s02r - s13r;
            var x2i = s02i - s13i;
            var x3r = d02r - d13r;
            var x3i = d02i - d13i;
            Store(yr, out1 + b, (x1r * v1r) - (x1i * v1i));
            Store(yi, out1 + b, (x1r * v1i) + (x1i * v1r));
            Store(yr, out2 + b, (x2r * v2r) - (x2i * v2i));
            Store(yi, out2 + b, (x2r * v2i) + (x2i * v2r));
            Store(yr, out3 + b, (x3r * v3r) - (x3i * v3i));
            Store(yi, out3 + b, (x3r * v3i) + (x3i * v3r));
          }
        }

        for (; b < batch; b++)
        {
          var a0r = xr[in0 + b];
          var a0i = xi[in0 + b];
          var a1r = xr[in1 + b];
          var a1i = xi[in1 + b];
          var a2r = xr[in2 + b];
          var a2i = xi[in2 + b];
          var a3r = xr[in3 + b];
          var a3i = xi[in3 + b];
          var s02r = a0r + a2r;
          var s02i = a0i + a2i;
          var d02r = a0r - a2r;
          var d02i = a0i - a2i;
          var s13r = a1r + a3r;
          var s13i = a1i + a3i;
          var d13r = a1i - a3i;
          var d13i = a3r - a1r;
          yr[out0 + b] = s02r + s13r;
          yi[out0 + b] = s02i + s13i;
          var x1r = d02r + d13r;
          var x1i = d02i + d13i;
          var x2r = s02r - s13r;
          var x2i = s02i - s13i;
          var x3r = d02r - d13r;
          var x3i = d02i - d13i;
          yr[out1 + b] = (x1r * w1r) - (x1i * w1i);
          yi[out1 + b] = (x1r * w1i) + (x1i * w1r);
          yr[out2 + b] = (x2r * w2r) - (x2i * w2i);
          yi[out2 + b] = (x2r * w2i) + (x2i * w2r);
          yr[out3 + b] = (x3r * w3r) - (x3i * w3i);
          yi[out3 + b] = (x3r * w3i) + (x3i * w3r);
        }
      }
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  private static void Radix5(float[] xr, float[] xi, float[] yr, float[] yi, Stage stage, int m, int stride, int batch)
  {
    var c1 = (float)Math.Cos(2 * Math.PI / 5);
    var c2 = (float)Math.Cos(4 * Math.PI / 5);
    var s1 = (float)Math.Sin(2 * Math.PI / 5);
    var s2 = (float)Math.Sin(4 * Math.PI / 5);
    Span<float> twiddles = stackalloc float[8];
    for (var q = 0; q < m; q++)
    {
      for (var k = 0; k < 4; k++)
      {
        twiddles[2 * k] = stage.TwiddleReal[(4 * q) + k];
        twiddles[(2 * k) + 1] = stage.TwiddleImaginary[(4 * q) + k];
      }

      for (var s0 = 0; s0 < stride; s0++)
      {
        var in0 = (s0 + (stride * q)) * batch;
        var step = stride * m * batch;
        var out0 = (s0 + (stride * 5 * q)) * batch;
        var outStep = stride * batch;
        for (var b = 0; b < batch; b++)
        {
          var a0r = xr[in0 + b];
          var a0i = xi[in0 + b];
          var a1r = xr[in0 + step + b];
          var a1i = xi[in0 + step + b];
          var a2r = xr[in0 + (2 * step) + b];
          var a2i = xi[in0 + (2 * step) + b];
          var a3r = xr[in0 + (3 * step) + b];
          var a3i = xi[in0 + (3 * step) + b];
          var a4r = xr[in0 + (4 * step) + b];
          var a4i = xi[in0 + (4 * step) + b];
          var t1r = a1r + a4r;
          var t1i = a1i + a4i;
          var t2r = a2r + a3r;
          var t2i = a2i + a3i;
          var t3r = a1r - a4r;
          var t3i = a1i - a4i;
          var t4r = a2r - a3r;
          var t4i = a2i - a3i;
          yr[out0 + b] = a0r + t1r + t2r;
          yi[out0 + b] = a0i + t1i + t2i;
          var p1r = a0r + (c1 * t1r) + (c2 * t2r);
          var p1i = a0i + (c1 * t1i) + (c2 * t2i);
          var p2r = a0r + (c2 * t1r) + (c1 * t2r);
          var p2i = a0i + (c2 * t1i) + (c1 * t2i);
          // X1 = p1 - i(s1 t3 + s2 t4), X4 = p1 + i(...), X2 = p2 - i(s2 t3 - s1 t4), X3 = p2 + i(...)
          var u1r = (s1 * t3r) + (s2 * t4r);
          var u1i = (s1 * t3i) + (s2 * t4i);
          var u2r = (s2 * t3r) - (s1 * t4r);
          var u2i = (s2 * t3i) - (s1 * t4i);
          WriteTwiddled(yr, yi, out0 + outStep + b, p1r + u1i, p1i - u1r, twiddles[0], twiddles[1]);
          WriteTwiddled(yr, yi, out0 + (2 * outStep) + b, p2r + u2i, p2i - u2r, twiddles[2], twiddles[3]);
          WriteTwiddled(yr, yi, out0 + (3 * outStep) + b, p2r - u2i, p2i + u2r, twiddles[4], twiddles[5]);
          WriteTwiddled(yr, yi, out0 + (4 * outStep) + b, p1r - u1i, p1i + u1r, twiddles[6], twiddles[7]);
        }
      }
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static void WriteTwiddled(float[] yr, float[] yi, int index, float real, float imaginary, float wr, float wi)
  {
    yr[index] = (real * wr) - (imaginary * wi);
    yi[index] = (real * wi) + (imaginary * wr);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static Vector256<float> Load(float[] values, int index) =>
          Vector256.LoadUnsafe(ref values[index]);

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static void Store(float[] values, int index, Vector256<float> value) =>
          value.StoreUnsafe(ref values[index]);

  /// <summary>
  /// A stage of radix p over sub-length n holds the twiddles w_n^(q × k) for q &lt; n / p and 1 ≤ k &lt; p,
  /// k fastest.
  /// </summary>
  private sealed class Stage
  {
    public Stage(int radix, int subLength)
    {
      Radix = radix;
      var m = subLength / radix;
      TwiddleReal = new float[m * (radix - 1)];
      TwiddleImaginary = new float[m * (radix - 1)];
      for (var q = 0; q < m; q++)
      {
        for (var k = 1; k < radix; k++)
        {
          var angle = -2 * Math.PI * q * k / subLength;
          TwiddleReal[(q * (radix - 1)) + k - 1] = (float)Math.Cos(angle);
          TwiddleImaginary[(q * (radix - 1)) + k - 1] = (float)Math.Sin(angle);
        }
      }
    }

    public int Radix { get; }

    public float[] TwiddleReal { get; }

    public float[] TwiddleImaginary { get; }
  }

  private sealed class Plan
  {
    public Plan(int length)
    {
      var stages = new List<Stage>();
      var remaining = length;
      foreach (var radix in new[] { 4, 2, 3, 5 })
      {
        while (remaining % radix == 0)
        {
          stages.Add(new Stage(radix, remaining));
          remaining /= radix;
        }
      }

      if (remaining != 1)
      {
        throw new ArgumentException($"FFT length {length} has a prime factor other than 2, 3 and 5.", nameof(length));
      }

      Stages = stages;
    }

    public IReadOnlyList<Stage> Stages { get; }
  }
}
