namespace Minnex.Photos.Sidecar;

/// <summary>
/// sRGB, CIE XYZ (D65), CIE Lab and HSV conversions, and the CIEDE2000 colour difference. The
/// arithmetic follows the reference analysis step for step, so both give the same bytes.
/// </summary>
public static class ColorSpaces
{
  private static readonly double[] White = { 0.95047, 1, 1.08883 };

  // The linear value of every sRGB byte: the same numbers the formula gives, computed once.
  private static readonly double[] LinearBytes = Enumerable.Range(0, 256).Select(value => Linear(value / 255d)).ToArray();

  public static (double X, double Y, double Z) RgbToXyz(int r, int g, int b)
  {
    var red = LinearBytes[r];
    var green = LinearBytes[g];
    var blue = LinearBytes[b];
    return (
            0.4124564 * red + 0.3575761 * green + 0.1804375 * blue,
            0.2126729 * red + 0.7151522 * green + 0.072175 * blue,
            0.0193339 * red + 0.119192 * green + 0.9503041 * blue);
  }

  public static (double L, double A, double B) RgbToLab(int r, int g, int b) => XyzToLab(RgbToXyz(r, g, b));

  public static (double L, double A, double B) XyzToLab((double X, double Y, double Z) xyz)
  {
    var (x, y, z) = xyz;
    var fx = F(x / White[0]);
    var fy = F(y / White[1]);
    var fz = F(z / White[2]);
    return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
  }

  /// <summary>Lab to sRGB bytes, clamped to the sRGB gamut.</summary>
  public static (int R, int G, int B) LabToRgb(double l, double a, double b)
  {
    var fy = (l + 16) / 116;
    var x = White[0] * FInverse(fy + a / 500);
    var y = White[1] * FInverse(fy);
    var z = White[2] * FInverse(fy - b / 200);
    var red = 3.2404542 * x - 1.5371385 * y - 0.4985314 * z;
    var green = -0.969266 * x + 1.8760108 * y + 0.041556 * z;
    var blue = 0.0556434 * x - 0.2040259 * y + 1.0572252 * z;
    static int Byte(double c) => (int)Round(Math.Min(1, Math.Max(0, Gamma(c))) * 255);
    return (Byte(red), Byte(green), Byte(blue));
  }

  /// <summary>Hue in degrees (0 to 360), saturation and value (0 to 1).</summary>
  public static (double H, double S, double V) RgbToHsv(int r, int g, int b)
  {
    var red = r / 255d;
    var green = g / 255d;
    var blue = b / 255d;
    var max = Math.Max(Math.Max(red, green), blue);
    var min = Math.Min(Math.Min(red, green), blue);
    var d = max - min;
    var h = 0d;
    if (d != 0)
    {
      if (max == red)
      {
        h = (green - blue) / d % 6;
      }
      else if (max == green)
      {
        h = (blue - red) / d + 2;
      }
      else
      {
        h = (red - green) / d + 4;
      }

      h *= 60;
      if (h < 0)
      {
        h += 360;
      }
    }

    return (h, max != 0 ? d / max : 0, max);
  }

  public static string Hex(int r, int g, int b) => $"#{r:x2}{g:x2}{b:x2}";

  /// <summary>The CIEDE2000 colour difference of two Lab colours.</summary>
  public static double DeltaE00(double l1, double a1, double b1, double l2, double a2, double b2)
  {
    const double rad = Math.PI / 180;
    var c1 = Hypot(a1, b1);
    var c2 = Hypot(a2, b2);
    var cm = (c1 + c2) / 2;
    var g = 0.5 * (1 - Math.Sqrt(Math.Pow(cm, 7) / (Math.Pow(cm, 7) + Math.Pow(25, 7))));
    var a1p = (1 + g) * a1;
    var a2p = (1 + g) * a2;
    var c1p = Hypot(a1p, b1);
    var c2p = Hypot(a2p, b2);
    var h1p = (Math.Atan2(b1, a1p) / rad + 360) % 360;
    var h2p = (Math.Atan2(b2, a2p) / rad + 360) % 360;
    var dLp = l2 - l1;
    var dCp = c2p - c1p;
    var dhp = 0d;
    if (c1p * c2p != 0)
    {
      dhp = Math.Abs(h2p - h1p) <= 180 ? h2p - h1p : h2p - h1p > 180 ? h2p - h1p - 360 : h2p - h1p + 360;
    }

    var dHp = 2 * Math.Sqrt(c1p * c2p) * Math.Sin(dhp * rad / 2);
    var lpm = (l1 + l2) / 2;
    var cpm = (c1p + c2p) / 2;
    var hpm = h1p + h2p;
    if (c1p * c2p != 0)
    {
      hpm = Math.Abs(h1p - h2p) <= 180 ? (h1p + h2p) / 2 : h1p + h2p < 360 ? (h1p + h2p + 360) / 2 : (h1p + h2p - 360) / 2;
    }

    var t = 1 - 0.17 * Math.Cos((hpm - 30) * rad) + 0.24 * Math.Cos(2 * hpm * rad) + 0.32 * Math.Cos((3 * hpm + 6) * rad) - 0.2 * Math.Cos((4 * hpm - 63) * rad);
    var dTheta = 30 * Math.Exp(-Math.Pow((hpm - 275) / 25, 2));
    var rc = 2 * Math.Sqrt(Math.Pow(cpm, 7) / (Math.Pow(cpm, 7) + Math.Pow(25, 7)));
    var sl = 1 + 0.015 * Math.Pow(lpm - 50, 2) / Math.Sqrt(20 + Math.Pow(lpm - 50, 2));
    var sc = 1 + 0.045 * cpm;
    var sh = 1 + 0.015 * cpm * t;
    var rt = -Math.Sin(2 * dTheta * rad) * rc;
    return Math.Sqrt(Math.Pow(dLp / sl, 2) + Math.Pow(dCp / sc, 2) + Math.Pow(dHp / sh, 2) + rt * (dCp / sc) * (dHp / sh));
  }

  /// <summary>The length of (x, y), scaled and summed with compensation as the reference runtime computes it.</summary>
  public static double Hypot(double x, double y)
  {
    var ax = Math.Abs(x);
    var ay = Math.Abs(y);
    var max = Math.Max(ax, ay);
    if (max == 0 || double.IsNaN(max))
    {
      return max;
    }

    if (double.IsInfinity(max))
    {
      return double.PositiveInfinity;
    }

    var sum = 0d;
    var compensation = 0d;
    Add(ax);
    Add(ay);
    return Math.Sqrt(sum) * max;

    void Add(double value)
    {
      var n = value / max;
      var summand = n * n - compensation;
      var preliminary = sum + summand;
      compensation = preliminary - sum - summand;
      sum = preliminary;
    }
  }

  /// <summary>Rounds half up (towards positive infinity), exactly.</summary>
  public static double Round(double value)
  {
    var floor = Math.Floor(value);
    return value - floor >= 0.5 ? floor + 1 : floor;
  }

  private static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

  private static double Gamma(double c) => c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;

  private static double F(double t) => t > 216d / 24389 ? Math.Cbrt(t) : 841d / 108 * t + 4d / 29;

  private static double FInverse(double t) => t > 6d / 29 ? Math.Pow(t, 3) : 108d / 841 * (t - 4d / 29);
}
