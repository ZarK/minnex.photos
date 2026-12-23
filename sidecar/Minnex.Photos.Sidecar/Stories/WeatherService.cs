using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>One request's worth of days: a cell, one API and model, and a run of local dates.</summary>
public sealed record WeatherRun(WeatherCell Cell, WeatherApi Api, string Model, DateOnly Start, DateOnly End);

/// <summary>The cell days a set of items needs that are not cached yet, grouped into runs, and the future days that get no request.</summary>
public sealed record WeatherPlan(IReadOnlyList<WeatherRun> Runs, IReadOnlyList<(WeatherCell Cell, DateOnly Date)> Future);

/// <summary>Chooses the API for a date and groups the missing days of each cell into runs.</summary>
public static class WeatherPlanner
{
  public const int ForecastDays = 60;
  /// <summary>
  /// The days the service counts as one call (Open-Meteo counts a request of up to 14 days as one, then in
  /// proportion): a request asks for at least this many, so the days around a photo's day come at no cost.
  /// </summary>
  public const int FreeDays = 14;
  public const int RunJoinDays = FreeDays - 1;
  public const int RunMaximumDays = 31;
  public const string BestMatch = "best_match";

  public static readonly DateOnly HistoricalForecastStart = new(2022, 1, 1);

  /// <summary>
  /// The API for a date: within 60 days of today the forecast API; from 2022-01-01 the historical forecast API;
  /// before that the archive.
  /// </summary>
  public static WeatherApi ApiFor(DateOnly day, DateOnly today)
  {
    if (today.DayNumber - day.DayNumber <= ForecastDays)
    {
      return WeatherApi.Forecast;
    }

    return day >= HistoricalForecastStart ? WeatherApi.HistoricalForecast : WeatherApi.Archive;
  }

  /// <summary>The model the archive answers a date with: <c>ecmwf_ifs</c> from 2017, <c>era5_seamless</c> from 1950, else <c>era5</c>.</summary>
  public static string ModelFor(WeatherApi api, DateOnly day) =>
      api != WeatherApi.Archive ? BestMatch
      : day >= new DateOnly(2017, 1, 1) ? "ecmwf_ifs"
      : day >= new DateOnly(1950, 1, 1) ? "era5_seamless"
      : "era5";

  /// <summary>
  /// The days of one cell that are needed and not cached, sorted and grouped: a day joins the current run when it
  /// uses the same API and model, is at most 13 days after the run's end, and is less than 31 days after the run's
  /// start. A run shorter than 14 days is widened to 14, later days first, within its API and model and not past
  /// today: those days cost nothing and fill the cache. Days after today (the current UTC date) get no request.
  /// </summary>
  public static WeatherPlan Plan(IEnumerable<(WeatherCell Cell, DateOnly Date)> needed, Func<WeatherCell, DateOnly, bool> isCached, DateOnly today)
  {
    ArgumentNullException.ThrowIfNull(needed);
    ArgumentNullException.ThrowIfNull(isCached);
    var runs = new List<WeatherRun>();
    var future = new List<(WeatherCell, DateOnly)>();
    foreach (var cell in needed.Distinct().GroupBy(entry => entry.Cell).OrderBy(group => group.Key.LatitudeSteps).ThenBy(group => group.Key.LongitudeSteps))
    {
      WeatherRun? current = null;
      foreach (var day in cell.Select(entry => entry.Date).Order())
      {
        if (day > today)
        {
          future.Add((cell.Key, day));
          continue;
        }

        if (isCached(cell.Key, day))
        {
          continue;
        }

        var api = ApiFor(day, today);
        var model = ModelFor(api, day);
        if (current is not null && current.Api == api && current.Model == model
            && day.DayNumber - current.End.DayNumber <= RunJoinDays
            && day.DayNumber - current.Start.DayNumber < RunMaximumDays)
        {
          current = current with { End = day };
          runs[^1] = current;
          continue;
        }

        current = new WeatherRun(cell.Key, api, model, day, day);
        runs.Add(current);
      }
    }

    return new WeatherPlan(runs.Select(run => Widen(run, today)).ToList(), future);
  }

