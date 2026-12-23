using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

internal static class WeatherTests
{
  private static readonly DateOnly Today = new(2026, 9, 29);

  public static async Task RunAsync()
  {
    RoundsPositionsToCells();
    ChoosesTheApiAndModelByDate();
    GroupsMissingDaysIntoRuns();
    await ParsesAResponseAndSendsOnlyTheCellAndDatesAsync();
    await BacksOffOnRateLimitsAsync();
    await KeepsToTheCallBudgetsAsync();
    await SpacesRequestStartsAsync();
    await FallsBackToSmallerVariableSetsAsync();
    await StopsAPassWhenTheServiceCannotBeReachedAsync();
    await SendsNothingWhileLookupsAreOffAsync();
    CellDaysRoundTripCompactly();
    ReadsTheNearestHour();
    ReadsTheWholeDayForDateOnlyItems();
    DerivesSunPartOfDayAndLight();
    FindsTheLocationByTheRuleOrder();
    ReadsWorkoutWeatherAtTheRouteMiddle();
    DerivesItemWeatherWithoutTheNetwork();
  }

  private static void DerivesItemWeatherWithoutTheNetwork()
  {
    var gps = new GeoPoint(59.9, 10.75);
    WeatherItem[] items =
    [
        new(1, StoryTestSupport.At(2024, 6, 1, 10, 40), Gps: gps),
        new(2, StoryCaptureTime.OnDate(new DateOnly(2024, 6, 1)), Gps: gps),
        new(3, StoryTestSupport.At(2024, 6, 2, 10, 40), Gps: gps),
        new(4, StoryCaptureTime.None, Gps: gps),
        new(5, StoryTestSupport.At(2026, 10, 2, 10, 0), Gps: gps),
    ];
    var locations = new WeatherLocations(items);
    var day = FullDay();
    WeatherCellDay? Cached(WeatherCell cell, DateOnly date) => date == new DateOnly(2024, 6, 1) && cell == WeatherCell.Of(gps) ? day : null;
    var hour = ItemWeatherDerive.For(locations.Need(items[0]), Cached, lookupsOn: false, serviceUnreached: false, Today);
    Check(hour.State == WeatherState.Hour && hour.Hour!.Hour == "11:00" && hour.Hour.Temperature == 2.5, "A cached cell day gives the hour's reading even while lookups are off.");
    var whole = ItemWeatherDerive.For(locations.Need(items[1]), Cached, lookupsOn: false, serviceUnreached: false, Today);
    Check(whole.State == WeatherState.Day && whole.Day!.Day.Condition == "cloudy" && whole.Hour is null, "A date-only item reads the whole day.");
    Equal(ItemWeatherDerive.For(locations.Need(items[2]), Cached, lookupsOn: false, serviceUnreached: false, Today).State, WeatherState.Off, "A missing cell day while lookups are off says so.");
    Equal(ItemWeatherDerive.For(locations.Need(items[2]), Cached, lookupsOn: true, serviceUnreached: false, Today).State, WeatherState.Pending, "With lookups on it waits to be looked up.");
    Equal(ItemWeatherDerive.For(locations.Need(items[2]), Cached, lookupsOn: true, serviceUnreached: true, Today).State, WeatherState.Unreachable, "After a pass that reached no service it says so.");
    Equal(ItemWeatherDerive.For(locations.Need(items[3]), Cached, lookupsOn: true, serviceUnreached: false, Today).State, WeatherState.NoDate, "An item without a date has no weather.");
    Equal(ItemWeatherDerive.For(locations.Need(items[4]), Cached, lookupsOn: true, serviceUnreached: false, Today).State, WeatherState.NoData, "A future date (a wrong clock) gets no data without a lookup.");
  }

  /// <summary>A clock that only moves when the code under test waits; every wait is recorded.</summary>
  internal sealed class VirtualTime
  {
    public TimeSpan Now { get; private set; }

    public List<TimeSpan> Waits { get; } = [];

    public WeatherPacing Pacing => new(() => Now, (wait, _) =>
    {
      Waits.Add(wait);
      Now += wait;
      return Task.CompletedTask;
    });
  }

  /// <summary>Answers requests from a queue and records each request's address and start time; never touches the network.</summary>
  internal sealed class FakeService(VirtualTime time, params Func<HttpRequestMessage, HttpResponseMessage>[] answers) : HttpMessageHandler
  {
    private int next;

