// The order of minnex items by capture time as one 64-bit key: the local calendar day of the
// capture (the wall-clock date where the photo was taken, never converted to the viewer's zone) and
// the milliseconds into that day. A minnex item known only to the day has no time to sort by; it
// takes the last value of its day, so it sorts after every timed item of that day in time order
// and comes first in "Newest first". A rough date sorts at its representative moment, which the
// caller passes as an ordinary day and time. Undated minnex items have no key and always sort last.

namespace Minnex.Photos.Sidecar;

internal static class CaptureSortKey
{
  /// <summary>The key of a minnex item without a date.</summary>
  public const long Undated = long.MaxValue;

  /// <summary>The millisecond value of a date-only minnex item: after every real time of its day.</summary>
  public const int DateOnlyMillisecond = 86_400_000;

  /// <summary>The key span of one day: every millisecond of it plus the date-only value.</summary>
  public const long DaySpan = DateOnlyMillisecond + 1L;

  /// <summary>The key of a capture on a local day, at a local time of day or, without one, as a date-only item.</summary>
  public static long From(DateOnly day, TimeOnly? time) =>
      day.DayNumber * DaySpan + (time is { } value ? value.Ticks / TimeSpan.TicksPerMillisecond : DateOnlyMillisecond);

  /// <summary>The key of a local wall-clock date and time.</summary>
  public static long From(DateTime localTime) => From(DateOnly.FromDateTime(localTime), TimeOnly.FromDateTime(localTime));

  public static bool IsDated(long key) => key != Undated;

  /// <summary>The local calendar day of a dated key.</summary>
  public static DateOnly DayOf(long key) => DateOnly.FromDayNumber(DayNumberOf(key));

  /// <summary>The day number (days since 1 January of year 1) of a dated key.</summary>
  public static int DayNumberOf(long key) => (int)(key / DaySpan);

  public static bool IsDateOnly(long key) => key != Undated && key % DaySpan == DateOnlyMillisecond;

  /// <summary>The milliseconds since the start of year 1 of a key with a time of day, so two keys a midnight apart differ by their real time.</summary>
  public static long Milliseconds(long key) => DayNumberOf(key) * (long)DateOnlyMillisecond + key % DaySpan;
}
