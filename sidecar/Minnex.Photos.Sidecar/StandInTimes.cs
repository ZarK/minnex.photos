using System.Globalization;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Stand-in times: the clock times that exports and old tools wrote into files that had no time of
/// day. A time of exactly 16:00:00 with no fraction of a second, a fraction of only zeros, or the
/// fraction .777, and a time of exactly 00:00:00 with no fraction or a fraction of only zeros, say
/// only which day it was. They are date-only evidence and never a moment.
/// </summary>
public static class StandInTimes
{
  // The clock time after the date ("2014:07:12 16:00:00.777", "2014-07-12T16:00:00"), never the date itself.
  private static readonly Regex ClockWithFraction = new(@"[ T](\d{2}):(\d{2}):(\d{2})(?:[.,](\d+))?", RegexOptions.CultureInvariant);

  /// <summary>
  /// True when a capture time is a stand-in. The clock time comes from the normalized value, which
  /// keeps the time as written; the fraction comes from the value as the tool gave it, because
  /// normalized values are whole seconds.
  /// </summary>
  public static bool IsStandIn(string? normalizedValue, string? rawValue)
  {
    if (ClockOf(normalizedValue) is not { } clock)
    {
      return false;
    }

    var fraction = FractionOf(rawValue);
    var noFraction = fraction is null || IsAllZeros(fraction);
    return clock switch
    {
      (16, 0, 0) => noFraction || fraction!.TrimEnd('0') == "777",
      (0, 0, 0) => noFraction,
      _ => false,
    };
  }

  /// <summary>
  /// The digits of the fraction of a second written after the clock time of a value, as written
  /// ("034" stays "034"); null when the value has none.
  /// </summary>
  public static string? FractionOf(string? value)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      return null;
    }

    var match = ClockWithFraction.Match(value);
    return match.Success && match.Groups[4].Success ? match.Groups[4].Value : null;
  }

  /// <summary>A fraction that counts: digits that are not all zeros. Some cameras always write "00".</summary>
  public static string? RealFraction(string? digits) =>
          string.IsNullOrEmpty(digits) || IsAllZeros(digits) || !digits.All(char.IsAsciiDigit) ? null : digits;

  /// <summary>A fraction's digits as seconds: "34" is 0.34 s.</summary>
  public static double FractionSeconds(string digits) =>
          double.Parse("0." + digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

  private static (int Hour, int Minute, int Second)? ClockOf(string? normalizedValue)
  {
    if (string.IsNullOrWhiteSpace(normalizedValue) || ClockWithFraction.Match(normalizedValue) is not { Success: true } match)
    {
      return null;
    }

    return (
            int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture));
  }

  private static bool IsAllZeros(string digits) => digits.All(character => character == '0');
}
