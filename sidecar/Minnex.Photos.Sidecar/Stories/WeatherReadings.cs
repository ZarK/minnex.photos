namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The weather a minnex item has, or why it has none.</summary>
public enum WeatherState
{
  Hour,
  Day,
  NoDate,
  RoughDate,
  NoLocation,
  Off,
  Pending,
  Unreachable,
  NoData,
}

/// <summary>The day's values of a reading: temperatures °C, precipitation mm, snow cm, wind km/h, durations in minutes, sunrise and sunset as <c>HH:MM</c>.</summary>
public sealed record WeatherDayValues(
    int? Code,
    string Condition,
    string Detail,
    double? High,
    double? Low,
    double? FeelsHigh,
    double? FeelsLow,
    double? Precipitation,
    double? Rain,
    double? Snow,
    double? PrecipitationHours,
    double? WindMax,
    double? GustMax,
    int? DaylightMinutes,
    int? SunshineMinutes,
    string? Sunrise,
    string? Sunset);

/// <summary>
/// The weather at the hour a minnex item was taken. Values the variable set did not include are null, never zero.
/// <see cref="Hour"/> is the hour read (<c>HH:00</c>), from the next day when the capture was at 23:30 or later.
/// </summary>
public sealed record WeatherHourReading(
    int? Code,
    string Condition,
    string Detail,
    double? Temperature,
    double? FeelsLike,
    double? Humidity,
    double? DewPoint,
    double? Precipitation,
    double? Rain,
    double? Showers,
    double? Snowfall,
    double? SnowDepth,
    double? CloudCover,
    double? CloudLow,
    double? CloudMid,
    double? CloudHigh,
    double? Wind,
    double? WindDirection,
    double? Gusts,
    double? PressureSeaLevel,
    double? PressureSurface,
    double? Visibility,
    double? UvIndex,
    bool? IsDay,
    int? SunshineMinutes,
    double? Radiation,
    string Hour,
    double SunElevation,
    int? MinutesFromSunrise,
    int? MinutesToSunset,
    WeatherDayValues Day,
    WeatherApi Api,
    string Model,
    string? TimeZone,
    bool Partial);

/// <summary>The whole-day reading of an item known only to the day: the day values and the condition from the daily code.</summary>
public sealed record WeatherDayReading(WeatherDayValues Day, WeatherApi Api, string Model, string? TimeZone, bool Partial);

/// <summary>Readings from cached cell days, and the values derived from them.</summary>
public static class WeatherReadings
{
  private static readonly Dictionary<int, (string Condition, string Detail)> Wmo = new()
  {
    [0] = ("clear", "Clear sky"),
    [1] = ("clear", "Mainly clear"),
    [2] = ("cloudy", "Partly cloudy"),
    [3] = ("cloudy", "Overcast"),
    [45] = ("fog", "Fog"),
    [48] = ("fog", "Rime fog"),
    [51] = ("rain", "Light drizzle"),
    [53] = ("rain", "Drizzle"),
    [55] = ("rain", "Dense drizzle"),
    [56] = ("rain", "Freezing drizzle"),
    [57] = ("rain", "Freezing drizzle"),
    [61] = ("rain", "Light rain"),
    [63] = ("rain", "Moderate rain"),
    [65] = ("rain", "Heavy rain"),
    [66] = ("rain", "Freezing rain"),
    [67] = ("rain", "Freezing rain"),
    [71] = ("snow", "Light snow"),
    [73] = ("snow", "Moderate snow"),
    [75] = ("snow", "Heavy snow"),
    [77] = ("snow", "Snow grains"),
    [80] = ("rain", "Light showers"),
    [81] = ("rain", "Showers"),
    [82] = ("rain", "Violent showers"),
    [85] = ("snow", "Light snow showers"),
    [86] = ("snow", "Heavy snow showers"),
    [95] = ("thunder", "Thunderstorm"),
    [96] = ("thunder", "Thunderstorm with hail"),
    [99] = ("thunder", "Thunderstorm with hail"),
  };

  /// <summary>The condition and detail of a WMO weather code; any other code is unknown.</summary>
  public static (string Condition, string Detail) Condition(int? code) =>
      code is { } value && Wmo.TryGetValue(value, out var known) ? known : ("unknown", "Unknown");

