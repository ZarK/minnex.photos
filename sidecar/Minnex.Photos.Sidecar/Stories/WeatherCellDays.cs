using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The weather service's three APIs.</summary>
public enum WeatherApi : byte
{
  Forecast = 0,
  HistoricalForecast = 1,
  Archive = 2,
}

/// <summary>The hourly variable sets, largest first; a smaller set answers after an HTTP 400.</summary>
public enum WeatherVariableSet : byte
{
  Full = 0,
  Archive = 1,
  Universal = 2,
}

/// <summary>
/// A weather cell: a position rounded to 0.05° × 0.05° (about 5.5 km north to south). Only the cell centre, with 2
/// decimals, ever leaves the machine.
/// </summary>
public readonly record struct WeatherCell(int LatitudeSteps, int LongitudeSteps)
{
  public const int StepsPerDegree = 20;

  public double Latitude => LatitudeSteps / (double)StepsPerDegree;

  public double Longitude => LongitudeSteps / (double)StepsPerDegree;

  public static WeatherCell Of(GeoPoint position) =>
      new((int)GeoMath.RoundHalfUp(position.Latitude * StepsPerDegree), (int)GeoMath.RoundHalfUp(position.Longitude * StepsPerDegree));

  public string LatitudeText => Latitude.ToString("0.00", CultureInfo.InvariantCulture);

  public string LongitudeText => Longitude.ToString("0.00", CultureInfo.InvariantCulture);

  public override string ToString() => $"{LatitudeText},{LongitudeText}";
}

/// <summary>
/// The raw weather of one cell and local date: the 24 local hours of every hourly variable, the daily values, and
/// where they came from. A value the variable set did not include, or the service left empty, is missing (NaN),
/// never zero. Sunrise and sunset are minutes after local midnight.
/// </summary>
public sealed class WeatherCellDay
{
  public const int Hours = 24;

  public static readonly IReadOnlyList<string> HourlyVariables =
  [
      "temperature_2m", "apparent_temperature", "relative_humidity_2m", "dew_point_2m", "precipitation", "rain", "showers", "snowfall",
      "snow_depth", "weather_code", "cloud_cover", "cloud_cover_low", "cloud_cover_mid", "cloud_cover_high", "wind_speed_10m", "wind_direction_10m",
      "wind_gusts_10m", "surface_pressure", "pressure_msl", "visibility", "is_day", "sunshine_duration", "shortwave_radiation", "uv_index",
  ];

  public static readonly IReadOnlyList<string> DailyVariables =
  [
      "weather_code", "temperature_2m_max", "temperature_2m_min", "apparent_temperature_max", "apparent_temperature_min", "sunrise", "sunset",
      "daylight_duration", "sunshine_duration", "precipitation_sum", "rain_sum", "snowfall_sum", "precipitation_hours", "wind_speed_10m_max", "wind_gusts_10m_max",
  ];

  private static readonly Dictionary<string, int> HourlyIndex = HourlyVariables.Select((name, index) => (name, index)).ToDictionary(entry => entry.name, entry => entry.index, StringComparer.Ordinal);
  private static readonly Dictionary<string, int> DailyIndex = DailyVariables.Select((name, index) => (name, index)).ToDictionary(entry => entry.name, entry => entry.index, StringComparer.Ordinal);

  public WeatherCellDay(WeatherApi api, string model, WeatherVariableSet variableSet, bool partial, string? timeZone, int utcOffsetSeconds, double? elevation)
  {
    Api = api;
    Model = model;
    VariableSet = variableSet;
    Partial = partial;
    TimeZone = timeZone;
    UtcOffsetSeconds = utcOffsetSeconds;
    Elevation = elevation;
    Hourly = new double[HourlyVariables.Count][];
    Daily = Enumerable.Repeat(double.NaN, DailyVariables.Count).ToArray();
  }

  public WeatherApi Api { get; }