    public List<(Uri Uri, TimeSpan At)> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      Requests.Add((request.RequestUri!, time.Now));
      var answer = answers[Math.Min(next, answers.Length - 1)];
      next++;
      return Task.FromResult(answer(request));
    }
  }

  private static Func<HttpRequestMessage, HttpResponseMessage> Status(HttpStatusCode status, string body = "{}") =>
      _ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

  internal static Func<HttpRequestMessage, HttpResponseMessage> Answer() => request =>
  {
    var query = Query(request.RequestUri!);
    var start = DateOnly.ParseExact(query["start_date"], "yyyy-MM-dd", CultureInfo.InvariantCulture);
    var end = DateOnly.ParseExact(query["end_date"], "yyyy-MM-dd", CultureInfo.InvariantCulture);
    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response(start, end, query["hourly"].Split(',')), Encoding.UTF8, "application/json") };
  };

  private static Dictionary<string, string> Query(Uri uri) =>
      uri.Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]), StringComparer.Ordinal);

  /// <summary>A service answer for a run of days: temperature is hour ÷ 2 − 3 °C, the code alternates clear and rain, visibility is empty.</summary>
  private static string Response(DateOnly start, DateOnly end, IReadOnlyList<string> hourly)
  {
    var times = new List<string>();
    for (var day = start; day <= end; day = day.AddDays(1))
    {
      for (var hour = 0; hour < 24; hour++)
      {
        times.Add($"{day:yyyy-MM-dd}T{hour:00}:00");
      }
    }

    var hourlyValues = new Dictionary<string, object?[]> { ["time"] = [.. times] };
    foreach (var variable in hourly)
    {
      hourlyValues[variable] = times.Select((_, index) => variable switch
      {
        "temperature_2m" => (object?)((index % 24 / 2.0) - 3),
        "weather_code" => index % 2 == 0 ? 0 : 61,
        "visibility" => null,
        "is_day" => index % 24 is >= 5 and < 22 ? 1 : 0,
        "sunshine_duration" => 1_800.0,
        "relative_humidity_2m" or "cloud_cover" or "cloud_cover_low" or "cloud_cover_mid" or "cloud_cover_high" or "wind_direction_10m" => 75.0,
        _ => 1.2,
      }).ToArray();
    }

    var days = Enumerable.Range(0, end.DayNumber - start.DayNumber + 1).Select(offset => start.AddDays(offset)).ToArray();
    var daily = new Dictionary<string, object?[]> { ["time"] = days.Select(day => (object?)day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray() };
    foreach (var variable in WeatherCellDay.DailyVariables)
    {
      daily[variable] = days.Select(day => variable switch
      {
        "sunrise" => (object?)$"{day:yyyy-MM-dd}T04:12",
        "sunset" => $"{day:yyyy-MM-dd}T22:30",
        "weather_code" => 3,
        "temperature_2m_max" => 17.4,
        "temperature_2m_min" => 8.2,
        "daylight_duration" => 65_880.0,
        "sunshine_duration" => 36_000.0,
        _ => 2.5,
      }).ToArray();
    }

    return JsonSerializer.Serialize(new Dictionary<string, object?>
    {
      ["latitude"] = 59.9,
      ["longitude"] = 10.75,
      ["utc_offset_seconds"] = 7_200,
      ["timezone"] = "Europe/Oslo",
      ["elevation"] = 23.0,
      ["hourly"] = hourlyValues,
      ["daily"] = daily,
    });
  }

  private static WeatherRun Run(DateOnly start, DateOnly end, WeatherApi api = WeatherApi.HistoricalForecast) =>
      new(WeatherCell.Of(new GeoPoint(59.9, 10.75)), api, WeatherPlanner.ModelFor(api, start), start, end);

  private static void RoundsPositionsToCells()
  {
    var cell = WeatherCell.Of(new GeoPoint(59.9249, 10.7751));
    Check(cell.LatitudeText == "59.90" && cell.LongitudeText == "10.80", "Positions round to 0.05° cells, sent with 2 decimals.");
    Equal(WeatherCell.Of(new GeoPoint(60.125, -10.125)).ToString(), "60.15,-10.10", "Halves round up.");
  }

  private static void ChoosesTheApiAndModelByDate()
  {
    Equal(WeatherPlanner.ApiFor(Today.AddDays(-60), Today), WeatherApi.Forecast, "Within 60 days of today: the forecast API.");
    Equal(WeatherPlanner.ApiFor(Today.AddDays(-61), Today), WeatherApi.HistoricalForecast, "Older, from 2022: the historical forecast API.");
    Equal(WeatherPlanner.ApiFor(new DateOnly(2022, 1, 1), Today), WeatherApi.HistoricalForecast, "2022-01-01 is the first historical forecast day.");
    Equal(WeatherPlanner.ApiFor(new DateOnly(2021, 12, 31), Today), WeatherApi.Archive, "Before 2022: the archive.");
    Equal(WeatherPlanner.ModelFor(WeatherApi.Archive, new DateOnly(2017, 1, 1)), "ecmwf_ifs", "The archive from 2017 uses ecmwf_ifs.");
    Equal(WeatherPlanner.ModelFor(WeatherApi.Archive, new DateOnly(2016, 12, 31)), "era5_seamless", "From 1950 era5_seamless.");
    Equal(WeatherPlanner.ModelFor(WeatherApi.Archive, new DateOnly(1949, 12, 31)), "era5", "Before 1950 era5.");
    Equal(WeatherPlanner.ModelFor(WeatherApi.Forecast, new DateOnly(2026, 9, 1)), "best_match", "The forecast APIs use their best match.");
  }

  private static void GroupsMissingDaysIntoRuns()
  {
    var cell = WeatherCell.Of(new GeoPoint(59.9, 10.75));
    var june = new DateOnly(2024, 6, 1);
    var needed = new[] { 0, 1, 4, 5, 9, 9 }.Select(offset => (cell, june.AddDays(offset))).ToList();
    needed.Add((cell, new DateOnly(2024, 6, 20)));
    var plan = WeatherPlanner.Plan(needed, (_, day) => day == new DateOnly(2024, 6, 20), Today);
    Check(plan.Runs.Select(run => (run.Start.Day, run.End.Day)).SequenceEqual([(1, 14)]), "Days within 14 days of each other are one run, widened to the 14 days one call covers; cached days are left out.");
    var apart = WeatherPlanner.Plan([(cell, june), (cell, june.AddDays(20))], (_, _) => false, Today).Runs;
    Check(apart.Select(run => (run.Start, run.End)).SequenceEqual([(june, june.AddDays(13)), (june.AddDays(20), june.AddDays(33))]), "Days further apart are runs of their own, each widened to 14 days.");

    var month = Enumerable.Range(0, 40).Select(offset => (cell, june.AddDays(offset)));
    var long_ = WeatherPlanner.Plan(month, (_, _) => false, Today).Runs;
    Check(long_.Count == 2 && long_[0].End == june.AddDays(30) && long_[1].Start == june.AddDays(31), "A run is less than 31 days after its start.");

    var boundary = WeatherPlanner.Plan([(cell, new DateOnly(2016, 12, 31)), (cell, new DateOnly(2017, 1, 1)), (cell, new DateOnly(2021, 12, 31)), (cell, new DateOnly(2022, 1, 1))], (_, _) => false, Today).Runs;
    Check(boundary.Select(run => (run.Api, run.Model)).SequenceEqual([(WeatherApi.Archive, "era5_seamless"), (WeatherApi.Archive, "ecmwf_ifs"), (WeatherApi.Archive, "ecmwf_ifs"), (WeatherApi.HistoricalForecast, "best_match")]),
        "Runs break at API and archive model boundaries, even between neighbouring days.");
    Check(boundary[0].End == new DateOnly(2016, 12, 31) && boundary[0].Start == new DateOnly(2016, 12, 18), "A run widens backwards when its later days belong to another model.");

    var future = WeatherPlanner.Plan([(cell, Today.AddDays(1)), (cell, Today)], (_, _) => false, Today);
    Check(future.Future.Single().Date == Today.AddDays(1) && future.Runs.Single().End == Today, "A future date gets no request, and a run never widens past today.");
  }

  private static async Task ParsesAResponseAndSendsOnlyTheCellAndDatesAsync()
  {
    var time = new VirtualTime();
    var service = new FakeService(time, Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    var result = await client.FetchAsync(Run(new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 2)), CancellationToken.None);
    Check(result.Succeeded && result.Days!.Count == 2, "Both days of the run are cached.");
    var day = result.Days![new DateOnly(2024, 6, 1)];
    Equal(day.Hour("temperature_2m", 13), 3.5, "Hour 13 of the day holds that hour's value.");
    Check(day.Hour("visibility", 13) is null && day.Hour("showers", 3) == 1.2, "An empty value is missing, not zero.");
    Check(day.Day("sunrise") == 252 && day.Day("sunset") == (22 * 60) + 30, "Sunrise and sunset are minutes after local midnight.");
    Check(day.TimeZone == "Europe/Oslo" && day.UtcOffsetSeconds == 7_200 && day.Elevation == 23 && !day.Partial && day.VariableSet == WeatherVariableSet.Full, "The zone, offset, elevation and variable set are kept with the day.");

    var query = Query(service.Requests.Single().Uri);
    Check(query.Keys.Order().SequenceEqual(["daily", "end_date", "hourly", "latitude", "longitude", "precipitation_unit", "start_date", "temperature_unit", "timeformat", "timezone", "wind_speed_unit"]),
        $"A request carries only the cell, the dates, the variable lists and fixed units; got {string.Join(",", query.Keys)}.");
    Check(query["latitude"] == "59.90" && query["longitude"] == "10.75" && query["timezone"] == "auto", "The cell centre goes with 2 decimals.");
    Equal(service.Requests.Single().Uri.GetLeftPart(UriPartial.Path), "https://historical-forecast-api.open-meteo.com/v1/forecast", "The historical forecast API answers 2024.");

    var archive = new FakeService(time, Answer());
    await new WeatherClient(new HttpClient(archive), time.Pacing).FetchAsync(Run(new DateOnly(2010, 6, 1), new DateOnly(2010, 6, 1), WeatherApi.Archive), CancellationToken.None);
    var archiveQuery = Query(archive.Requests.Single().Uri);
    Check(archiveQuery["models"] == "era5_seamless" && !archiveQuery["hourly"].Contains("showers", StringComparison.Ordinal), "The archive names its model and starts with the archive variable set.");
  }

  private static async Task BacksOffOnRateLimitsAsync()
  {
    var time = new VirtualTime();
    var service = new FakeService(time, Status(HttpStatusCode.TooManyRequests), Status(HttpStatusCode.TooManyRequests), Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    var day = Run(new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 1));
    var first = await client.FetchAsync(day, CancellationToken.None);
    Check(first.Failure == WeatherFailure.RateLimited && service.Requests.Count == 1 && client.Resting, "A rate limit is not tried again on the spot: the client rests.");
    var resting = await client.FetchAsync(day, CancellationToken.None);
    Check(resting.Failure == WeatherFailure.Resting && resting.StatusCode is null && service.Requests.Count == 1 && time.Waits.Count == 0, "While it rests it sends nothing and answers at once, without waiting, that it sent nothing.");

    time.Pacing.Delay(WeatherClient.FirstRest, CancellationToken.None).GetAwaiter().GetResult();
    var again = await client.FetchAsync(day, CancellationToken.None);
    Check(again.Failure == WeatherFailure.RateLimited && service.Requests.Count == 2, "After its rest it sends again.");
    time.Pacing.Delay(WeatherClient.FirstRest, CancellationToken.None).GetAwaiter().GetResult();
    Check(client.Resting, "A second rate limit in a row doubles the rest.");
    time.Pacing.Delay(WeatherClient.FirstRest, CancellationToken.None).GetAwaiter().GetResult();
    var answered = await client.FetchAsync(day, CancellationToken.None);
    Check(answered.Succeeded && !client.Resting, "An answer ends the rests.");
    var evening = new DateTimeOffset(2026, 10, 2, 22, 30, 0, TimeSpan.Zero);
    Check(WeatherClient.LimitReset("{\"reason\":\"Daily API request limit exceeded. Please try again tomorrow.\",\"error\":true}", evening) == TimeSpan.FromMinutes(90), "A spent day rests until the next UTC day.");
    Check(WeatherClient.LimitReset("{\"reason\":\"Hourly API request limit exceeded.\"}", evening) == TimeSpan.FromMinutes(30), "A spent hour rests until the next hour.");
    Check(WeatherClient.LimitReset(null, evening) == TimeSpan.Zero, "An answer without a reason keeps the doubling rest.");
  }

  private static async Task KeepsToTheCallBudgetsAsync()
  {
    var time = new VirtualTime();
    var service = new FakeService(time, Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    var month = Run(new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 28));
    var weight = WeatherClient.CallWeight(month, WeatherClient.FullHourly);
    Check(weight > 2, $"Four weeks of many variables count as several calls; got {weight}.");
    var fits = (int)Math.Floor(WeatherClient.Budgets[0].Calls / weight);
    for (var index = 0; index < fits; index++)
    {
      await client.FetchAsync(month, CancellationToken.None);
    }

    Check(service.Requests.Count == fits && !client.Resting, "Requests are sent while the minute's budget has room.");
    var over = await client.FetchAsync(month, CancellationToken.None);
    Check(over.Failure == WeatherFailure.Resting && service.Requests.Count == fits && client.Resting, "A request over the minute's budget is not sent: the client rests.");
    time.Pacing.Delay(TimeSpan.FromMinutes(1), CancellationToken.None).GetAwaiter().GetResult();
    var later = await client.FetchAsync(month, CancellationToken.None);
    Check(later.Succeeded, "Once the minute's calls have aged out, it sends again.");
  }

  private static async Task SpacesRequestStartsAsync()
  {
    var time = new VirtualTime();
    var service = new FakeService(time, Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    for (var day = 1; day <= 3; day++)
    {
      await client.FetchAsync(Run(new DateOnly(2024, 6, day * 5), new DateOnly(2024, 6, day * 5)), CancellationToken.None);
    }

    var starts = service.Requests.Select(request => request.At).ToArray();
    Check(starts.Zip(starts.Skip(1)).All(pair => pair.Second - pair.First >= TimeSpan.FromMilliseconds(500)), "Request starts are at least 500 ms apart: at most 2 a second.");
    Equal(starts[^1], TimeSpan.FromSeconds(1), "Three back-to-back requests start at 0, 0.5 and 1 s.");
  }

  private static async Task FallsBackToSmallerVariableSetsAsync()
  {
    var time = new VirtualTime();
    var service = new FakeService(time, Status(HttpStatusCode.BadRequest), Answer());
    var result = await new WeatherClient(new HttpClient(service), time.Pacing).FetchAsync(Run(new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 1)), CancellationToken.None);
    var day = result.Days!.Values.Single();
    Check(day.Partial && day.VariableSet == WeatherVariableSet.Archive, "After a 400 the archive set answers, and the day is partial.");
    Check(Query(service.Requests[1].Uri)["hourly"].Split(',').SequenceEqual(WeatherClient.ArchiveHourly), "The second request asks for the smaller set.");
    Check(day.Hour("uv_index", 12) is null, "A variable the set did not include is unknown.");

    var archive = new FakeService(time, Status(HttpStatusCode.BadRequest));
    var failed = await new WeatherClient(new HttpClient(archive), time.Pacing).FetchAsync(Run(new DateOnly(2010, 6, 1), new DateOnly(2010, 6, 1), WeatherApi.Archive), CancellationToken.None);
    Check(failed.Failure == WeatherFailure.BadRequest && archive.Requests.Count == 2, "The archive tries its two sets; a 400 on the smallest fails the run.");

    var empty = new FakeService(time, Status(HttpStatusCode.OK, "{\"latitude\":59.9,\"longitude\":10.75}"));
    Equal((await new WeatherClient(new HttpClient(empty), time.Pacing).FetchAsync(Run(new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 1)), CancellationToken.None)).Failure, WeatherFailure.NoData, "The service's answer without hourly data has no data.");
    foreach (var page in new[] { "<html>Sign in to the guest network</html>", "{\"error\":\"proxy\"}", "{\"latitude\":59.9}" })
    {
      var portal = new FakeService(time, Status(HttpStatusCode.OK, page));
      Equal((await new WeatherClient(new HttpClient(portal), time.Pacing).FetchAsync(Run(new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 1)), CancellationToken.None)).Failure, WeatherFailure.Unreachable, $"A 200 that is not the service's answer did not reach the service: {page}");
    }
  }

  private static async Task StopsAPassWhenTheServiceCannotBeReachedAsync()
  {
    var cells = new[] { new GeoPoint(59.9, 10.75), new GeoPoint(61, 11), new GeoPoint(63, 10) }.Select(position => (WeatherCell.Of(position), new DateOnly(2024, 6, 1))).ToArray();
    var time = new VirtualTime();
    var offline = new FakeService(time, _ => throw new HttpRequestException("No route to host"));
    var lookup = new WeatherLookup(new WeatherClient(new HttpClient(offline), time.Pacing), enabled: true);
    var result = await lookup.FetchAsync(cells, (_, _) => false, Today, CancellationToken.None);
    Check(offline.Requests.Count == 1 && result.Failed.Single().Failure == WeatherFailure.Unreachable && result.NotSent.Count == 2, "Without any response, the other runs of the pass are not sent.");
    Check(result.Fetched.Count == 0, "Nothing of a failed run is cached.");

    var failing = new FakeService(time, Status(HttpStatusCode.InternalServerError), Answer());
    var partial = await new WeatherLookup(new WeatherClient(new HttpClient(failing), time.Pacing), enabled: true).FetchAsync(cells, (_, _) => false, Today, CancellationToken.None);
    Check(partial.Failed.Single().StatusCode == 500 && partial.Fetched.Select(day => day.Item1).Distinct().Count() == 2 && failing.Requests.Count == 3, "A run that fails with an HTTP status does not stop the others.");

    var limiting = new FakeService(time, Status(HttpStatusCode.TooManyRequests), Answer());
    var resting = new WeatherClient(new HttpClient(limiting), time.Pacing);
    var limited = await new WeatherLookup(resting, enabled: true).FetchAsync(cells, (_, _) => false, Today, CancellationToken.None);
    Check(limiting.Requests.Count == 1 && limited.Failed.Single().Failure == WeatherFailure.RateLimited && limited.NotSent.Count == 2, "A rest the service asks for stops the pass: the other runs are not sent.");
    var whileResting = await new WeatherLookup(resting, enabled: true).FetchAsync(cells, (_, _) => false, Today, CancellationToken.None);
    Check(limiting.Requests.Count == 1 && whileResting.Failed.Count == 0 && whileResting.NotSent.Count == 3, "While the client rests no run is sent, and none counts as failed.");
  }

  private static async Task SendsNothingWhileLookupsAreOffAsync()
  {
    var time = new VirtualTime();
    var service = new FakeService(time, Answer());
    var lookup = new WeatherLookup(new WeatherClient(new HttpClient(service), time.Pacing), enabled: false);
    var result = await lookup.FetchAsync([(WeatherCell.Of(new GeoPoint(59.9, 10.75)), new DateOnly(2024, 6, 1))], (_, _) => false, Today, CancellationToken.None);
    Check(service.Requests.Count == 0 && result.LookupsOff && result.NotSent.Count == 1, "Weather is off until the user turns it on: nothing is sent.");
  }

  private static WeatherCellDay FullDay()
  {
    var run = Run(new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 1));
    var day = WeatherClient.Parse(Response(run.Start, run.End, WeatherClient.FullHourly), run, WeatherVariableSet.Full, partial: false)!.Values.Single();
    day.SetHour("pressure_msl", 7, 1013.2);
    day.SetHour("visibility", 7, 24_140);
    day.SetHour("snow_depth", 7, 0.23);
    day.SetHour("temperature_2m", 7, -12.3);
    return day;
  }

  private static void CellDaysRoundTripCompactly()
  {
    var day = FullDay();
    var bytes = WeatherCellDayCodec.Encode(day);
    Check(bytes.Length < 1_300, $"A cell day with every variable takes about 1.2 KB; got {bytes.Length} bytes.");
    var decoded = WeatherCellDayCodec.Decode(bytes);
    foreach (var variable in WeatherCellDay.HourlyVariables)
    {
      for (var hour = 0; hour < 24; hour++)
      {
        var expected = day.Hour(variable, hour);
        var actual = decoded.Hour(variable, hour);
        var tolerance = variable == "visibility" ? 5 : 0.005;
        Check(expected is null ? actual is null : actual is { } value && Math.Abs(value - expected.Value) <= tolerance, $"{variable} at hour {hour} round-trips.");
      }
    }

    foreach (var variable in WeatherCellDay.DailyVariables)
    {
      Check(decoded.Day(variable) is { } value && Math.Abs(value - day.Day(variable)!.Value) <= 0.5, $"Daily {variable} round-trips.");
    }

    Check(decoded.TimeZone == "Europe/Oslo" && decoded.UtcOffsetSeconds == 7_200 && decoded.Elevation == 23 && decoded.Api == WeatherApi.HistoricalForecast && decoded.Model == "best_match", "Provenance round-trips.");

    var run = Run(new DateOnly(2010, 6, 1), new DateOnly(2010, 6, 1), WeatherApi.Archive);
    var universal = WeatherClient.Parse(Response(run.Start, run.End, WeatherClient.UniversalHourly), run, WeatherVariableSet.Universal, partial: true)!.Values.Single();
    var small = WeatherCellDayCodec.Decode(WeatherCellDayCodec.Encode(universal));
    Check(small.Partial && small.Model == "era5_seamless" && small.Hour("pressure_msl", 3) is null && small.Hour("surface_pressure", 3) is not null, "A smaller set stays smaller: missing variables stay missing.");
  }

  private static void ReadsTheNearestHour()
  {
    var day = FullDay();
    var position = new GeoPoint(59.91, 10.76);
    var early = WeatherReadings.Hour(day, null, Local(2024, 6, 1, 10, 29), position)!;
    Check(early.Hour == "10:00" && early.Temperature == 2, "29 minutes past rounds down.");
    var late = WeatherReadings.Hour(day, null, Local(2024, 6, 1, 10, 30), position)!;
    Check(late.Hour == "11:00" && late.Temperature == 2.5 && late.Code == 61 && late.Condition == "rain" && late.Detail == "Light rain", "30 minutes past rounds up; code 61 is light rain.");
    Check(late.Visibility is null && late.Showers == 1.2 && late.Humidity == 75, "A value the service left empty is unknown, never zero.");
    Check(late.SunshineMinutes == 30 && late.IsDay == true, "Sunshine seconds become minutes.");
    Check(late.Day.High == 17.4 && late.Day.Sunrise == "04:12" && late.Day.DaylightMinutes == 1_098, "The day's values come with the hour.");
    Check(late.MinutesFromSunrise == 378 && late.MinutesToSunset == 720, "Minutes from sunrise and to sunset use the capture's own minute.");

    var next = FullDay();
    next.SetHour("temperature_2m", 0, 1.1);
    var midnight = WeatherReadings.Hour(day, next, Local(2024, 6, 1, 23, 40), position)!;
    Check(midnight.Hour == "00:00" && midnight.Temperature == 1.1 && midnight.Day.High == 17.4, "23:30 or later reads the next day's first hour; the day values stay the capture's own.");
    var noNext = WeatherReadings.Hour(day, null, Local(2024, 6, 1, 23, 40), position)!;
    Equal(noNext.Hour, "23:00", "Without the next day cached, 23:00 is read.");

    day.SetHour("weather_code", 5, null);
    day.SetHour("temperature_2m", 5, null);
    Check(WeatherReadings.Hour(day, null, Local(2024, 6, 1, 5, 10), position) is null, "No code and no temperature at that hour: no data for that hour.");

    Check(WeatherReadings.Condition(95) == ("thunder", "Thunderstorm") && WeatherReadings.Condition(66) == ("rain", "Freezing rain") && WeatherReadings.Condition(4) == ("unknown", "Unknown"), "The WMO table maps codes to conditions and details.");
  }

  private static void ReadsTheWholeDayForDateOnlyItems()
  {
    var day = FullDay();
    var whole = WeatherReadings.WholeDay(day)!;
    Check(whole.Day.Condition == "cloudy" && whole.Day.Detail == "Overcast" && whole.Day.Low == 8.2, "The whole-day reading takes the condition from the daily code.");
    day.SetHour("weather_code", 12, null);
    day.SetHour("temperature_2m", 12, null);
    Check(WeatherReadings.WholeDay(day) is not null, "The whole-day reading does not depend on the 12:00 hour.");
    day.SetDay("weather_code", null);
    day.SetDay("temperature_2m_max", null);
    day.SetDay("temperature_2m_min", null);
    Check(WeatherReadings.WholeDay(day) is null, "Without the daily code, high and low there is no data for that day.");
  }

  private static void DerivesSunPartOfDayAndLight()
  {
    // At solar noon the sun stands 90° − |latitude − declination| high; on day 172 the declination is 23.44°.
    var declination = -23.44 * Math.Cos(2 * Math.PI * (172 + 10) / 365);
    Near(WeatherReadings.SunElevation(60, 172, 13 * 60, 13 * 60), Math.Round(90 - (60 - declination), 1), 0.051, "At noon the elevation is 90° minus the latitude plus the declination.");
    Near(WeatherReadings.SunElevation(0, 81, 18 * 60, 12 * 60), 0, 1, "Six hours after noon on the equator near the equinox the sun sets.");
    Equal(WeatherReadings.PartOfDay(4 * 60, 5 * 60, 21 * 60, -5), "Dawn", "From an hour before sunrise to 30 minutes after it is dawn.");
    Equal(WeatherReadings.PartOfDay(3 * 60, 5 * 60, 21 * 60, -10), "Night", "Earlier is night.");
    Equal(WeatherReadings.PartOfDay(9 * 60, 5 * 60, 21 * 60, 30), "Morning", "Morning runs to noon.");
    Equal(WeatherReadings.PartOfDay(15 * 60, 5 * 60, 21 * 60, 30), "Afternoon", "Afternoon runs to an hour before sunset.");
    Equal(WeatherReadings.PartOfDay((20 * 60) + 10, 5 * 60, 21 * 60, 3), "Evening", "Evening is the hour to 30 minutes before sunset.");
    Equal(WeatherReadings.PartOfDay((20 * 60) + 45, 5 * 60, 21 * 60, 1), "Dusk", "Dusk is from 30 minutes before sunset to an hour after.");
    Equal(WeatherReadings.PartOfDay(13 * 60, null, null, 20), "Afternoon", "Under the midnight sun the sun's height decides.");
    Equal(WeatherReadings.Light(-5), "Blue hour", "−4° to −6° is the blue hour.");
    Equal(WeatherReadings.Light(2), "Golden hour", "Under 6° is the golden hour.");
  }

  private static void FindsTheLocationByTheRuleOrder()
  {
    var gpsPlace = new GeoPoint(60.0, 10.0);
    var other = new GeoPoint(60.2, 10.2);
    var routeSpot = new GeoPoint(61, 9);
    WeatherItem[] library =
    [
        new(1, At(2024, 6, 1, 12), Gps: gpsPlace, PlaceIds: ["town"]),
        new(2, At(2024, 6, 1, 13), Gps: other, PlaceIds: ["town"]),
        new(3, At(2024, 6, 1, 14), UserPosition: routeSpot, Gps: gpsPlace),
        new(4, At(2024, 6, 1, 15), HandRoutePosition: routeSpot),
        new(5, At(2024, 6, 1, 15), Inferred: new InferredPlace(5, routeSpot, InferredPlaceSource.Visit, null, null, "v", null, false, null, null)),
        new(6, At(2024, 6, 1, 15), Inferred: new InferredPlace(6, routeSpot, InferredPlaceSource.Visit, null, null, "v", null, true, null, null), PlaceIds: ["town"]),
        new(7, At(2024, 6, 1, 14, 30)),
        new(8, At(2024, 6, 1, 16, 1)),
        new(9, new StoryCaptureTime(Local(2024, 6, 15, 12), CapturePrecision.Month, CaptureSource.Folder), Gps: gpsPlace),
        new(10, StoryCaptureTime.None, Gps: gpsPlace),
        new(11, StoryCaptureTime.OnDate(new DateOnly(2024, 6, 2)), Gps: gpsPlace),
        new(12, StoryCaptureTime.At(Local(2024, 6, 2, 23, 30)), Gps: gpsPlace),
    ];
    var locations = new WeatherLocations(library);
    Equal(locations.Locate(library[2])!.Source, WeatherLocationSource.User, "A position the user gave wins over GPS.");
    Equal(locations.Locate(library[0])!.Source, WeatherLocationSource.Gps, "Own GPS comes next.");
    Equal(locations.Locate(library[3])!.Source, WeatherLocationSource.Route, "Then a route position the user set.");
    var inferred = locations.Locate(library[4])!;
    Check(inferred.Source == WeatherLocationSource.Inferred && inferred.InferredKind == InferredPlaceSource.Visit, "Then an inferred place, with its kind.");
    var centre = locations.Locate(library[5])!;
    Check(centre.Source == WeatherLocationSource.Place && Math.Abs(centre.Position.Latitude - 60.1) < 1e-9, "A place saved while there gives no weather; the named place's centre (mean of its GPS items) does.");
    var nearby = locations.Locate(library[6])!;
    Check(nearby.Source == WeatherLocationSource.Nearby && nearby.Position == gpsPlace, "Then the GPS item nearest in time within 2 hours.");
    Check(locations.Locate(library[7]) is null, "Over 2 hours from any GPS item there is no location.");

    Equal(locations.Need(library[8]).Missing, WeatherState.RoughDate, "A rough date gets no weather.");
    Equal(locations.Need(library[9]).Missing, WeatherState.NoDate, "No date gets no weather.");
    Equal(locations.Need(library[7]).Missing, WeatherState.NoLocation, "No location gets no weather.");
    var dateOnly = locations.Need(library[10]);
    Check(dateOnly.WholeDay && dateOnly.Key == "2024-06-02|60.000,10.000" && dateOnly.Days.SequenceEqual([new DateOnly(2024, 6, 2)]), "A date-only item reads the whole day, keyed by its date.");
    var lateNight = locations.Need(library[11]);
    Check(!lateNight.WholeDay && lateNight.Key == "2024-06-02T23:30:00|60.000,10.000" && lateNight.Days.Count == 2, "From 23:30 the next day is needed too; the key holds the time to the second.");
    Check(locations.Need(new WeatherItem(13, StoryCaptureTime.At(Local(2024, 6, 2, 16)), Gps: gpsPlace)).WholeDay, "A 16:00:00 stand-in reads the whole day.");
  }

  private static void ReadsWorkoutWeatherAtTheRouteMiddle()
  {
    RoutePoint[] route = [new(59.0, 10.0, 0, null, null, 0), new(59.9, 10.75, 1_800, null, null, 5_000), new(60.5, 11.0, 3_600, null, null, 10_000)];
    var needs = WorkoutWeatherReadings.Needs(route, Utc(2024, 6, 1, 21, 0), Utc(2024, 6, 1, 21, 45), 120)!.Value;
    Check(needs.Cell == WeatherCell.Of(new GeoPoint(59.9, 10.75)), "The cell is the simplified route's middle point.");
    Check(needs.Days.SequenceEqual([new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 2)]), "An end at 23:45 local needs the next day too.");
    Check(WorkoutWeatherReadings.Needs([route[0]], Utc(2024, 6, 1, 8), Utc(2024, 6, 1, 9), 120) is null, "A workout without a route gets no weather.");

    var day = FullDay();
    var read = WorkoutWeatherReadings.Read("w", route, Utc(2024, 6, 1, 8, 0), Utc(2024, 6, 1, 9, 10), 120, (_, date) => date == new DateOnly(2024, 6, 1) ? day : null)!;
    Check(read.Start!.Hour == "10:00" && read.End!.Hour == "11:00" && read.Day.High == 17.4, "Readings at the local start and end, with the day values.");
    Check(WorkoutWeatherReadings.Read("w", route, Utc(2024, 6, 1, 8), Utc(2024, 6, 1, 9), 120, (_, _) => null) is null, "Without cached days there is no workout weather.");
  }
}