  /// <summary>A run widened to <see cref="FreeDays"/> days, later days first, within its API and model and not past today.</summary>
  public static WeatherRun Widen(WeatherRun run, DateOnly today)
  {
    ArgumentNullException.ThrowIfNull(run);
    bool Fits(DateOnly day) => day <= today && ApiFor(day, today) == run.Api && ModelFor(run.Api, day) == run.Model;
    var (start, end) = (run.Start, run.End);
    while (end.DayNumber - start.DayNumber + 1 < FreeDays && Fits(end.AddDays(1)))
    {
      end = end.AddDays(1);
    }

    while (end.DayNumber - start.DayNumber + 1 < FreeDays && Fits(start.AddDays(-1)))
    {
      start = start.AddDays(-1);
    }

    return run with { Start = start, End = end };
  }
}

/// <summary>Why a run brought back no weather.</summary>
public enum WeatherFailure
{
  /// <summary>
  /// The service did not answer: no network, a refused connection, a timeout, or a page that is not the service's
  /// answer (a captive portal or a proxy answering in its place).
  /// </summary>
  Unreachable,

  /// <summary>HTTP 429: the service asked for a rest.</summary>
  RateLimited,

  /// <summary>HTTP 400 on the smallest variable set.</summary>
  BadRequest,

  /// <summary>HTTP 200 with the service's answer, but without hourly data.</summary>
  NoData,

  /// <summary>Any other HTTP status.</summary>
  Status,

  /// <summary>Nothing was sent: the client rests, for a rest the service asked for or for its own call budget.</summary>
  Resting,
}

/// <summary>A run's answer: every day of the response (gap days included), or why there is none.</summary>
public sealed record WeatherRunResult(WeatherRun Run, IReadOnlyDictionary<DateOnly, WeatherCellDay>? Days, WeatherFailure? Failure, int? StatusCode)
{
  public bool Succeeded => Days is not null;
}

/// <summary>
/// Waits between request starts. The clock and the wait are injectable so tests measure the spacing and the
/// back-off without waiting.
/// </summary>
public sealed class WeatherPacing(Func<TimeSpan> now, Func<TimeSpan, CancellationToken, Task> delay)
{
  public static WeatherPacing Real()
  {
    var clock = Stopwatch.StartNew();
    return new WeatherPacing(() => clock.Elapsed, (wait, cancellationToken) => Task.Delay(wait, cancellationToken));
  }

  public TimeSpan Now() => now();

  public Task Delay(TimeSpan wait, CancellationToken cancellationToken) => delay(wait, cancellationToken);
}

/// <summary>
/// The weather lookup against Open-Meteo's forecast, historical forecast and archive APIs. A request carries only
/// the cell centre (2 decimals), a run of dates, the variable lists and fixed units: no item id, no exact position,
/// no time of day. At most 2 requests a second across all lookups; HTTP 400 falls back to a smaller variable set.
/// HTTP 429 is not tried again on the spot: the client rests a minute, doubling at each 429 in a row to at most an
/// hour, and sends nothing while it rests, so a lookup that would wait answers at once instead. Network access goes
/// only through the injected <see cref="HttpClient"/>.
/// </summary>
public sealed class WeatherClient
{
  public static readonly TimeSpan RequestSpacing = TimeSpan.FromMilliseconds(500);
  public static readonly TimeSpan FirstRest = TimeSpan.FromMinutes(1);
  public static readonly TimeSpan LongestRest = TimeSpan.FromHours(1);

  /// <summary>
  /// The calls the client sends per minute, hour and day: 80% of the service's free limits (600, 5,000 and 10,000),
  /// counted by <see cref="CallWeight"/>. When one is spent the client rests until it has room again.
  /// </summary>
  public static readonly IReadOnlyList<(TimeSpan Window, double Calls)> Budgets =
  [
    (TimeSpan.FromMinutes(1), 480),
    (TimeSpan.FromHours(1), 4_000),
    (TimeSpan.FromDays(1), 8_000),
  ];

  public static readonly IReadOnlyList<string> FullHourly = WeatherCellDay.HourlyVariables;

  public static readonly IReadOnlyList<string> ArchiveHourly =
      [.. WeatherCellDay.HourlyVariables.Where(name => name is not ("showers" or "visibility" or "uv_index"))];

  public static readonly IReadOnlyList<string> UniversalHourly =
      [.. ArchiveHourly.Where(name => name is not ("snow_depth" or "wind_gusts_10m" or "pressure_msl"))];