  /// <summary>
  /// The reading at the nearest hour of a local capture time (30 minutes or more rounds up). Hour 24 reads the next
  /// day's hour 0 when that cell day is cached, else hour 23. Null ("No data for that hour") when both the code and
  /// the temperature are missing at that hour. <paramref name="position"/> is the location used, not the cell centre.
  /// </summary>
  public static WeatherHourReading? Hour(WeatherCellDay day, WeatherCellDay? nextDay, DateTime local, GeoPoint position)
  {
    ArgumentNullException.ThrowIfNull(day);
    var source = day;
    var hour = local.Minute >= 30 ? local.Hour + 1 : local.Hour;
    if (hour == 24)
    {
      if (nextDay is not null)
      {
        source = nextDay;
        hour = 0;
      }
      else
      {
        hour = 23;
      }
    }

    double? Value(string variable) => source.Hour(variable, hour);
    var code = Value("weather_code") is { } codeValue ? (int)codeValue : (int?)null;
    if (code is null && Value("temperature_2m") is null)
    {
      return null;
    }

    var (condition, detail) = Condition(code);
    var dayValues = DayValues(day);
    var minute = (local.Hour * 60) + local.Minute;
    var sunrise = day.Day("sunrise");
    var sunset = day.Day("sunset");
    var noon = sunrise is { } rise && sunset is { } set && set > rise
        ? (rise + set) / 2
        : (12 * 60) - (position.Longitude / 15 * 60) + (day.UtcOffsetSeconds / 60.0);
    var isDay = Value("is_day");
    var sunshine = Value("sunshine_duration");
    return new WeatherHourReading(
        code,
        condition,
        detail,
        Round1(Value("temperature_2m")),
        Round1(Value("apparent_temperature")),
        Value("relative_humidity_2m"),
        Round1(Value("dew_point_2m")),
        Round1(Value("precipitation")),
        Round1(Value("rain")),
        Round1(Value("showers")),
        Round1(Value("snowfall")),
        Value("snow_depth"),
        Value("cloud_cover"),
        Value("cloud_cover_low"),
        Value("cloud_cover_mid"),
        Value("cloud_cover_high"),
        Round1(Value("wind_speed_10m")),
        Value("wind_direction_10m"),
        Round1(Value("wind_gusts_10m")),
        Round1(Value("pressure_msl")),
        Round1(Value("surface_pressure")),
        Value("visibility"),
        Round1(Value("uv_index")),
        isDay is null ? null : isDay.Value != 0,
        sunshine is null ? null : (int)GeoMath.RoundHalfUp(sunshine.Value / 60),
        Value("shortwave_radiation"),
        $"{hour:00}:00",
        SunElevation(position.Latitude, local.DayOfYear, minute, noon),
        sunrise is { } r ? minute - (int)r : null,
        sunset is { } s ? (int)s - minute : null,
        dayValues,
        day.Api,
        day.Model,
        day.TimeZone,
        day.Partial);
  }

  /// <summary>The whole-day reading from the daily values alone; null ("No data for that day") when the daily code, high and low are all missing.</summary>
  public static WeatherDayReading? WholeDay(WeatherCellDay day)
  {
    ArgumentNullException.ThrowIfNull(day);
    if (day.Day("weather_code") is null && day.Day("temperature_2m_max") is null && day.Day("temperature_2m_min") is null)
    {
      return null;
    }

    return new WeatherDayReading(DayValues(day), day.Api, day.Model, day.TimeZone, day.Partial);
  }

  /// <summary>
  /// The sun's elevation in degrees (to 0.1): declination −23.44° × cos(2π (day of year + 10) / 365); hour angle
  /// 15° per hour from solar noon, with noon the midpoint of the day's own sunrise and sunset.
  /// </summary>
  public static double SunElevation(double latitude, int dayOfYear, double localMinutes, double noonMinutes)
  {
    const double radians = Math.PI / 180;
    var declination = -23.44 * Math.Cos(2 * Math.PI * (dayOfYear + 10) / 365);
    var hourAngle = (localMinutes - noonMinutes) / 60 * 15;
    var sine = (Math.Sin(latitude * radians) * Math.Sin(declination * radians))
        + (Math.Cos(latitude * radians) * Math.Cos(declination * radians) * Math.Cos(hourAngle * radians));
    return GeoMath.RoundHalfUp(Math.Asin(Math.Clamp(sine, -1, 1)) / radians * 10) / 10;
  }

  /// <summary>Dawn, Morning, Afternoon, Evening, Dusk or Night from the local minute and the day's sunrise and sunset.</summary>
  public static string PartOfDay(int minute, int? sunrise, int? sunset, double sunElevation)
  {
    if (sunrise is not { } rise || sunset is not { } set || set <= rise)
    {
      return sunElevation > 0 ? minute < 12 * 60 ? "Morning" : "Afternoon" : "Night";
    }

    if (minute < rise - 60 || minute >= set + 60)
    {
      return "Night";
    }

    if (minute < rise + 30)
    {
      return "Dawn";
    }

    if (minute < 12 * 60 && minute < set - 60)
    {
      return "Morning";
    }

    if (minute < set - 60)
    {
      return "Afternoon";
    }

    return minute < set - 30 ? "Evening" : "Dusk";
  }

  /// <summary>Daylight, Golden hour, Blue hour, Twilight or Dark from the sun's elevation.</summary>
  public static string Light(double sunElevation) => sunElevation switch
  {
    >= 6 => "Daylight",
    >= -4 => "Golden hour",
    >= -6 => "Blue hour",
    >= -12 => "Twilight",
    _ => "Dark",
  };

  private static WeatherDayValues DayValues(WeatherCellDay day)
  {
    var code = day.Day("weather_code") is { } value ? (int)value : (int?)null;
    var (condition, detail) = Condition(code);
    return new WeatherDayValues(
        code,
        condition,
        detail,
        Round1(day.Day("temperature_2m_max")),
        Round1(day.Day("temperature_2m_min")),
        Round1(day.Day("apparent_temperature_max")),
        Round1(day.Day("apparent_temperature_min")),
        Round1(day.Day("precipitation_sum")),
        Round1(day.Day("rain_sum")),
        Round1(day.Day("snowfall_sum")),
        day.Day("precipitation_hours"),
        Round1(day.Day("wind_speed_10m_max")),
        Round1(day.Day("wind_gusts_10m_max")),
        day.Day("daylight_duration") is { } daylight ? (int)GeoMath.RoundHalfUp(daylight / 60) : null,
        day.Day("sunshine_duration") is { } sunshine ? (int)GeoMath.RoundHalfUp(sunshine / 60) : null,
        Clock(day.Day("sunrise")),
        Clock(day.Day("sunset")));
  }

  private static string? Clock(double? minutes) =>
      minutes is { } value ? $"{(int)value / 60:00}:{(int)value % 60:00}" : null;

  private static double? Round1(double? value) => value is { } number ? GeoMath.RoundHalfUp(number * 10) / 10 : null;
}
