using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>Parsing and formatting of the dates and times user intent stores.</summary>
internal static class IntentText
{
  public const string LocalDateTimeFormat = "yyyy-MM-dd'T'HH:mm:ss";

  public static string FormatUtc(DateTimeOffset value) =>
      value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  /// <summary>A local wall-clock time to the second, <c>YYYY-MM-DDTHH:MM:SS</c>, with no zone.</summary>
  public static bool TryParseLocalDateTime(string text, out DateTime value) =>
      DateTime.TryParseExact(text, LocalDateTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

  public static bool TryParseDate(string text, out DateOnly value) =>
      DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

  /// <summary>A month, <c>YYYY-MM</c>, as periods of homes and stints store it.</summary>
  public static bool TryParseMonth(string text, out DateOnly value) =>
      DateOnly.TryParseExact(text + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

  /// <summary>A birth or death value: a year (<c>YYYY</c>) or a full date (<c>YYYY-MM-DD</c>).</summary>
  public static bool TryParseLifeDate(string text, out int year, out DateOnly? date)
  {
    date = null;
    year = 0;
    if (text.Length == 4)
    {
      return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out year);
    }

    if (text.Length == 10 && TryParseDate(text, out var full))
    {
      date = full;
      year = full.Year;
      return true;
    }

    return false;
  }

  public static string FormatLocalDateTime(DateTime value) => value.ToString(LocalDateTimeFormat, CultureInfo.InvariantCulture);

  public static string FormatMonth(int year, int month) =>
      year.ToString("0000", CultureInfo.InvariantCulture) + "-" + month.ToString("00", CultureInfo.InvariantCulture);
}