  private readonly HttpClient http;
  private readonly WeatherPacing pacing;
  private readonly SemaphoreSlim turn = new(1, 1);
  private TimeSpan nextStart = TimeSpan.MinValue;
  private TimeSpan restUntil = TimeSpan.MinValue;
  private readonly Queue<(TimeSpan At, double Weight)> sent = new();
  private TimeSpan rest = TimeSpan.Zero;

  /// <summary>Whether the service asked for a rest that has not ended: nothing is sent until it ends.</summary>
  public bool Resting => pacing.Now() < restUntil;

  /// <summary>Which limit the rest waits for: <c>day</c>, <c>hour</c>, <c>minute</c> or <c>budget</c> (this client's own).</summary>
  public string? RestFor { get; private set; }

  /// <summary>When the rest ends on the wall clock, or null when the client is not resting.</summary>
  public DateTimeOffset? RestEndsUtc
  {
    get
    {
      var now = pacing.Now();
      return now < restUntil ? DateTimeOffset.UtcNow + (restUntil - now) : null;
    }
  }

  public WeatherClient(HttpClient http, WeatherPacing? pacing = null)
  {
    ArgumentNullException.ThrowIfNull(http);
    this.http = http;
    this.pacing = pacing ?? WeatherPacing.Real();
  }

  public static string BaseAddress(WeatherApi api) => api switch
  {
    WeatherApi.Forecast => "https://api.open-meteo.com/v1/forecast",
    WeatherApi.HistoricalForecast => "https://historical-forecast-api.open-meteo.com/v1/forecast",
    _ => "https://archive-api.open-meteo.com/v1/archive",
  };

  /// <summary>The variable sets an API tries in order: the forecast APIs full, archive, universal; the archive archive, universal.</summary>
  public static IReadOnlyList<(WeatherVariableSet Set, IReadOnlyList<string> Hourly)> SetsFor(WeatherApi api) => api == WeatherApi.Archive
      ? [(WeatherVariableSet.Archive, ArchiveHourly), (WeatherVariableSet.Universal, UniversalHourly)]
      : [(WeatherVariableSet.Full, FullHourly), (WeatherVariableSet.Archive, ArchiveHourly), (WeatherVariableSet.Universal, UniversalHourly)];

  /// <summary>
  /// What a request counts as against the service's limits: a request of more than 10 variables or more than 14
  /// days counts as more than one call, in proportion (Open-Meteo's pricing rules).
  /// </summary>
  public static double CallWeight(WeatherRun run, IReadOnlyList<string> hourly)
  {
    ArgumentNullException.ThrowIfNull(run);
    ArgumentNullException.ThrowIfNull(hourly);
    var variables = hourly.Count + WeatherCellDay.DailyVariables.Count;
    var days = run.End.DayNumber - run.Start.DayNumber + 1;
    return Math.Max(1, variables / 10.0) * Math.Max(1, days / 14.0);
  }

  public static Uri RequestUri(WeatherRun run, IReadOnlyList<string> hourly)
  {
    ArgumentNullException.ThrowIfNull(run);
    var query = new List<string>
    {
      $"latitude={run.Cell.LatitudeText}",
      $"longitude={run.Cell.LongitudeText}",
      $"start_date={run.Start:yyyy-MM-dd}",
      $"end_date={run.End:yyyy-MM-dd}",
      $"hourly={string.Join(',', hourly)}",
      $"daily={string.Join(',', WeatherCellDay.DailyVariables)}",
      "temperature_unit=celsius",
      "wind_speed_unit=kmh",
      "precipitation_unit=mm",
      "timeformat=iso8601",
      "timezone=auto",
    };
    if (run.Api == WeatherApi.Archive)
    {
      query.Add($"models={run.Model}");
    }

    return new Uri($"{BaseAddress(run.Api)}?{string.Join('&', query).Replace(",", "%2C", StringComparison.Ordinal)}");
  }

