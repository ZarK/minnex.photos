using System.Globalization;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>Where the weather of an item was read, in the order the rules try.</summary>
public enum WeatherLocationSource
{
  User,
  Gps,
  Route,
  Inferred,
  Place,
  Nearby,
}

/// <summary>
/// A minnex item as the weather lookup reads it. <see cref="HandRoutePosition"/> is a position on a workout route
/// the user set for it; <see cref="Inferred"/> its inferred place; <see cref="PlaceIds"/> its named places, finest
/// first.
/// </summary>
public sealed record WeatherItem(
    long ItemId,
    StoryCaptureTime Time,
    GeoPoint? UserPosition = null,
    GeoPoint? Gps = null,
    GeoPoint? HandRoutePosition = null,
    InferredPlace? Inferred = null,
    IReadOnlyList<string>? PlaceIds = null);

/// <summary>The location a reading uses, and which rule gave it.</summary>
public sealed record WeatherLocation(GeoPoint Position, WeatherLocationSource Source, InferredPlaceSource? InferredKind = null)
{
  public WeatherCell Cell => WeatherCell.Of(Position);
}

/// <summary>
/// What the weather lookup needs for one item: the location, the cell days, and the weather key; or the state that
/// says why there is none (<see cref="WeatherState.NoDate"/>, <see cref="WeatherState.RoughDate"/>,
/// <see cref="WeatherState.NoLocation"/>).
/// </summary>
public sealed record WeatherNeed(long ItemId, WeatherState? Missing, WeatherLocation? Location, string? Key, IReadOnlyList<DateOnly> Days, bool WholeDay, DateTime? Local = null);

/// <summary>
/// Finds the location of each item's weather: a position the user gave; its own GPS; a position on a workout route
/// the user set; its inferred place (not one saved while there); the centre of its named place (the mean of the GPS
/// items in that place); the GPS item nearest in time within 2 hours. The key changes whenever an input changes.
/// A moment on the UTC clock (written in UTC, its place's zone not known) is read in the time zone at the location
/// found, since the local date decides which cell day to ask for.
/// </summary>
public sealed class WeatherLocations
{
  public const int NearbyHours = 2;

  private readonly Dictionary<string, GeoPoint> centres;
  private readonly long[] gpsClocks;
  private readonly GeoPoint[] gpsPositions;
  private readonly Func<GeoPoint, string?>? zoneAt;

  /// <param name="zoneAt">The time zone at a position (offline zone outlines), or null when none are installed.</param>
  public WeatherLocations(IReadOnlyList<WeatherItem> items, Func<GeoPoint, string?>? zoneAt = null)
  {
    ArgumentNullException.ThrowIfNull(items);
    this.zoneAt = zoneAt;
    var sums = new Dictionary<string, (double Latitude, double Longitude, int Count)>(StringComparer.Ordinal);
    var gps = new List<(long Clock, GeoPoint Position)>();
    foreach (var item in items)
    {
      if (item.Gps is not { IsNullIsland: false } position)
      {
        continue;
      }

      foreach (var place in item.PlaceIds ?? [])
      {
        var sum = sums.GetValueOrDefault(place);
        sums[place] = (sum.Latitude + position.Latitude, sum.Longitude + position.Longitude, sum.Count + 1);
      }

      if (item.Time.IsReal)
      {
        gps.Add((item.Time.Local!.Value.Ticks, position));
      }
    }

    centres = sums.ToDictionary(entry => entry.Key, entry => new GeoPoint(entry.Value.Latitude / entry.Value.Count, entry.Value.Longitude / entry.Value.Count), StringComparer.Ordinal);
    gps.Sort((a, b) => a.Clock.CompareTo(b.Clock));
    gpsClocks = gps.Select(entry => entry.Clock).ToArray();
    gpsPositions = gps.Select(entry => entry.Position).ToArray();
  }

