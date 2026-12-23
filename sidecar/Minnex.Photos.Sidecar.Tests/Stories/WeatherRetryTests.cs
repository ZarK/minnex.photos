using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;
using static StoryTestSupport;

/// <summary>
/// The weather retry as the app runs it: a round asks the engine for photos, the dispatcher makes the job and the weather
/// stages run it with a weather service that never touches the network. Each failed try of a cell day waits longer, a
/// failure that waiting does not change waits a month, and a cell day the service answers leaves the retries.
/// </summary>
internal static class WeatherRetryTests
{
  private static readonly DateTimeOffset Start = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);

  public static async Task RunAsync()
  {
    await PhotosMergedAwayWhileTheirLookupRanAreNotAskedForAsync();
    ARoundLooksUpThePhotosWhoseCellDayIsDue();
    FailedTriesOfACellDayWaitLongerEachTime();
    TheCacheSettlesAPhotoWhoseCellDayWaits();
    ALookupNotSentWhileTheServiceRestsIsNoTry();
    AFailingCellDayIsAskedForOncePerJob();
    AJobWithoutNetworkSendsOneRequest();
    OneLookupFindingNoServiceCountsOneTry();
    APassTakesWhatThePassBeforeItLearned();
    AFailedPassCommittedAfterAnAnswerLeavesNothingWaiting();
    PhotosInRecentlyDeletedDoNotWait();
    await RoundsAskOnlyWhenTheyMayAsync();
    OnlyTheLatestLookupTellsWhetherTheServiceIsReached();
    ADayWithoutNetworkMakesFourJobs();
    AnImportsAnswerEndsTheRoundsWait();
    AClockThatRanAheadHoldsNoRoundBack();
    ARoundReadsTheDueIndex();
    ANewLibraryReadsTheWeatherAnotherLibraryLookedUp();
  }

  /// <summary>
  /// What a lookup tells of the service counts only when nothing later is known. A lookup that finds no service when the
  /// rounds are due makes them wait the next wait; one inside that wait changes neither the tries nor the due time. An
  /// answer ends the wait, but not one to a lookup sent before the latest that found no service, and a lookup that found
  /// no service before the latest answer starts no wait. One after the answer starts the waits again from the first.
  /// </summary>
  private static void OnlyTheLatestLookupTellsWhetherTheServiceIsReached()
  {
    using var library = new StoryTestLibrary();
    var minute = TimeSpan.FromMinutes(1);
    var waits = WeatherRetryRows.Waits;
    string Text(DateTimeOffset moment) => WeatherRetryRows.Text(moment);

    Write(library, command => WeatherServiceReach.NotReached(command, Start));
    Equal(Reach(library), $"1 {Text(Start + waits[0])}", "A lookup that found no service: the rounds wait 5 minutes.");
    Write(library, command => WeatherServiceReach.NotReached(command, Start + (2 * minute)));
    Equal(Reach(library), $"1 {Text(Start + waits[0])}", "One inside that wait changes neither the tries nor the due time.");
    Write(library, command => WeatherServiceReach.Answered(command, Start + minute));
    Equal(Reach(library), $"1 {Text(Start + waits[0])}", "An answer to a lookup sent before the latest that found no service does not end the wait.");
    Write(library, command => WeatherServiceReach.NotReached(command, Start + waits[0]));
    Equal(Reach(library), $"2 {Text(Start + waits[0] + waits[1])}", "One when the rounds are due makes them wait 30 minutes.");

    var answeredAt = Start + waits[0] + minute;
    Write(library, command => WeatherServiceReach.Answered(command, answeredAt));
    Equal(Reach(library), $"0 {Text(answeredAt)}", "An answer ends the wait.");
    Write(library, command => WeatherServiceReach.NotReached(command, answeredAt - TimeSpan.FromSeconds(30)));
    Equal(Reach(library), $"0 {Text(answeredAt)}", "A lookup that found no service before that answer starts no wait.");
    Write(library, command => WeatherServiceReach.NotReached(command, answeredAt + minute));
    Equal(Reach(library), $"1 {Text(answeredAt + minute + waits[0])}", "One after it starts the waits again from the first.");
  }

  /// <summary>
  /// The network is down for a day. An import of 100 photos on 100 cell days finds no service, and from then a round
  /// comes every 5 minutes, while the engine starts again every 2 hours with a client that never rested. After each
  /// round whose job found no service the rounds wait longer (5 minutes, 30 minutes, 2 hours, 12 hours, then a day): the
  /// day's 288 rounds make 4 jobs, each sending one request, and every photo still says the service was not reached.
  /// Then the network comes back, and the next round that is due gives every photo its weather.
  /// </summary>
  private static void ADayWithoutNetworkMakesFourJobs()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photos = Enumerable.Range(0, 5 * FetchWeatherStageExecutor.LookupItemsPerBatch)
        .Select(index => library.AddItem("2018-07-21T13:44:02", lat: 58.0 + (index * 0.1), lon: 7.5))
        .ToArray();
    var network = new Network();
    WeatherClient Client() => new(new HttpClient(network), time.Pacing);
    RunLane(library, new FetchWeatherStageExecutor(library.Weather, Client(), utcNow: () => Start), photos);
    Equal(network.Requests, 1, "The import sends one request.");
    Equal(Reach(library), $"1 {WeatherRetryRows.Text(Start + WeatherRetryRows.Waits[0])}", "It found no service: the rounds wait 5 minutes.");

    var engine = new RetryEngine(library, Client());
    try
    {
      var day = Start + TimeSpan.FromDays(1);
      var restart = TimeSpan.FromHours(2);
      var rounds = 0;
      var jobs = new List<TimeSpan>();
      for (var at = Start + WeatherRetry.Interval; at <= day; at += WeatherRetry.Interval)
      {
        if ((at - Start).Ticks % restart.Ticks == 0)
        {
          // The engine starts again: a new retry, and a client that never rested.
          engine.Dispose();
          engine = new RetryEngine(library, Client());
        }

        engine.At = at;
        var sent = network.Requests;
        var round = engine.Round();
        rounds++;
        if (round.Jobs.Count > 0)
        {
          jobs.Add(at - Start);
          Equal(network.Requests - sent, 1, $"The job {at - Start} after the import sends one request.");
        }
      }

      Console.WriteLine($"weather retry: a day without network, {rounds} rounds every {WeatherRetry.Interval.TotalMinutes:0} minutes and a restart every {restart.TotalHours:0} hours made {jobs.Count} job(s), {string.Join(", ", jobs)} after the import");
      Equal(rounds, 288, "A round comes every 5 minutes for a day.");
      var expected = new[] { TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(35), new TimeSpan(2, 35, 0), new TimeSpan(14, 35, 0) };
      Check(jobs.SequenceEqual(expected), $"Each round whose job found no service makes the rounds wait longer: jobs {string.Join(", ", jobs)} after the import.");
      Equal(network.Requests, 1 + expected.Length, "The day sends one request per job.");
      Equal(Reach(library), $"5 {WeatherRetryRows.Text(Start + expected[^1] + TimeSpan.FromDays(1))}", "The rounds now wait a day.");
      Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'unreachable';"), (long)photos.Length, "Every photo says the service was not reached.");
      Equal(library.Scalar<long>("SELECT SUM(tries) FROM weather_cell_day_retries;"), (long)WeatherPlanner.FreeDays * network.Requests, "Only the cell days of the requests sent count a try, none for a lookup not sent.");

      network.Up = true;
      var back = day;
      for (var at = day + WeatherRetry.Interval; at <= day + TimeSpan.FromDays(2) && back == day; at += WeatherRetry.Interval)
      {
        engine.At = at;
        if (engine.Round().Jobs.Count > 0)
        {
          back = at;
        }
      }

      Equal(back - Start, expected[^1] + TimeSpan.FromDays(1), "The network is back: the first round that makes a job is the one due a day after the last.");
      Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'hour';"), (long)photos.Length, "Its job gives every photo its weather.");
      Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "No photo waits any more.");
      Equal(Reach(library), $"0 {WeatherRetryRows.Text(back)}", "The answers ended the rounds' wait.");
    }
    finally
    {
      engine.Dispose();
    }
  }

  /// <summary>
  /// Three rounds' jobs found no service after an import that found none, so the rounds wait 12 hours, as does the cell
  /// day each job asked for, and the network comes back. A round while they wait makes no job. A photo imported then
  /// gets an answer, which ends the rounds' wait and makes every cell day whose lookup found no service due: the next
  /// round's job gives all the photos that waited their weather.
  /// </summary>
  private static void AnImportsAnswerEndsTheRoundsWait()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photos = Enumerable.Range(0, 2 * FetchWeatherStageExecutor.LookupItemsPerBatch)
        .Select(index => library.AddItem("2018-07-21T13:44:02", lat: 58.0 + (index * 0.1), lon: 7.5))
        .ToArray();
    var network = new Network();
    WeatherClient Client() => new(new HttpClient(network), time.Pacing);
    RunLane(library, new FetchWeatherStageExecutor(library.Weather, Client(), utcNow: () => Start), photos);
    using var engine = new RetryEngine(library, Client());
    var jobs = 0;
    var threeHours = Start + TimeSpan.FromHours(3);
    for (var at = Start + WeatherRetry.Interval; at < threeHours; at += WeatherRetry.Interval)
    {
      engine.At = at;
      jobs += engine.Round().Jobs.Count;
    }

    Equal(jobs, 3, "Three rounds made a job.");
    var roundsDue = WeatherRetryRows.Text(Start + new TimeSpan(14, 35, 0));
    Equal(Reach(library), $"4 {roundsDue}", "The rounds wait 12 hours after the last.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits WHERE due_at = $due;", ("$due", roundsDue)) > 0, "The photos of the cell day each job asked for wait as long.");

    network.Up = true;
    engine.At = threeHours;
    var sent = network.Requests;
    var waiting = engine.Round();
    Check(waiting.Asked == 0 && waiting.Jobs.Count == 0 && network.Requests == sent, "A round while the rounds wait makes no job, though the network is back.");

    var imported = library.AddItem("2024-05-17T09:12:44", lat: 63.4305, lon: 10.3951);
    var importedAt = threeHours + TimeSpan.FromMinutes(1);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Client(), utcNow: () => importedAt), new[] { imported });
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", imported)), "hour", "The imported photo gets its weather.");
    Equal(Reach(library), $"0 {WeatherRetryRows.Text(importedAt)}", "Its answer ends the rounds' wait.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM weather_cell_day_retries WHERE failure = 'unreachable' AND (tries > 0 OR due_at > $at);", ("$at", WeatherRetryRows.Text(importedAt))), 0L, "No cell day whose lookup found no service counts a try or waits any more.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits WHERE due_at > $at;", ("$at", WeatherRetryRows.Text(importedAt))), 0L, "Every photo that waited is due.");

    engine.At = threeHours + WeatherRetry.Interval;
    var round = engine.Round();
    Equal(round.Asked, photos.Length, "The next round asks for every photo that waited.");
    Equal(round.Jobs.Count, 1, "It makes one job.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'hour';"), (long)photos.Length + 1, "The job gives them their weather.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "No photo waits any more.");
  }

  /// <summary>
  /// The clock ran ten days ahead while a lookup found no service, then it was put right. The wait that lookup set is
  /// longer than the longest wait, so it holds no round back: the next round asks for the photo that is due, and the
  /// service's answer ends the wait though it came before the time the wrong clock wrote.
  /// </summary>
  private static void AClockThatRanAheadHoldsNoRoundBack()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photo = library.AddItem("2018-07-21T13:44:02", lat: 58.0, lon: 7.5);
    var network = new Network();
    WeatherClient Client() => new(new HttpClient(network), time.Pacing);
    RunLane(library, new FetchWeatherStageExecutor(library.Weather, Client(), utcNow: () => Start), new[] { photo });
    var ahead = Start + TimeSpan.FromDays(10);
    Write(library, command => WeatherServiceReach.NotReached(command, ahead));
    Equal(Reach(library), $"2 {WeatherRetryRows.Text(ahead + WeatherRetryRows.Waits[1])}", "A lookup on a clock ten days ahead found no service.");

    network.Up = true;
    using var engine = new RetryEngine(library, Client());
    engine.At = Start + WeatherRetry.Interval;
    var round = engine.Round();
    Equal(round.Jobs.Count, 1, "With the clock put right, the round asks for the photo that is due.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", photo)), "hour", "The photo gets its weather.");
    Equal(Reach(library), $"0 {WeatherRetryRows.Text(engine.At.Value)}", "The answer ends the wait the wrong clock set.");
  }

  /// <summary>The tries and due time of the rounds' wait after lookups that found no service; null without one.</summary>
  private static string? Reach(StoryTestLibrary library) => library.Scalar<string?>("SELECT tries || ' ' || due_at FROM weather_service_reach;");

  /// <summary>
  /// Two cell days are due after a lookup that found no service each, and a photo's cell day was never looked up. The
  /// service asks for a rest at the first request: that cell day waits longer; the other was not tried and keeps its
  /// due time, and as the service answered, its lookup that found no service counts no try any more; the new one is due
  /// at once. A pass while the client rests sends nothing and changes no try or wait. The photos not tried are due
  /// (rounds ask for them once the client no longer rests); the one refused for a rest waits.
  /// </summary>
  private static void ALookupNotSentWhileTheServiceRestsIsNoTry()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var bergen = library.AddItem("2018-08-11T15:02:44", lat: 60.3913, lon: 5.3221);
    var trondheim = library.AddItem("2018-08-12T10:15:03", lat: 63.4305, lon: 10.3951);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time), utcNow: () => Start), new[] { bergen });
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time), utcNow: () => Start), new[] { trondheim });
    var bodo = library.AddItem("2018-08-13T21:40:17", lat: 67.2804, lon: 14.4049);
    var cellDays = new Dictionary<string, (WeatherCell Cell, string Date)>
    {
      [bergen] = (WeatherCell.Of(new GeoPoint(60.3913, 5.3221)), "2018-08-11"),
      [trondheim] = (WeatherCell.Of(new GeoPoint(63.4305, 10.3951)), "2018-08-12"),
      [bodo] = (WeatherCell.Of(new GeoPoint(67.2804, 14.4049)), "2018-08-13"),
    };
    string? Retry(string photo, string column) => library.Scalar<string?>(
        $"SELECT CAST({column} AS TEXT) FROM weather_cell_day_retries WHERE latitude_steps = $lat AND longitude_steps = $lon AND date = $date;",
        ("$lat", cellDays[photo].Cell.LatitudeSteps),
        ("$lon", cellDays[photo].Cell.LongitudeSteps),
        ("$date", cellDays[photo].Date));
    string? WaitOf(string id) => library.Scalar<string?>("SELECT due_at FROM item_weather_waits WHERE minnex_item_id = $id;", ("$id", id));
    var firstDue = WeatherRetryRows.Text(Start + WeatherRetryRows.Waits[0]);
    Equal(Retry(bergen, "tries"), "1", "Bergen's cell day failed once.");
    Equal(Retry(trondheim, "tries"), "1", "Trondheim's cell day failed once.");

    // The runs of a pass go from south to north: Bergen's request is sent first, and the service asks for a rest.
    var at = Start + WeatherRetryRows.Waits[0];
    var limiting = new WeatherTests.FakeService(time, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"reason\":\"Minutely API request limit exceeded.\"}", Encoding.UTF8, "application/json") });
    var client = new WeatherClient(new HttpClient(limiting), time.Pacing);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, utcNow: () => at), new[] { bergen, trondheim, bodo });
    Equal(limiting.Requests.Count, 1, "One request is sent: the service asks for a rest.");
    Check(client.Resting, "The client rests.");
    Equal(Retry(bergen, "failure"), "rate_limited", "Bergen's cell day was refused for a rest.");
    Equal(Retry(bergen, "tries"), "2", "That counts a second try.");
    Equal(Retry(bergen, "due_at"), WeatherRetryRows.Text(at + WeatherRetryRows.Waits[1]), "It waits 30 minutes.");
    Equal(Retry(trondheim, "failure"), "unreachable", "Trondheim's cell day was not sent: it keeps its failure.");
    Equal(Retry(trondheim, "tries"), "0", "The service answered: its lookup that found no service counts no try any more.");
    Equal(Retry(trondheim, "due_at"), firstDue, "It keeps its due time.");
    Equal(Retry(bodo, "failure"), WeatherRetryRows.NotSent, "Bodø's cell day, never looked up, was not sent.");
    Equal(Retry(bodo, "tries"), "0", "It has no try yet.");
    Equal(WaitOf(bodo), WeatherRetryRows.Text(at), "Its photo is due at once.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", bodo)), "unreachable", "Its photo says the service was not reached.");

    var later = at + TimeSpan.FromMinutes(1);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, utcNow: () => later), new[] { bergen, trondheim, bodo });
    Equal(limiting.Requests.Count, 1, "While the client rests nothing is sent.");
    Equal($"{Retry(bergen, "tries")} {Retry(trondheim, "tries")} {Retry(bodo, "tries")}", "2 0 0", "A pass while the client rests counts no try.");
    Equal($"{Retry(bergen, "due_at")} {Retry(trondheim, "due_at")} {WaitOf(bodo)}", $"{WeatherRetryRows.Text(at + WeatherRetryRows.Waits[1])} {firstDue} {WeatherRetryRows.Text(at)}", "And moves no due time.");

    using var connection = PipelineSqlite.OpenRead(library.Path);
    Check(WeatherRetry.Due(connection, later, 10).ToHashSet().SetEquals(new[] { trondheim, bodo }), "The photos not tried are due; the one refused for a rest waits 30 minutes.");
  }

  /// <summary>
  /// 100 photos of one cell day wait after a failed lookup, and the service is slow and answers HTTP 500. The round's job
  /// takes them in five passes of 20, which may run before the engine wrote the pass before them: the first pass asks for
  /// the cell day once, and the passes after it do not ask again, so the job ends after that one answer. The photos say
  /// the service was not reached and wait for the cell day's next try.
  /// </summary>
  private static void AFailingCellDayIsAskedForOncePerJob()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photos = Enumerable.Range(0, 5 * FetchWeatherStageExecutor.LookupItemsPerBatch)
        .Select(index => library.AddItem(new DateTime(2019, 10, 14, 7, 0, 0).AddSeconds(index * 397).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), lat: 62.0710, lon: 6.1512))
        .ToArray();
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time)), photos);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), (long)photos.Length, "Every photo waits after the failed lookup.");

    var answer = TimeSpan.FromSeconds(1);
    var failing = new SlowService(answer, HttpStatusCode.InternalServerError);
    using var engine = new RetryEngine(library, new WeatherClient(new HttpClient(failing), time.Pacing)) { Ahead = WeatherRetryRows.Waits[0] + TimeSpan.FromSeconds(5) };
    var round = engine.Round();
    Console.WriteLine($"weather retry: a job of {photos.Length} photos on one cell day the service fails after {answer.TotalSeconds:0} s sent {failing.Requests} request(s) and ran {round.Ran.TotalSeconds:0.00} s");
    Equal(round.Asked, photos.Length, "The round asks for every photo.");
    Equal(round.Jobs.Count, 1, "One job looks them up.");
    Equal(engine.JobState(round.Jobs[0]), "completed", "The job ends.");
    Equal(failing.Requests, 1, "The job asks for the cell day once.");
    Check(round.Ran < TestWait.Limit, $"The job ends after that one answer: it ran {round.Ran.TotalSeconds:0.0} s.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'unreachable';"), (long)photos.Length, "Every photo says the service was not reached.");
    Equal(library.Scalar<long>("SELECT tries FROM weather_cell_day_retries WHERE date = '2019-10-14';"), 2L, "The job's try counts once.");
    var due = WeatherRetryRows.Moment(library.Scalar<string>("SELECT due_at FROM weather_cell_day_retries WHERE date = '2019-10-14';"));
    Check(due - engine.Now() > WeatherRetryRows.Waits[1] - TimeSpan.FromMinutes(1), $"The cell day waits as a second try: due {due:O}.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits WHERE due_at = $due;", ("$due", WeatherRetryRows.Text(due))), (long)photos.Length, "Every photo waits for it.");
  }

  /// <summary>
  /// 100 photos of 100 cell days wait after a failed lookup, and the network hangs until the request times out. The
  /// round's job sends its first request; after it found no service the job's later passes send nothing, so the job
  /// ends after that one timeout, and every photo says the service was not reached and waits. Only the cell days of the
  /// request sent count a try: the others keep their tries and due time. The job of the next round once they are due
  /// again sends one request too.
  /// </summary>
  private static void AJobWithoutNetworkSendsOneRequest()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photos = Enumerable.Range(0, 5 * FetchWeatherStageExecutor.LookupItemsPerBatch)
        .Select(index => library.AddItem("2018-07-21T13:44:02", lat: 58.0 + (index * 0.1), lon: 7.5))
        .ToArray();
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time)), photos);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), (long)photos.Length, "Every photo waits after the failed lookup.");
    const string Retries = "SELECT latitude_steps || ' ' || date || ' ' || tries || ' ' || due_at FROM weather_cell_day_retries;";
    var before = library.Column(Retries);
    var triesBefore = library.Scalar<long>("SELECT SUM(tries) FROM weather_cell_day_retries;");

    var timeout = TimeSpan.FromSeconds(1);
    var hanging = new HangingNetwork();
    using var engine = new RetryEngine(library, new WeatherClient(new HttpClient(hanging) { Timeout = timeout }, time.Pacing)) { Ahead = WeatherRetryRows.Waits[0] + TimeSpan.FromSeconds(5) };
    var round = engine.Round();
    Console.WriteLine($"weather retry: a job of {photos.Length} photos on {photos.Length} cell days with a network that times out after {timeout.TotalSeconds:0} s sent {hanging.Requests} request(s) and ran {round.Ran.TotalSeconds:0.00} s");
    Equal(round.Asked, photos.Length, "The round asks for every photo.");
    Equal(round.Jobs.Count, 1, "One job looks them up.");
    Equal(engine.JobState(round.Jobs[0]), "completed", "The job ends.");
    Equal(hanging.Requests, 1, "The job sends one request.");
    Check(round.Ran < TestWait.Limit, $"The job ends after that one timeout: it ran {round.Ran.TotalSeconds:0.0} s.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'unreachable';"), (long)photos.Length, "Every photo says the service was not reached.");
    var tried = library.Column(Retries).Except(before).ToArray();
    Check(
        tried.Length == WeatherPlanner.FreeDays && tried.Select(row => row.Split(' ')[0]).Distinct().Count() == 1,
        $"Only the cell days of the one request sent count a try; the others keep their tries and due time: {string.Join(", ", tried)}.");
    Equal(library.Scalar<long>("SELECT SUM(tries) FROM weather_cell_day_retries;"), triesBefore + WeatherPlanner.FreeDays, "Each of them counts one try more.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits AS w JOIN weather_cell_day_retries AS r USING (latitude_steps, longitude_steps, date) WHERE w.due_at = r.due_at;"), (long)photos.Length, "Every photo waits as long as its cell day.");

    engine.Ahead = WeatherRetryRows.Waits[0] + WeatherRetryRows.Waits[1] + TimeSpan.FromMinutes(1);
    round = engine.Round();
    Equal(round.Asked, photos.Length, "Once they are due again a round asks for every photo.");
    Equal(hanging.Requests, 2, "Its job sends one request too.");
  }

  /// <summary>
  /// A job looks up 100 photos of 100 cell days never looked up, and its first request finds no service (a name that
  /// did not resolve once); the service answers again after it. The job's later passes send nothing until the first
  /// wait ended: only the cell days of the request sent count a try, the others count none and are due at the first
  /// wait, and every photo says the service was not reached and waits as long as its cell day. No round asks before the
  /// first wait ended; the round at it asks for every photo, and its job gives them their weather.
  /// </summary>
  private static void OneLookupFindingNoServiceCountsOneTry()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photos = Enumerable.Range(0, 5 * FetchWeatherStageExecutor.LookupItemsPerBatch)
        .Select(index => library.AddItem("2018-07-21T13:44:02", lat: 58.0 + (index * 0.1), lon: 7.5))
        .ToArray();
    var service = new WeatherTests.FakeService(time, _ => throw new HttpRequestException("Name not resolved."), WeatherTests.Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    RunLane(library, new FetchWeatherStageExecutor(library.Weather, client, utcNow: () => Start), photos);
    var firstWait = Start + WeatherRetryRows.Waits[0];
    Equal(service.Requests.Count, 1, "The job sends one request.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'unreachable';"), (long)photos.Length, "Every photo says the service was not reached.");
    Equal(library.Scalar<long>("SELECT COUNT(DISTINCT latitude_steps) FROM weather_cell_day_retries WHERE tries = 1;"), 1L, "Only the cell days of the request sent count a try.");
    Equal(library.Scalar<long>("SELECT COUNT(DISTINCT latitude_steps) FROM weather_cell_day_retries WHERE tries = 0 AND failure = 'unreachable';"), (long)photos.Length - 1, "The cell days of the others count none: the service was not reached.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM weather_cell_day_retries WHERE due_at <> $due;", ("$due", WeatherRetryRows.Text(firstWait))), 0L, "Every cell day is due at the first wait.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits WHERE due_at = $due;", ("$due", WeatherRetryRows.Text(firstWait))), (long)photos.Length, "Every photo waits as long.");
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      Equal(WeatherRetry.Due(connection, firstWait - TimeSpan.FromSeconds(1), WeatherRetry.ItemsPerRound).Count, 0, "No round asks before the first wait ended.");
      Equal(WeatherRetry.Due(connection, firstWait, WeatherRetry.ItemsPerRound).Count, photos.Length, "The round at the first wait asks for every photo.");
    }

    RunLane(library, new FetchWeatherStageExecutor(library.Weather, client, utcNow: () => firstWait), photos);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'hour';"), (long)photos.Length, "Its job gives every photo its weather.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM weather_cell_day_retries;"), 0L, "No cell day is retried any more.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "No photo waits any more.");
  }

  /// <summary>
  /// The cache stage of a job settles a photo whose cell day waits after a failed lookup: the photo says at once that the
  /// service was not reached and waits as long as its cell day, and the lookup stage does not take it. Once the cell day
  /// is due the cache leaves the photo to the lookup.
  /// </summary>
  private static void TheCacheSettlesAPhotoWhoseCellDayWaits()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var tried = library.AddItem("2019-10-03T16:26:56", lat: 59.8767, lon: 10.6134);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time), utcNow: () => Start), new[] { tried });
    var joined = library.AddItem("2019-10-03T16:27:10", lat: 59.8765, lon: 10.6136);
    string? FromCache(DateTimeOffset at) => library
        .RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time), utcNow: () => at, lookups: false), new[] { joined })
        .Single().Result.OutputFields?[StoryStageContracts.WeatherFromCacheField.Value];

    Equal(FromCache(Start + TimeSpan.FromMinutes(1)), FetchWeatherStageExecutor.Settled, "The cache settles a photo whose cell day waits: the lookup does not take it.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", joined)), "unreachable", "The photo says at once that the service was not reached.");
    Equal(library.Scalar<string>("SELECT due_at FROM item_weather_waits WHERE minnex_item_id = $id;", ("$id", joined)), WeatherRetryRows.Text(Start + WeatherRetryRows.Waits[0]), "It waits as long as its cell day.");
    Equal(FromCache(Start + WeatherRetryRows.Waits[0]), FetchWeatherStageExecutor.NeedsLookup, "Once the cell day is due the cache leaves the photo to the lookup.");
  }

  /// <summary>
  /// One job's lookup lane runs each pass before the pass before it was written, as the engine may. A cell day the
  /// service answered in the first pass gives the photos of the second their weather without a request; a cell day
  /// whose lookup failed in the first is not asked for in the second, whose photos say at once that the service was not
  /// reached and wait for it.
  /// </summary>
  private static void APassTakesWhatThePassBeforeItLearned()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    string[] Photos(string day, double lat, double lon) => Enumerable.Range(0, 2 * FetchWeatherStageExecutor.LookupItemsPerBatch)
        .Select(index => library.AddItem($"{day}T{8 + (index / 6):00}:{index % 6 * 10:00}:00", lat: lat, lon: lon))
        .ToArray();

    var answered = Photos("2021-06-12", 59.9139, 10.7522);
    var service = new WeatherTests.FakeService(time, WeatherTests.Answer());
    RunLane(library, new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(service), time.Pacing), utcNow: () => Start), answered);
    Equal(service.Requests.Count, 1, "The cell day answered in the first pass is not asked for in the second.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'hour';"), (long)answered.Length, "Every photo has its weather.");

    var failed = Photos("2021-06-13", 60.3913, 5.3221);
    var failing = new WeatherTests.FakeService(time, _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    RunLane(library, new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(failing), time.Pacing), utcNow: () => Start), failed);
    Equal(failing.Requests.Count, 1, "The cell day that failed in the first pass is not asked for in the second.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'unreachable';"), (long)failed.Length, "Every photo of it says the service was not reached.");
    Equal(library.Scalar<string>("SELECT tries || ' ' || due_at FROM weather_cell_day_retries WHERE date = '2021-06-13';"), $"1 {WeatherRetryRows.Text(Start + WeatherRetryRows.Waits[0])}", "It counts one try and waits its first wait.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits WHERE due_at = $due;", ("$due", WeatherRetryRows.Text(Start + WeatherRetryRows.Waits[0]))), (long)failed.Length, "Every photo of it waits as long.");
  }

  /// <summary>
  /// A pass of the retry reads a photo whose cell day is due and finds no service. Before it commits, another pass of the
  /// same photo (an import that joined a copy to it) gets the answer and commits. The failed pass then writes nothing
  /// over that weather, keeps no failure for a cell day the cache has, and leaves nothing waiting: no round makes a job
  /// for the photo. A wait left over from before goes with the next pass of the photo, and no round asks for a photo
  /// whose weather is known.
  /// </summary>
  private static void AFailedPassCommittedAfterAnAnswerLeavesNothingWaiting()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photo = library.AddItem("2012-09-08T08:51:05", lat: 37.8380, lon: 23.5760);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time), utcNow: () => Start), new[] { photo });
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 1L, "The photo waits after its failed lookup.");

    var due = Start + WeatherRetryRows.Waits[0];
    var failed = new FetchWeatherStageExecutor(library.Weather, Offline(time), utcNow: () => due).Pass(library.Path, [new PipelineWorkItem($"work_{photo}", 0, null, null, photo)], CancellationToken.None);
    var service = new WeatherTests.FakeService(time, WeatherTests.Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, utcNow: () => due), new[] { photo });
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", photo)), "hour", "The answering pass gives the photo its weather.");
    Commit(library, failed);
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", photo)), "hour", "The failed pass writes nothing over it.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "Nothing waits.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM weather_cell_day_retries;"), 0L, "No failure is kept for the cell day the cache has.");

    using var engine = new RetryEngine(library, client) { Ahead = TimeSpan.FromDays(2) };
    var sent = service.Requests.Count;
    var round = engine.Round();
    Check(round.Asked == 0 && round.Jobs.Count == 0 && service.Requests.Count == sent, $"No round asks for the photo: it asked for {round.Asked} and made {round.Jobs.Count} job(s).");

    library.Execute(
        "INSERT INTO item_weather_waits (minnex_item_id, latitude_steps, longitude_steps, date, due_at) VALUES ($id, 757, 472, '2012-09-08', '2026-10-02T14:45:07.9192002Z');",
        ("$id", photo));
    round = engine.Round();
    Check(round.Asked == 0 && round.Jobs.Count == 0, "No round asks for a photo whose weather is known, whatever waits.");
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client), new[] { photo });
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "The next pass of the photo removes the wait, though its weather did not change.");
  }

  /// <summary>
  /// A photo in recently deleted does not wait, and no pass gives it a wait; restored, it waits again for its cell day.
  /// </summary>
  private static void PhotosInRecentlyDeletedDoNotWait()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photo = library.AddItem("2020-02-29T12:12:12", lat: 59.9139, lon: 10.7522);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time), utcNow: () => Start), new[] { photo });
    var due = library.Scalar<string>("SELECT due_at FROM item_weather_waits WHERE minnex_item_id = $id;", ("$id", photo));
    var (_, minnexItems) = LibraryIdentityIntent.Create(library.Path, "host_test");

    minnexItems.Delete(photo);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "A deleted photo stops waiting.");
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time), utcNow: () => Start), new[] { photo });
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "No pass gives a deleted photo a wait.");

    minnexItems.Restore(photo);
    Equal(library.Scalar<string?>("SELECT due_at FROM item_weather_waits WHERE minnex_item_id = $id;", ("$id", photo)), due, "A restored photo waits again, as long as its cell day.");
  }

  /// <summary>
  /// Two files of one photo are merged while the weather lookup of the later one runs and finds no service. The service
  /// answers again and the photo that stays gets its weather. No round asks for the photo merged away: it has no
  /// weather row and nothing waits for it.
  /// </summary>
  private static async Task PhotosMergedAwayWhileTheirLookupRanAreNotAskedForAsync()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var kept = library.AddItem("2023-03-26T18:31:36", lat: 59.8812, lon: 10.6256);
    var merged = library.AddItem("2023-03-26T18:31:36", lat: 59.8812, lon: 10.6256);
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-01T00:00:00.000Z' WHERE id = $id;", ("$id", kept));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-02T00:00:00.000Z' WHERE id = $id;", ("$id", merged));
    var (_, minnexItems) = LibraryIdentityIntent.Create(library.Path, "host_test");

    // The lookup of the later file reads it, the files are found to be one photo, and the lookup commits.
    var time = new WeatherTests.VirtualTime();
    var held = new HeldFacts();
    held.Hold();
    var lookup = Task.Run(() => library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time), held), new[] { merged }));
    Check(held.WaitEntered(), "The lookup reads the photo.");
    Equal(minnexItems.Merge(kept, merged, "duplicate"), kept, "The earlier file's photo stays.");
    held.Release();
    await lookup;

    // Once the cell day is due the service answers again: the photo that stays gets its weather, as any later job gives it.
    var service = new WeatherTests.FakeService(time, WeatherTests.Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, utcNow: () => DateTimeOffset.UtcNow + WeatherRetryRows.Waits[0]), new[] { kept });
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", kept)), "hour", "The photo that stays has its weather.");
    var sent = service.Requests.Count;

    // Every wait of a first try has ended.
    using var engine = new RetryEngine(library, client) { Ahead = TimeSpan.FromDays(2) };
    var round = engine.Round();
    var state = library.Scalar<string?>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", merged)) ?? "none";
    Check(
        round.Asked == 0 && round.Jobs.Count == 0,
        $"A round asks for no photo merged away: it asked for {round.Asked} photo(s) and made {round.Jobs.Count} job(s) that sent {service.Requests.Count - sent} request(s), and the merged-away photo's weather row says '{state}'.");
    Equal(state, "none", "No weather row is written for a photo merged away while its lookup ran.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "Nothing waits: the photo that stays has its weather.");

    // A wait of a photo the library no longer has: the round asks only for photos it shows.
    library.Execute(
        "INSERT INTO item_weather_waits (minnex_item_id, latitude_steps, longitude_steps, date, due_at) VALUES ($id, 1198, 213, '2023-03-26', '2026-10-02T02:47:15.4625379Z');",
        ("$id", merged));
    round = engine.Round();
    Check(round.Asked == 0 && round.Jobs.Count == 0, $"A round never asks for a photo merged away: it asked for {round.Asked} and made {round.Jobs.Count} job(s).");
  }

  /// <summary>
  /// Photos whose lookup found no service, their cell day not cached: no round asks before the cell day's first wait
  /// ended; then one round makes one job, which looks them up and gives them their weather; the next round has nothing
  /// due and makes no job.
  /// </summary>
  private static void ARoundLooksUpThePhotosWhoseCellDayIsDue()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var first = library.AddItem("2019-10-14T10:40:57", lat: 62.0710, lon: 6.1512);
    var second = library.AddItem("2019-10-14T10:11:39", lat: 62.0712, lon: 6.1515);
    var time = new WeatherTests.VirtualTime();
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time)), new[] { first, second });
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'unreachable';"), 2L, "Both photos say the service was not reached.");
    Equal(library.WeatherDayCount(), 0L, "Their cell day is not cached.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 2L, "Both photos wait for it.");

    var service = new WeatherTests.FakeService(time, WeatherTests.Answer());
    using var engine = new RetryEngine(library, new WeatherClient(new HttpClient(service), time.Pacing));
    var early = engine.Round();
    Check(early.Asked == 0 && early.Jobs.Count == 0 && service.Requests.Count == 0, "No round asks before the cell day's first wait ended.");

    engine.Ahead = WeatherRetryRows.Waits[0] + TimeSpan.FromSeconds(5);
    var round = engine.Round();
    Equal(round.Asked, 2, "The round asks for both photos.");
    Equal(round.Jobs.Count, 1, "One job looks them up.");
    Equal(engine.JobState(round.Jobs[0]), "completed", "The job ends.");
    Equal(library.Scalar<string>("SELECT name FROM jobs WHERE id = $id;", ("$id", round.Jobs[0])), "Retrying weather lookups for 2 photos", "The job says what it does.");
    Equal(library.Scalar<string>("SELECT json_extract(job_params, '$.work.reasons[0].topic') FROM jobs WHERE id = $id;", ("$id", round.Jobs[0])), WeatherRetry.Derivation, "Its reason is the weather retry.");
    Check(service.Requests.Count >= 1, "The job sends a request for their cell day.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE state = 'hour';"), 2L, "Both photos have their weather.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM weather_cell_day_retries WHERE date = '2019-10-14';"), 0L, "The cell day the service answered leaves the retries.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), 0L, "No photo waits any more.");

    var sent = service.Requests.Count;
    var after = engine.Round();
    Check(after.Asked == 0 && after.Jobs.Count == 0 && service.Requests.Count == sent, "A round with nothing due makes no job and sends nothing.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE json_extract(job_params, '$.derivations.derivations[0]') = 'weather';"), 1L, "The rounds made one job in all.");
  }

  /// <summary>
  /// The tries of one cell day: no job asks for it before it is due, and a failure of a try sent before an earlier
  /// failure was known moves nothing; each try when due waits longer (5 minutes, 30 minutes, 2 hours, 12 hours, then a
  /// day), and the photos that wait follow it. A refused request or an answer without weather waits a month. An answer
  /// ends the retries, and a photo that still waits is due at once and takes the weather from the cache.
  /// </summary>
  private static void FailedTriesOfACellDayWaitLongerEachTime()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var a = library.AddItem("2019-10-03T16:26:56", lat: 59.8767, lon: 10.6134);
    var b = library.AddItem("2019-10-03T16:27:10", lat: 59.8765, lon: 10.6136);
    FetchWeatherStageExecutor OfflineAt(DateTimeOffset at) => new(library.Weather, Offline(time), utcNow: () => at);
    var cell = WeatherCell.Of(new GeoPoint(59.8767, 10.6134));
    (string Key, object? Value)[] Key() => [("$lat", cell.LatitudeSteps), ("$lon", cell.LongitudeSteps)];
    long Tries() => library.Scalar<long>("SELECT tries FROM weather_cell_day_retries WHERE latitude_steps = $lat AND longitude_steps = $lon AND date = '2019-10-03';", Key());
    string? Due() => library.Scalar<string?>("SELECT due_at FROM weather_cell_day_retries WHERE latitude_steps = $lat AND longitude_steps = $lon AND date = '2019-10-03';", Key());
    string? WaitOf(string id) => library.Scalar<string?>("SELECT due_at FROM item_weather_waits WHERE minnex_item_id = $id;", ("$id", id));
    string Text(DateTimeOffset moment) => WeatherRetryRows.Text(moment);

    library.RunOnItems(OfflineAt(Start), new[] { a });
    Equal(Tries(), 1L, "The first failed try.");
    Equal(Due(), Text(Start + TimeSpan.FromMinutes(5)), "It waits 5 minutes.");
    Equal(WaitOf(a), Due(), "The photo waits as long as its cell day.");

    // Another job a minute later, before the cell day is due, does not ask for it: its photo says at once that the
    // service was not reached, and waits as long.
    var early = Start + TimeSpan.FromMinutes(1);
    var failing = new WeatherTests.FakeService(time, _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(failing), time.Pacing), utcNow: () => early), new[] { b });
    Equal(failing.Requests.Count, 0, "Nothing is sent for a cell day that waits.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", b)), "unreachable", "The photo says the service was not reached.");
    Equal(Tries(), 1L, "The cell day counts no other try.");
    Equal(Due(), Text(Start + TimeSpan.FromMinutes(5)), "Its due time stays.");
    Equal(WaitOf(b), Due(), "The photo that joined waits as long.");

    // A job that sent its try before the failure was known fails inside the wait: that moves nothing.
    Write(library, command => WeatherRetryRows.StoreMiss(command, cell, new DateOnly(2019, 10, 3), "status", 500, early, cached: false));
    Equal($"{Tries()} {Due()}", $"1 {Text(Start + TimeSpan.FromMinutes(5))}", "A failure inside the wait changes neither the tries nor the due time.");
    Equal(library.Scalar<string>("SELECT failure FROM weather_cell_day_retries WHERE latitude_steps = $lat AND longitude_steps = $lon AND date = '2019-10-03';", Key()), "unreachable", "It keeps the failure that started the wait.");
    Equal(WaitOf(a), Due(), "The photos keep their wait.");

    var at = Start + TimeSpan.FromMinutes(5);
    foreach (var (tries, wait) in new (long, TimeSpan)[] { (2, TimeSpan.FromMinutes(30)), (3, TimeSpan.FromHours(2)), (4, TimeSpan.FromHours(12)), (5, TimeSpan.FromDays(1)), (6, TimeSpan.FromDays(1)) })
    {
      library.RunOnItems(OfflineAt(at), new[] { a });
      Equal(Tries(), tries, "A try when due is one more in a row.");
      Equal(Due(), Text(at + wait), $"Try {tries} waits {wait}.");
      Equal(WaitOf(b), Due(), "A photo outside the try follows its cell day.");
      at += wait;
    }

    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      Equal(WeatherRetry.Due(connection, at - TimeSpan.FromSeconds(1), 10).Count, 0, "No round asks before the cell day is due.");
      Check(WeatherRetry.Due(connection, at, 10).ToHashSet().SetEquals(new[] { a, b }), "Once it is due a round asks for both photos.");
      Equal(WeatherRetry.Due(connection, at, 1).Count, 1, "A round asks for at most its share of photos.");
    }

    // The service refuses the request, or answers without weather: waiting does not change that, so it waits a month.
    var refused = library.AddItem("2015-03-14T14:08:11", lat: 59.9002, lon: 10.8444);
    var refusing = new WeatherTests.FakeService(time, _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(refusing), time.Pacing), utcNow: () => at), new[] { refused });
    var empty = library.AddItem("2016-07-18T14:58:12", lat: 43.4840, lon: -1.5632);
    var answering = new WeatherTests.FakeService(time, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"latitude\":43.5,\"longitude\":-1.55,\"timezone\":\"Europe/Paris\"}", Encoding.UTF8, "application/json") });
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(answering), time.Pacing), utcNow: () => at), new[] { empty });
    Equal(library.Scalar<string>("SELECT failure FROM weather_cell_day_retries WHERE date = '2015-03-14';"), "bad_request", "The refused request is kept as such.");
    Equal(library.Scalar<string>("SELECT failure FROM weather_cell_day_retries WHERE date = '2016-07-18';"), "no_data", "The answer without weather is kept as such.");
    Equal(WaitOf(refused), Text(at + WeatherRetryRows.AnsweredWait), "A refused request waits a month.");
    Equal(WaitOf(empty), Text(at + WeatherRetryRows.AnsweredWait), "An answer without weather waits a month.");

    // A captive portal answers in the service's place: the service was not reached, which waiting changes.
    var portalled = library.AddItem("2017-05-20T11:42:31", lat: 48.8566, lon: 2.3522);
    var portal = new WeatherTests.FakeService(time, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Sign in to the guest network</html>", Encoding.UTF8, "text/html") });
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(portal), time.Pacing), utcNow: () => at), new[] { portalled });
    Equal(library.Scalar<string>("SELECT failure FROM weather_cell_day_retries WHERE date = '2017-05-20';"), "unreachable", "A page in the service's place did not reach the service.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", portalled)), "unreachable", "The photo says the service was not reached.");
    Equal(WaitOf(portalled), Text(at + WeatherRetryRows.Waits[0]), "It waits as a first failed try, not a month.");
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var due = WeatherRetry.Due(connection, at + TimeSpan.FromDays(29), 10);
      Check(!due.Contains(refused) && !due.Contains(empty), "Rounds before the month is over do not ask for them.");
    }

    // An hour before the cell day is due, another job looks up a photo of the same cell a week earlier: the days its
    // request asks for along with it take in the waiting cell day, and the service answers. The cell day leaves the
    // retries, and the photos that wait for it are due at once.
    var answeredAt = at - TimeSpan.FromHours(1);
    var service = new WeatherTests.FakeService(time, WeatherTests.Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    var weekEarlier = library.AddItem("2019-09-25T12:03:41", lat: 59.8767, lon: 10.6134);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, utcNow: () => answeredAt), new[] { weekEarlier });
    Equal(service.Requests.Count, 1, "One request is sent, for the week earlier.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", weekEarlier)), "hour", "The photo looked up has its weather.");
    Equal(Due(), null, "The cell day the service answered along leaves the retries.");
    Equal($"{WaitOf(a)} {WaitOf(b)}", $"{Text(answeredAt)} {Text(answeredAt)}", "The photos that wait for the cell day are due at once.");
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, utcNow: () => answeredAt), new[] { a, b });
    Equal(service.Requests.Count, 1, "Their job takes the weather from the cache, without a request.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather WHERE minnex_item_id IN ($a, $b) AND state = 'hour';", ("$a", a), ("$b", b)), 2L, "They have their weather.");
    Equal($"{WaitOf(a)}|{WaitOf(b)}", "|", "They no longer wait.");
  }

  /// <summary>
  /// A round asks only while weather is on and the service is not resting, only for photos the library shows, and not
  /// while the request of an earlier round waits for its job or its job has not ended.
  /// </summary>
  private static async Task RoundsAskOnlyWhenTheyMayAsync()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    var photo = library.AddItem("2019-10-23T09:05:51", lat: 59.9149, lon: 10.7511);
    var deleted = library.AddItem("2019-10-23T09:05:53", lat: 59.9148, lon: 10.7511);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, Offline(time)), new[] { photo, deleted });
    library.Execute("UPDATE minnex_items SET state = 'deleted', deleted_at = '2026-10-04T12:00:00.000Z' WHERE id = $id;", ("$id", deleted));
    var service = new WeatherTests.FakeService(time, WeatherTests.Answer());
    using var engine = new RetryEngine(library, new WeatherClient(new HttpClient(service), time.Pacing)) { Ahead = TimeSpan.FromHours(1) };

    library.SetSetting(IntentSettings.Weather, false);
    Equal(engine.Retry.Round(), 0, "No round asks while weather is off.");
    library.SetSetting(IntentSettings.Weather, true);

    var limited = new WeatherTests.FakeService(time, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    var resting = new WeatherClient(new HttpClient(limited), time.Pacing);
    await resting.FetchAsync(new WeatherRun(WeatherCell.Of(new GeoPoint(59.9149, 10.7511)), WeatherApi.Archive, "ecmwf_ifs", new DateOnly(2019, 10, 23), new DateOnly(2019, 10, 23)), CancellationToken.None);
    Check(resting.Resting, "The service asked for a rest.");
    using (var whileResting = new WeatherRetry(library.Path, resting, engine.Requests, () => DateTimeOffset.UtcNow + TimeSpan.FromHours(1)))
    {
      Equal(whileResting.Round(), 0, "No round asks while the service rests.");
    }

    Equal(engine.Retry.Round(), 1, "A round asks for the photo the library shows, not the one in recently deleted.");
    Equal(engine.Retry.Round(), 0, "No round asks while the request of the last one waits for its job.");
    var jobs = engine.Dispatch();
    Equal(jobs.Count, 1, "The request becomes one job.");
    Equal(engine.Retry.Round(), 0, "No round asks while that job has not ended.");
    engine.RunJobs();
    Equal(engine.JobState(jobs[0]), "completed", "The job ends.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", photo)), "hour", "The photo has its weather.");
    var after = engine.Round();
    Check(after.Asked == 0 && after.Jobs.Count == 0, "Then nothing the library shows is due, and no round makes a job.");
  }

  /// <summary>A round reads the due index from its start and finds each photo by its key: no table is read whole.</summary>
  private static void ARoundReadsTheDueIndex()
  {
    using var library = new StoryTestLibrary();
    var plan = Plan(library.Path);
    Check(plan.Any(line => line.Contains("idx_item_weather_waits_due", StringComparison.Ordinal)), $"The round reads the due index: {string.Join(" / ", plan)}");
    Check(plan.All(line => !line.StartsWith("SCAN", StringComparison.Ordinal) || line.Contains("USING", StringComparison.Ordinal)), $"No table is read whole: {string.Join(" / ", plan)}");
    Check(!plan.Any(line => line.Contains("TEMP B-TREE", StringComparison.Ordinal)), $"The order comes from the index: {string.Join(" / ", plan)}");
  }

  /// <summary>The query plan of a round's read of due photos.</summary>
  internal static IReadOnlyList<string> Plan(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + WeatherRetry.DueQuery;
    command.Parameters.AddWithValue("$now", WeatherRetryRows.Text(Start));
    command.Parameters.AddWithValue("$limit", WeatherRetry.ItemsPerRound);
    var lines = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      lines.Add(reader.GetString(3));
    }

    return lines;
  }

  /// <summary>Commits a stage pass read earlier, the way the engine writer commits it.</summary>
  private static void Commit(StoryTestLibrary library, StageBatchCommit commit) => Write(library, command => commit(command));

  /// <summary>Writes in one transaction, the way the engine writer commits.</summary>
  private static void Write(StoryTestLibrary library, Action<SqliteCommand> write)
  {
    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    write(command);
    transaction.Commit();
  }

  /// <summary>
  /// The passes of one lane over these photos, as one job's lookups: each pass runs before the pass before it is written,
  /// the most the engine's writer may lag behind a lane.
  /// </summary>
  private static void RunLane(StoryTestLibrary library, FetchWeatherStageExecutor executor, IReadOnlyList<string> photos)
  {
    var context = new StageLaneContext(library.Path, "job_lane", "subtask_lane", executor.StageId, PipelineExecutionClass.StreamingItemWorker, JsonSerializer.SerializeToElement(new { }), LaneIndex: 0, ReportIoSample: (_, _) => { });
    using var lane = executor.OpenLane(context);
    StageBatchCommit? unwritten = null;
    foreach (var batch in photos.Select((id, index) => new PipelineWorkItem($"work_{id}", index, null, null, id)).Chunk(FetchWeatherStageExecutor.LookupItemsPerBatch))
    {
      var commit = lane.ExecuteBatch(batch, CancellationToken.None);
      if (unwritten is not null)
      {
        Commit(library, unwritten);
      }

      unwritten = commit;
    }

    if (unwritten is not null)
    {
      Commit(library, unwritten);
    }
  }

  /// <summary>Applies the library schema again, as every start does.</summary>
  private static WeatherClient Offline(WeatherTests.VirtualTime time) => new(new HttpClient(new UnreachableService()), time.Pacing);

  /// <summary>A round as the timer runs it, then the engine until the job it made ended, and how long the jobs ran.</summary>
  internal sealed record RoundResult(int Asked, IReadOnlyList<string> Jobs, TimeSpan Ran);

  /// <summary>The weather retry, the engine's requests, the dispatcher and the scheduler with the weather stages, on one library.</summary>
  internal sealed class RetryEngine : IDisposable
  {
    private readonly StoryTestLibrary library;
    private readonly PipelineSchedulerService scheduler;
    private readonly IntentDerivationDispatcher dispatcher;
    private DateTimeOffset dispatcherNow = Start;

    public RetryEngine(StoryTestLibrary library, WeatherClient client)
    {
      this.library = library;
      var registry = PipelineReferenceStages.CreateProductionRegistry();
      Requests = new EngineDerivationRequests(library.Path);
      var (intent, _) = LibraryIdentityIntent.Create(library.Path, "host_test");
      var stages = StoryStages.Executors(client, library.Weather)
          .Where(stage => stage is not FetchWeatherStageExecutor)
          .Append(new FetchWeatherStageExecutor(library.Weather, client, utcNow: Now, lookups: false))
          .Append(new FetchWeatherStageExecutor(library.Weather, client, utcNow: Now));
      scheduler = new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(stages));
      dispatcher = new IntentDerivationDispatcher(library.Path, intent, new PipelineJobCreationService(library.Path, registry), registry, () => { }, utcNow: () => dispatcherNow, engineRequests: Requests);
      Retry = new WeatherRetry(library.Path, client, Requests, Now);
    }

    /// <summary>How far the clock of the retry and the weather stages is ahead of the real one, so a test lets waits end without waiting.</summary>
    public TimeSpan Ahead { get; set; }

    /// <summary>The moment the clock of the retry and the weather stages stands at; while unset it runs <see cref="Ahead"/> of the real one.</summary>
    public DateTimeOffset? At { get; set; }

    /// <summary>The clock of the retry and the weather stages.</summary>
    public DateTimeOffset Now() => At ?? DateTimeOffset.UtcNow + Ahead;

    public EngineDerivationRequests Requests { get; }

    public WeatherRetry Retry { get; }

    /// <summary>One round, then the dispatcher and the scheduler until the job it made ended.</summary>
    public RoundResult Round()
    {
      var asked = Retry.Round();
      var jobs = Dispatch();
      var watch = System.Diagnostics.Stopwatch.StartNew();
      RunJobs();
      return new RoundResult(asked, jobs, watch.Elapsed);
    }

    /// <summary>The dispatcher's passes once the requests gathered: the jobs they made.</summary>
    public IReadOnlyList<string> Dispatch()
    {
      var jobs = new List<string>(dispatcher.RunPass().JobIds);
      dispatcherNow += TimeSpan.FromSeconds(1);
      jobs.AddRange(dispatcher.RunPass().JobIds);
      return jobs;
    }

    /// <summary>The scheduler until every job ended, and the dispatcher's pass that ends their requests.</summary>
    public void RunJobs()
    {
      scheduler.Tick();
      dispatcher.RunPass();
    }

    public string JobState(string jobId) => library.Scalar<string>("SELECT state FROM jobs WHERE id = $id;", ("$id", jobId));

    public void Dispose()
    {
      Retry.Dispose();
      dispatcher.StopAsync().GetAwaiter().GetResult();
      scheduler.StopAsync().GetAwaiter().GetResult();
    }
  }

  /// <summary>Story facts whose loading can be held up, so a test changes the library between a stage's read and its commit.</summary>
  private sealed class HeldFacts : IStoryItemFacts
  {
    private readonly TestStoryFacts facts = new();
    private readonly ManualResetEventSlim open = new(initialState: true);
    private readonly ManualResetEventSlim entered = new();

    public void Hold()
    {
      entered.Reset();
      open.Reset();
    }

    public void Release() => open.Set();

    public bool WaitEntered() => entered.Wait(TimeSpan.FromSeconds(30));

    public void Load(SqliteConnection connection, IReadOnlyList<StoryItem> items, StoryItemFacts?[] known, CancellationToken cancellationToken)
    {
      entered.Set();
      open.Wait(TimeSpan.FromSeconds(30));
      facts.Load(connection, items, known, cancellationToken);
    }

    public TripPlace? Place(SqliteConnection connection, string placeId) => facts.Place(connection, placeId);
  }

  private sealed class UnreachableService : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new HttpRequestException("No route to host.");
  }

  /// <summary>A network that is down until it is up again, when the service answers every request. Counts the requests.</summary>
  private sealed class Network : HttpMessageHandler
  {
    private readonly Func<HttpRequestMessage, HttpResponseMessage> answer = WeatherTests.Answer();
    private int requests;

    public bool Up { get; set; }

    public int Requests => Volatile.Read(ref requests);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref requests);
      return Up ? Task.FromResult(answer(request)) : throw new HttpRequestException("No route to host.");
    }
  }

  /// <summary>A service that answers every request with a status after a while; counts the requests.</summary>
  private sealed class SlowService(TimeSpan after, HttpStatusCode status) : HttpMessageHandler
  {
    private int requests;

    public int Requests => Volatile.Read(ref requests);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref requests);
      await Task.Delay(after, cancellationToken);
      return new HttpResponseMessage(status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
    }
  }

  /// <summary>A network that never answers: a request waits until the client gives up on it. Counts the requests.</summary>
  private sealed class HangingNetwork : HttpMessageHandler
  {
    private int requests;

    public int Requests => Volatile.Read(ref requests);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref requests);
      await Task.Delay(Timeout.Infinite, cancellationToken);
      throw new HttpRequestException("No answer.");
    }
  }

  /// <summary>
  /// The weather the service gave is kept apart from the library: library B, with the photos of the regression corpus
  /// that library A looked up, sends nothing and gets the same readings. Without the store's file a library still
  /// works and looks the cell days up again.
  /// </summary>
  private static void ANewLibraryReadsTheWeatherAnotherLibraryLookedUp()
  {
    var corpus = File.ReadAllLines(Path.Combine(FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory), "testdata", "regression", "trips-and-pets.csv"))
        .Skip(1)
        .Select(line => line.Split(','))
        .Take(12)
        .Select(row => (Time: row[1][..10].Replace(":", "-", StringComparison.Ordinal) + "T" + row[1][11..], Lat: Parse(row[3]) * (row[4] == "S" ? -1 : 1), Lon: Parse(row[5]) * (row[6] == "W" ? -1 : 1)))
        .ToArray();
    var time = new WeatherTests.VirtualTime();
    var today = new DateTimeOffset(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    using var a = new StoryTestLibrary();
    using var b = new StoryTestLibrary();
    string[] Import(StoryTestLibrary library)
    {
      library.SetSetting(IntentSettings.Weather, true);
      return corpus.Select(photo => library.AddItem(photo.Time, lat: photo.Lat, lon: photo.Lon)).ToArray();
    }

    string[] Readings(StoryTestLibrary library, string[] photos) =>
        photos.Select(id => library.Scalar<string>("SELECT state || ' ' || COALESCE(temperature, '') || ' ' || COALESCE(sky, '') FROM item_weather WHERE minnex_item_id = $id;", ("$id", id))).ToArray();

    var inA = Import(a);
    var service = new WeatherTests.FakeService(time, WeatherTests.Answer());
    a.RunOnItems(new FetchWeatherStageExecutor(a.Weather, new WeatherClient(new HttpClient(service), time.Pacing), utcNow: () => today), inA);
    Check(service.Requests.Count > 0 && Readings(a, inA).All(reading => reading.StartsWith("hour ", StringComparison.Ordinal)), "Library A looks the weather up.");
    Check(a.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'weather_cell_days';") == 0,
        "The cell days are not in the library database.");

    var inB = Import(b);
    var sentByA = service.Requests.Count;
    b.RunOnItems(new FetchWeatherStageExecutor(a.Weather, new WeatherClient(new HttpClient(service), time.Pacing), utcNow: () => today), inB);
    Equal(service.Requests.Count, sentByA, "Library B sends nothing for the cell days library A looked up.");
    Check(Readings(b, inB).SequenceEqual(Readings(a, inA)), "Library B gets the same readings.");

    File.Delete(a.Weather.Path);
    using var c = new StoryTestLibrary();
    var inC = Import(c);
    c.RunOnItems(new FetchWeatherStageExecutor(a.Weather, new WeatherClient(new HttpClient(service), time.Pacing), utcNow: () => today), inC);
    Check(service.Requests.Count > sentByA && Readings(c, inC).SequenceEqual(Readings(a, inA)), "Without the store's file the cell days are looked up again, with the same readings.");
  }

  private static double Parse(string value) => double.Parse(value, CultureInfo.InvariantCulture);

}