  public async Task<WeatherRunResult> FetchAsync(WeatherRun run, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(run);
    var sets = SetsFor(run.Api);
    for (var index = 0; index < sets.Count; index++)
    {
      var (set, hourly) = sets[index];
      var answer = await GetAsync(RequestUri(run, hourly), CallWeight(run, hourly), cancellationToken).ConfigureAwait(false);
      if (answer is null)
      {
        return new WeatherRunResult(run, null, WeatherFailure.Resting, null);
      }

      var (status, body) = answer.Value;
      switch (status)
      {
        case null:
          return new WeatherRunResult(run, null, WeatherFailure.Unreachable, null);
        case (int)HttpStatusCode.TooManyRequests:
          return new WeatherRunResult(run, null, WeatherFailure.RateLimited, status);
        case (int)HttpStatusCode.BadRequest:
          continue;
        case (int)HttpStatusCode.OK:
          if (Parse(body!, run, set, partial: index > 0) is { } days)
          {
            return new WeatherRunResult(run, days, null, status);
          }

          // An answer of the service without hourly data waits long; a page in its place says only that the
          // service was not reached, and is tried again soon.
          return new WeatherRunResult(run, null, IsServiceAnswer(body!) ? WeatherFailure.NoData : WeatherFailure.Unreachable, status);
        default:
          return new WeatherRunResult(run, null, WeatherFailure.Status, status);
      }
    }

    return new WeatherRunResult(run, null, WeatherFailure.BadRequest, (int)HttpStatusCode.BadRequest);
  }

  /// <summary>
  /// Splits a response into cell days by local date: hour <c>HH</c> of <c>YYYY-MM-DDTHH:MM</c> fills that day's
  /// slot, and the daily values attach to the days the hourly data has. Null when the response has no hourly data.
  /// </summary>
  public static IReadOnlyDictionary<DateOnly, WeatherCellDay>? Parse(string json, WeatherRun run, WeatherVariableSet set, bool partial)
  {
    ArgumentNullException.ThrowIfNull(json);
    ArgumentNullException.ThrowIfNull(run);
    JsonDocument document;
    try
    {
      document = JsonDocument.Parse(json);
    }
    catch (JsonException)
    {
      return null;
    }

    using (document)
    {
      var root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Object
          || !root.TryGetProperty("hourly", out var hourly) || hourly.ValueKind != JsonValueKind.Object
          || !hourly.TryGetProperty("time", out var times) || times.ValueKind != JsonValueKind.Array)
      {
        return null;
      }

      var zone = root.TryGetProperty("timezone", out var zoneElement) && zoneElement.ValueKind == JsonValueKind.String ? zoneElement.GetString() : null;
      var offset = root.TryGetProperty("utc_offset_seconds", out var offsetElement) && offsetElement.TryGetInt32(out var seconds) ? seconds : 0;
      double? elevation = root.TryGetProperty("elevation", out var elevationElement) && elevationElement.ValueKind == JsonValueKind.Number ? elevationElement.GetDouble() : null;

      var days = new SortedDictionary<DateOnly, WeatherCellDay>();
      var slots = new List<(WeatherCellDay Day, int Hour)?>();
      foreach (var time in times.EnumerateArray())
      {
        var text = time.GetString();
        if (text is null || text.Length < 13
            || !DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || !int.TryParse(text.AsSpan(11, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hour))
        {
          slots.Add(null);
          continue;
        }

        if (!days.TryGetValue(date, out var day))
        {
          day = new WeatherCellDay(run.Api, run.Model, set, partial, zone, offset, elevation);
          days[date] = day;
        }

        slots.Add((day, hour));
      }

      foreach (var variable in hourly.EnumerateObject())
      {
        if (variable.Name == "time" || variable.Value.ValueKind != JsonValueKind.Array)
        {
          continue;
        }

        var index = 0;
        foreach (var value in variable.Value.EnumerateArray())
        {
          if (index < slots.Count && slots[index] is { } slot)
          {
            slot.Day.SetHour(variable.Name, slot.Hour, Number(value));
          }

          index++;
        }
      }

      if (root.TryGetProperty("daily", out var daily) && daily.ValueKind == JsonValueKind.Object
          && daily.TryGetProperty("time", out var dailyTimes) && dailyTimes.ValueKind == JsonValueKind.Array)
      {
        var dates = dailyTimes.EnumerateArray()
            .Select(time => DateOnly.TryParseExact(time.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateOnly?)null)
            .ToArray();
        foreach (var variable in daily.EnumerateObject())
        {
          if (variable.Name == "time" || variable.Value.ValueKind != JsonValueKind.Array)
          {
            continue;
          }

          var index = 0;
          foreach (var value in variable.Value.EnumerateArray())
          {
            if (index < dates.Length && dates[index] is { } date && days.TryGetValue(date, out var day))
            {
              day.SetDay(variable.Name, variable.Name is "sunrise" or "sunset" ? ClockMinutes(value) : Number(value));
            }

            index++;
          }
        }
      }

      return days;
    }
  }