  public WeatherNeed Need(WeatherItem item)
  {
    ArgumentNullException.ThrowIfNull(item);
    var time = item.Time;
    if (time.IsRough)
    {
      return new WeatherNeed(item.ItemId, WeatherState.RoughDate, null, null, [], false);
    }

    if (!time.HasDay)
    {
      return new WeatherNeed(item.ItemId, WeatherState.NoDate, null, null, [], false);
    }

    if (Locate(item) is not { } location)
    {
      return new WeatherNeed(item.ItemId, WeatherState.NoLocation, null, null, [], false);
    }

    if (time.UtcClock && zoneAt is not null)
    {
      time = time.InZone(zoneAt(location.Position));
    }

    // A date alone or a stand-in time reads the whole day; a full time reads its hour, and from 23:30 the next day too.
    var local = time.Local!.Value;
    var wholeDay = !time.HasTimeOfDay;
    var day = DateOnly.FromDateTime(local);
    IReadOnlyList<DateOnly> days = !wholeDay && ((local.Hour * 60) + local.Minute) >= (23 * 60) + 30 ? [day, day.AddDays(1)] : [day];
    var when = wholeDay ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
    var key = string.Create(CultureInfo.InvariantCulture, $"{when}|{location.Position.Latitude:0.000},{location.Position.Longitude:0.000}");
    return new WeatherNeed(item.ItemId, null, location, key, days, wholeDay, wholeDay ? null : local);
  }

  public WeatherLocation? Locate(WeatherItem item)
  {
    ArgumentNullException.ThrowIfNull(item);
    if (item.UserPosition is { } user)
    {
      return new WeatherLocation(user, WeatherLocationSource.User);
    }

    if (item.Gps is { IsNullIsland: false } gps)
    {
      return new WeatherLocation(gps, WeatherLocationSource.Gps);
    }

    if (item.HandRoutePosition is { } route)
    {
      return new WeatherLocation(route, WeatherLocationSource.Route);
    }

    if (item.Inferred is { ContextOnly: false } inferred)
    {
      return new WeatherLocation(inferred.Position, WeatherLocationSource.Inferred, inferred.How);
    }

    foreach (var place in item.PlaceIds ?? [])
    {
      if (centres.TryGetValue(place, out var centre))
      {
        return new WeatherLocation(centre, WeatherLocationSource.Place);
      }
    }

    if (item.Time.IsReal && gpsClocks.Length > 0)
    {
      var clock = item.Time.Local!.Value.Ticks;
      var after = PlaceInTime.LowerBound(gpsClocks, clock);
      var best = -1;
      for (var candidate = after - 1; candidate <= after; candidate++)
      {
        if (candidate >= 0 && candidate < gpsClocks.Length
            && Math.Abs(gpsClocks[candidate] - clock) <= TimeSpan.FromHours(NearbyHours).Ticks
            && (best < 0 || Math.Abs(gpsClocks[candidate] - clock) < Math.Abs(gpsClocks[best] - clock)))
        {
          best = candidate;
        }
      }

      if (best >= 0)
      {
        return new WeatherLocation(gpsPositions[best], WeatherLocationSource.Nearby);
      }
    }

    return null;
  }
}

/// <summary>The weather of a workout: the hour's reading at its start and at its end, and the day values.</summary>
public sealed record WorkoutWeather(string WorkoutId, WeatherCell Cell, WeatherHourReading? Start, WeatherHourReading? End, WeatherDayValues Day);

/// <summary>
/// Workout weather reads the same cell-day cache as photo weather. The location is the simplified route's middle
/// point (index ⌊n ÷ 2⌋), the times its local start and end.
/// </summary>
public static class WorkoutWeatherReadings
{
  /// <summary>The cell and the local dates a workout with a route needs; null for a workout without a route.</summary>
  public static (WeatherCell Cell, IReadOnlyList<DateOnly> Days)? Needs(IReadOnlyList<RoutePoint> simplifiedRoute, DateTime startUtc, DateTime endUtc, int offsetMinutes)
  {
    ArgumentNullException.ThrowIfNull(simplifiedRoute);
    if (simplifiedRoute.Count < 2)
    {
      return null;
    }

    var middle = simplifiedRoute[simplifiedRoute.Count >> 1];
    var cell = WeatherCell.Of(new GeoPoint(middle.Latitude, middle.Longitude));
    var days = new SortedSet<DateOnly>();
    foreach (var local in new[] { startUtc.AddMinutes(offsetMinutes), endUtc.AddMinutes(offsetMinutes) })
    {
      var day = DateOnly.FromDateTime(local);
      days.Add(day);
      if ((local.Hour * 60) + local.Minute >= (23 * 60) + 30)
      {
        days.Add(day.AddDays(1));
      }
    }

    return (cell, days.ToArray());
  }