  public string Model { get; }

  public WeatherVariableSet VariableSet { get; }

  /// <summary>A smaller variable set than the API's first one answered.</summary>
  public bool Partial { get; }

  /// <summary>The IANA time zone the service found for the cell, kept as a check on the local date.</summary>
  public string? TimeZone { get; }

  public int UtcOffsetSeconds { get; }

  public double? Elevation { get; }

  /// <summary>Per hourly variable (by <see cref="HourlyVariables"/> index): 24 values, or null when the set did not include it.</summary>
  internal double[]?[] Hourly { get; }

  internal double[] Daily { get; }

  public double? Hour(string variable, int hour)
  {
    if (!HourlyIndex.TryGetValue(variable, out var index) || Hourly[index] is not { } values || hour is < 0 or >= Hours)
    {
      return null;
    }

    return double.IsNaN(values[hour]) ? null : values[hour];
  }

  public double? Day(string variable) =>
      DailyIndex.TryGetValue(variable, out var index) && !double.IsNaN(Daily[index]) ? Daily[index] : null;

  public void SetHour(string variable, int hour, double? value)
  {
    if (!HourlyIndex.TryGetValue(variable, out var index) || hour is < 0 or >= Hours)
    {
      return;
    }

    Hourly[index] ??= Enumerable.Repeat(double.NaN, Hours).ToArray();
    Hourly[index]![hour] = value ?? double.NaN;
  }

  public void SetDay(string variable, double? value)
  {
    if (DailyIndex.TryGetValue(variable, out var index))
    {
      Daily[index] = value ?? double.NaN;
    }
  }
}

/// <summary>
/// The compact binary form of a cell day for the per-cell-day cache: hourly values as 16-bit integers at a fixed
/// scale per variable, daily values as 32-bit integers, a missing value as the type's minimum. About 1.2 KB a day
/// with every variable, against roughly ten times that as JSON.
/// </summary>
public static class WeatherCellDayCodec
{
  public const byte FormatVersion = 1;

  // Scale per hourly variable, in HourlyVariables order: stored = round(value × scale).
  private static readonly double[] HourlyScale =
  [
      10, 10, 1, 10, 100, 100, 100, 100,
      100, 1, 1, 1, 1, 1, 10, 1,
      10, 10, 10, 0.1, 1, 1, 10, 100,
  ];

  // Scale per daily variable, in DailyVariables order.
  private static readonly double[] DailyScale = [1, 10, 10, 10, 10, 1, 1, 1, 1, 100, 100, 100, 10, 10, 10];