  /// <summary>
  /// Whether a 200's body is the service's own answer: a JSON object that names the position it answers for. A captive
  /// portal's or a proxy's page in its place is not.
  /// </summary>
  public static bool IsServiceAnswer(string body)
  {
    ArgumentNullException.ThrowIfNull(body);
    try
    {
      using var document = JsonDocument.Parse(body);
      var root = document.RootElement;
      return root.ValueKind == JsonValueKind.Object
          && root.TryGetProperty("latitude", out var latitude) && latitude.ValueKind == JsonValueKind.Number
          && root.TryGetProperty("longitude", out var longitude) && longitude.ValueKind == JsonValueKind.Number;
    }
    catch (JsonException)
    {
      return false;
    }
  }

  /// <summary>
  /// Sends one request after the 500 ms spacing: the status (null without any response) and the body. While the client
  /// rests it sends nothing and answers null at once; a 429 starts or lengthens the rest, and any other answer ends the
  /// run of 429s.
  /// </summary>
  private async Task<(int? Status, string? Body)?> GetAsync(Uri uri, double weight, CancellationToken cancellationToken)
  {
    if (Resting || !Spend(weight))
    {
      return null;
    }

    await TakeTurnAsync(cancellationToken).ConfigureAwait(false);
    int status;
    string body;
    try
    {
      using var response = await http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
      status = (int)response.StatusCode;
      body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (HttpRequestException)
    {
      return (null, null);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
      return (null, null);
    }

    lock (turn)
    {
      if (status == (int)HttpStatusCode.TooManyRequests)
      {
        rest = rest == TimeSpan.Zero ? FirstRest : TimeSpan.FromTicks(Math.Min(LongestRest.Ticks, rest.Ticks * 2));
        // The service says which limit it is: a spent day or hour waits for the next one, not for the doubling rest.
        var limit = LimitReset(body, DateTimeOffset.UtcNow);
        restUntil = pacing.Now() + (limit > rest ? limit : rest);
        RestFor = body is null ? null
            : body.Contains("Daily", StringComparison.OrdinalIgnoreCase) ? "day"
            : body.Contains("Hourly", StringComparison.OrdinalIgnoreCase) ? "hour"
            : body.Contains("Minutely", StringComparison.OrdinalIgnoreCase) ? "minute" : null;
      }
      else
      {
        rest = TimeSpan.Zero;
      }
    }

    return (status, body);
  }

  /// <summary>
  /// How long until the limit the service named in its answer resets: the next UTC day for a daily limit, the next
  /// hour for an hourly one, the next minute for a minutely one; zero when the answer names none.
  /// </summary>
  public static TimeSpan LimitReset(string? body, DateTimeOffset utcNow)
  {
    if (body is null)
    {
      return TimeSpan.Zero;
    }

    if (body.Contains("Daily", StringComparison.OrdinalIgnoreCase))
    {
      return utcNow.UtcDateTime.Date.AddDays(1) - utcNow.UtcDateTime;
    }

    if (body.Contains("Hourly", StringComparison.OrdinalIgnoreCase))
    {
      var hour = new DateTime(utcNow.Year, utcNow.Month, utcNow.Day, utcNow.Hour, 0, 0, DateTimeKind.Utc);
      return hour.AddHours(1) - utcNow.UtcDateTime;
    }

    return body.Contains("Minutely", StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromSeconds(60 - utcNow.Second) : TimeSpan.Zero;
  }

  /// <summary>
  /// Counts a request against the budgets when each has room for it. When one has none, the client rests until
  /// enough of that window's calls have aged out, and the request is not sent.
  /// </summary>
  private bool Spend(double weight)
  {
    lock (sent)
    {
      var now = pacing.Now();
      var longest = Budgets.Max(budget => budget.Window);
      while (sent.Count > 0 && now - sent.Peek().At >= longest)
      {
        sent.Dequeue();
      }

      foreach (var (window, calls) in Budgets)
      {
        var inWindow = sent.Where(entry => now - entry.At < window).ToArray();
        if (inWindow.Sum(entry => entry.Weight) + weight <= calls)
        {
          continue;
        }

        // The rest lasts until the oldest calls of the window leave it with room for this one.
        var spent = inWindow.Sum(entry => entry.Weight) + weight - calls;
        var freedAt = now;
        foreach (var entry in inWindow)
        {
          spent -= entry.Weight;
          freedAt = entry.At + window;
          if (spent <= 0)
          {
            break;
          }
        }

        lock (turn)
        {
          restUntil = freedAt > restUntil ? freedAt : restUntil;
          RestFor = "budget";
        }

        return false;
      }

      sent.Enqueue((now, weight));
      return true;
    }
  }

  private async Task TakeTurnAsync(CancellationToken cancellationToken)
  {
    await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      var now = pacing.Now();
      if (now < nextStart)
      {
        await pacing.Delay(nextStart - now, cancellationToken).ConfigureAwait(false);
        now = pacing.Now();
      }

      nextStart = (now > nextStart ? now : nextStart) + RequestSpacing;
    }
    finally
    {
      turn.Release();
    }
  }

  private static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

  private static double? ClockMinutes(JsonElement value)
  {
    if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: >= 16 } text)
    {
      return null;
    }