  /// <summary>The readings from cached cell days; null when neither the start nor the end has a reading.</summary>
  public static WorkoutWeather? Read(
      string workoutId,
      IReadOnlyList<RoutePoint> simplifiedRoute,
      DateTime startUtc,
      DateTime endUtc,
      int offsetMinutes,
      Func<WeatherCell, DateOnly, WeatherCellDay?> cached)
  {
    ArgumentNullException.ThrowIfNull(cached);
    if (Needs(simplifiedRoute, startUtc, endUtc, offsetMinutes) is not { } needs)
    {
      return null;
    }

    var middle = simplifiedRoute[simplifiedRoute.Count >> 1];
    var position = new GeoPoint(middle.Latitude, middle.Longitude);
    WeatherHourReading? At(DateTime utc)
    {
      var local = utc.AddMinutes(offsetMinutes);
      var day = DateOnly.FromDateTime(local);
      return cached(needs.Cell, day) is { } record ? WeatherReadings.Hour(record, cached(needs.Cell, day.AddDays(1)), local, position) : null;
    }

    var start = At(startUtc);
    var end = At(endUtc);
    if (start is null && end is null)
    {
      return null;
    }

    return new WorkoutWeather(workoutId, needs.Cell, start, end, (start ?? end)!.Day);
  }
}

/// <summary>An item's weather: the hour or whole-day reading, or the state that says why there is none.</summary>
public sealed record ItemWeather(long ItemId, WeatherState State, string? Key, WeatherLocation? Location, WeatherHourReading? Hour, WeatherDayReading? Day);

/// <summary>
/// The local weather derive: an item's reading from the cached cell days, without the network. It runs whether or
/// not lookups are on, so an item whose cell day is cached always has its weather.
/// </summary>
public static class ItemWeatherDerive
{
  /// <param name="lookupsOn">Whether the user has turned weather lookups on.</param>
  /// <param name="serviceUnreached">Whether the last lookup for this cell day could not reach the service.</param>
  public static ItemWeather For(WeatherNeed need, Func<WeatherCell, DateOnly, WeatherCellDay?> cached, bool lookupsOn, bool serviceUnreached, DateOnly today)
  {
    ArgumentNullException.ThrowIfNull(need);
    ArgumentNullException.ThrowIfNull(cached);
    if (need.Missing is { } missing || need.Location is not { } location || need.Days.Count == 0)
    {
      return new ItemWeather(need.ItemId, need.Missing ?? WeatherState.NoLocation, null, null, null, null);
    }

    var day = need.Days[0];
    if (day > today)
    {
      return new ItemWeather(need.ItemId, WeatherState.NoData, need.Key, location, null, null);
    }

    if (cached(location.Cell, day) is not { } record)
    {
      var waiting = !lookupsOn ? WeatherState.Off : serviceUnreached ? WeatherState.Unreachable : WeatherState.Pending;
      return new ItemWeather(need.ItemId, waiting, need.Key, location, null, null);
    }

    if (need.WholeDay)
    {
      var whole = WeatherReadings.WholeDay(record);
      return new ItemWeather(need.ItemId, whole is null ? WeatherState.NoData : WeatherState.Day, need.Key, location, null, whole);
    }

    var hour = WeatherReadings.Hour(record, need.Days.Count > 1 ? cached(location.Cell, need.Days[1]) : null, need.Local!.Value, location.Position);
    return new ItemWeather(need.ItemId, hour is null ? WeatherState.NoData : WeatherState.Hour, need.Key, location, hour, null);
  }
}