  public static byte[] Encode(WeatherCellDay day)
  {
    ArgumentNullException.ThrowIfNull(day);
    var zone = Encoding.UTF8.GetBytes(day.TimeZone ?? string.Empty);
    if (zone.Length > byte.MaxValue)
    {
      throw new ArgumentException("A time-zone name longer than 255 bytes cannot be stored.", nameof(day));
    }

    var model = Encoding.UTF8.GetBytes(day.Model);
    var hourlyMask = 0u;
    var present = 0;
    for (var index = 0; index < day.Hourly.Length; index++)
    {
      if (day.Hourly[index] is not null)
      {
        hourlyMask |= 1u << index;
        present++;
      }
    }

    var dailyMask = (ushort)0;
    var dailyPresent = 0;
    for (var index = 0; index < day.Daily.Length; index++)
    {
      if (!double.IsNaN(day.Daily[index]))
      {
        dailyMask |= (ushort)(1 << index);
        dailyPresent++;
      }
    }

    var length = 1 + 1 + 1 + 1 + 4 + 4 + 1 + model.Length + 1 + zone.Length + 4 + (present * WeatherCellDay.Hours * 2) + 2 + (dailyPresent * 4);
    var bytes = new byte[length];
    var span = bytes.AsSpan();
    span[0] = FormatVersion;
    span[1] = (byte)day.Api;
    span[2] = (byte)day.VariableSet;
    span[3] = day.Partial ? (byte)1 : (byte)0;
    BinaryPrimitives.WriteInt32LittleEndian(span[4..], day.UtcOffsetSeconds);
    BinaryPrimitives.WriteInt32LittleEndian(span[8..], day.Elevation is { } elevation ? (int)Math.Round(elevation * 10) : int.MinValue);
    var offset = 12;
    span[offset++] = (byte)model.Length;
    model.CopyTo(span[offset..]);
    offset += model.Length;
    span[offset++] = (byte)zone.Length;
    zone.CopyTo(span[offset..]);
    offset += zone.Length;
    BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], hourlyMask);
    offset += 4;
    for (var index = 0; index < day.Hourly.Length; index++)
    {
      if (day.Hourly[index] is not { } values)
      {
        continue;
      }

      foreach (var value in values)
      {
        BinaryPrimitives.WriteInt16LittleEndian(span[offset..], ToShort(value, HourlyScale[index]));
        offset += 2;
      }
    }

    BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], dailyMask);
    offset += 2;
    for (var index = 0; index < day.Daily.Length; index++)
    {
      if (double.IsNaN(day.Daily[index]))
      {
        continue;
      }

      BinaryPrimitives.WriteInt32LittleEndian(span[offset..], (int)Math.Round(day.Daily[index] * DailyScale[index]));
      offset += 4;
    }

    return bytes;
  }

  public static WeatherCellDay Decode(ReadOnlySpan<byte> bytes)
  {
    if (bytes.Length < 13 || bytes[0] != FormatVersion)
    {
      throw new FormatException("The weather cell day has an unknown format.");
    }

    var api = (WeatherApi)bytes[1];
    var variableSet = (WeatherVariableSet)bytes[2];
    var partial = bytes[3] == 1;
    var utcOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
    var elevationTenths = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]);
    var offset = 12;
    var modelLength = bytes[offset++];
    var model = Encoding.UTF8.GetString(bytes.Slice(offset, modelLength));
    offset += modelLength;
    var zoneLength = bytes[offset++];
    var zone = Encoding.UTF8.GetString(bytes.Slice(offset, zoneLength));
    offset += zoneLength;
    var day = new WeatherCellDay(api, model, variableSet, partial, zone.Length == 0 ? null : zone, utcOffset, elevationTenths == int.MinValue ? null : elevationTenths / 10.0);
    var hourlyMask = BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    offset += 4;
    for (var index = 0; index < WeatherCellDay.HourlyVariables.Count; index++)
    {
      if ((hourlyMask & (1u << index)) == 0)
      {
        continue;
      }

      var values = new double[WeatherCellDay.Hours];
      for (var hour = 0; hour < WeatherCellDay.Hours; hour++)
      {
        var stored = BinaryPrimitives.ReadInt16LittleEndian(bytes[offset..]);
        values[hour] = stored == short.MinValue ? double.NaN : stored / HourlyScale[index];
        offset += 2;
      }

      day.Hourly[index] = values;
    }

    var dailyMask = BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    offset += 2;
    for (var index = 0; index < WeatherCellDay.DailyVariables.Count; index++)
    {
      if ((dailyMask & (1 << index)) == 0)
      {
        continue;
      }

      day.Daily[index] = BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]) / DailyScale[index];
      offset += 4;
    }

    if (offset != bytes.Length)
    {
      throw new FormatException("The weather cell day has trailing bytes.");
    }

    return day;
  }

  private static short ToShort(double value, double scale)
  {
    if (double.IsNaN(value))
    {
      return short.MinValue;
    }

    var scaled = Math.Round(value * scale);
    if (scaled <= short.MinValue || scaled > short.MaxValue)
    {
      throw new ArgumentOutOfRangeException(nameof(value), value, "A weather value is outside the range its variable can store.");
    }

    return (short)scaled;
  }
}
