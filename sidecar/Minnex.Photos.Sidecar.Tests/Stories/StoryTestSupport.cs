using Minnex.Photos.Sidecar.Stories;

internal static class StoryTestSupport
{
  /// <summary>Metres per degree of latitude on the story sphere: 2π × 6,371 km ÷ 360.</summary>
  public const double MetresPerDegree = 2 * Math.PI * GeoMath.EarthRadiusMetres / 360;

  public static void Check(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static void Near(double actual, double expected, double tolerance, string message) =>
      Check(Math.Abs(actual - expected) <= tolerance, $"{message} Expected {expected} ± {tolerance}, got {actual}.");

  public static void Equal<T>(T actual, T expected, string message) =>
      Check(EqualityComparer<T>.Default.Equals(actual, expected), $"{message} Expected '{expected}', got '{actual}'.");

  public static void Throws<TException>(Action action, string message)
      where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  public static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) =>
      new(year, month, day, hour, minute, second, DateTimeKind.Utc);

  public static DateTime Local(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) =>
      new(year, month, day, hour, minute, second, DateTimeKind.Unspecified);

  public static StoryCaptureTime At(int year, int month, int day, int hour, int minute = 0, int second = 0, int? offsetMinutes = null) =>
      StoryCaptureTime.At(Local(year, month, day, hour, minute, second), CaptureSource.Camera, offsetMinutes);

  /// <summary>A position <paramref name="metresNorth"/> north of a start point, along its meridian.</summary>
  public static GeoPoint North(GeoPoint start, double metresNorth) =>
      new(start.Latitude + (metresNorth / MetresPerDegree), start.Longitude);
}