    return int.TryParse(text.AsSpan(11, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
        && int.TryParse(text.AsSpan(14, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
        ? (hours * 60) + minutes
        : null;
  }
}

/// <summary>What one pass of weather lookups brought back.</summary>
public sealed record WeatherLookupResult(
    IReadOnlyList<(WeatherCell Cell, DateOnly Date, WeatherCellDay Day)> Fetched,
    IReadOnlyList<WeatherRunResult> Failed,
    IReadOnlyList<WeatherRun> NotSent,
    IReadOnlyList<(WeatherCell Cell, DateOnly Date)> Future,
    bool LookupsOff);

/// <summary>
/// Weather lookups for the cell days that items and workouts need. Weather is off until the user turns it on:
/// while off, nothing is sent. When a run fails without any response, or the service asks for a rest, the other runs
/// of the pass are not sent; a run that fails with another HTTP status does not stop the others. A run the client did
/// not send because it rests is not sent, not failed. Nothing of a failed run is returned for caching, so a later pass
/// asks again.
/// </summary>
public sealed class WeatherLookup(WeatherClient client, bool enabled)
{
  public async Task<WeatherLookupResult> FetchAsync(
      IEnumerable<(WeatherCell Cell, DateOnly Date)> needed,
      Func<WeatherCell, DateOnly, bool> isCached,
      DateOnly today,
      CancellationToken cancellationToken,
      Func<WeatherRun, bool>? settledSince = null)
  {
    ArgumentNullException.ThrowIfNull(client);
    var plan = WeatherPlanner.Plan(needed, isCached, today);
    if (!enabled)
    {
      return new WeatherLookupResult([], [], plan.Runs, plan.Future, true);
    }

    var fetched = new List<(WeatherCell, DateOnly, WeatherCellDay)>();
    var failed = new List<WeatherRunResult>();
    var notSent = new List<WeatherRun>();
    var stopped = false;
    foreach (var run in plan.Runs)
    {
      if (stopped)
      {
        notSent.Add(run);
        continue;
      }

      // Another lookup may have brought the run's days in, or found them failing, meanwhile: they are not asked for twice.
      if (settledSince?.Invoke(run) == true)
      {
        continue;
      }

      var result = await client.FetchAsync(run, cancellationToken).ConfigureAwait(false);
      if (result.Failure == WeatherFailure.Resting)
      {
        notSent.Add(run);
        stopped = true;
        continue;
      }

      if (!result.Succeeded)
      {
        failed.Add(result);
        // No network, or a service that asked for a rest: the other runs are not sent, and are looked up later.
        stopped = result.Failure is WeatherFailure.Unreachable or WeatherFailure.RateLimited;
        continue;
      }

      foreach (var (date, day) in result.Days!)
      {
        fetched.Add((run.Cell, date, day));
      }
    }

    return new WeatherLookupResult(fetched, failed, notSent, plan.Future, false);
  }
}
