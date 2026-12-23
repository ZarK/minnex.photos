using System.Globalization;
using System.Text;

/// <summary>A Rond visit export for tests; every value is made up for the test.</summary>
internal static class SyntheticRondExports
{
  /// <summary>A Rond visit export as the app writes it: offsets without a colon, a byte order mark, tags and notes.</summary>
  public static string RondVisits(IEnumerable<(string Place, DateTime ArrivalUtc, DateTime DepartureUtc, string Zone, string Latitude, string Longitude)> visits)
  {
    var text = new StringBuilder("﻿Activity,Place,Arrival Time,Departure Time,Time Zone,Latitude,Longitude,Tags,Note\n");
    foreach (var (place, arrival, departure, zone, latitude, longitude) in visits)
    {
      var info = TimeZoneInfo.FindSystemTimeZoneById(zone);
      text.Append(CultureInfo.InvariantCulture, $"Visit,\"{place}\",{Local(arrival, info)},{Local(departure, info)},{zone},{latitude},{longitude},,\n");
    }

    return text.ToString();
  }

  private static string Local(DateTime utc, TimeZoneInfo zone)
  {
    var offset = zone.GetUtcOffset(utc);
    var local = utc + offset;
    var sign = offset < TimeSpan.Zero ? "-" : "+";
    return local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + sign + offset.Duration().ToString("hhmm", CultureInfo.InvariantCulture);
  }
}
