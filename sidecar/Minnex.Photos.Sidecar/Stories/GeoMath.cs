namespace Minnex.Photos.Sidecar.Stories;

/// <summary>A position in WGS 84 decimal degrees.</summary>
public readonly record struct GeoPoint(double Latitude, double Longitude)
{
  /// <summary>Exactly 0, 0 is written by devices that had no fix; it is not a position.</summary>
  public bool IsNullIsland => Latitude == 0 && Longitude == 0;
}

/// <summary>
/// Distances and directions on the earth as the time and place stories measure them: great-circle
/// metres on a sphere of radius 6,371 km, and the equirectangular metres of route simplification.
/// </summary>
public static class GeoMath
{
  public const double EarthRadiusMetres = 6_371_000;

  /// <summary>Metres per degree of latitude on the equirectangular projection routes are simplified on.</summary>
  public const double MetresPerDegreeLatitude = 110_540;

  /// <summary>Metres per degree of longitude at the equator on that projection.</summary>
  public const double MetresPerDegreeLongitude = 111_320;

  private const double Radians = Math.PI / 180;

  public static double Metres(GeoPoint a, GeoPoint b) => Metres(a.Latitude, a.Longitude, b.Latitude, b.Longitude);

  public static double Metres(double latitudeA, double longitudeA, double latitudeB, double longitudeB)
  {
    var sinLatitude = Math.Sin((latitudeB - latitudeA) * Radians / 2);
    var sinLongitude = Math.Sin((longitudeB - longitudeA) * Radians / 2);
    var h = (sinLatitude * sinLatitude) + (Math.Cos(latitudeA * Radians) * Math.Cos(latitudeB * Radians) * sinLongitude * sinLongitude);
    return 2 * EarthRadiusMetres * Math.Asin(Math.Sqrt(Math.Min(1, h)));
  }

  /// <summary>The initial great-circle bearing from one point to another, in degrees clockwise from north (0 to 360).</summary>
  public static double InitialBearingDegrees(GeoPoint from, GeoPoint to)
  {
    var y = Math.Sin((to.Longitude - from.Longitude) * Radians) * Math.Cos(to.Latitude * Radians);
    var x = (Math.Cos(from.Latitude * Radians) * Math.Sin(to.Latitude * Radians))
        - (Math.Sin(from.Latitude * Radians) * Math.Cos(to.Latitude * Radians) * Math.Cos((to.Longitude - from.Longitude) * Radians));
    return ((Math.Atan2(y, x) / Radians) + 360) % 360;
  }

  /// <summary>Rounds halves up, toward positive infinity, the way the timeline's shown numbers round (2.5 to 3, -2.5 to -2).</summary>
  public static double RoundHalfUp(double value) => Math.Floor(value + 0.5);
}
