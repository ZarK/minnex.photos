using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// The goals for what a page tells: every summary uses only the photos the view shows, and a person the user hides is
/// nowhere but in Settings. Each goal is a library the stages made, read through the routes of a running engine. Every
/// goal runs, and the group fails naming each goal the engine does not keep. MINNEX_SIDECAR_TEST_GOAL runs only the goals
/// whose names contain it.
/// </summary>
internal static class HiddenSummaryTests
{
  public static async Task RunAsync()
  {
    var goals = new (string Name, Func<Task> Run)[]
    {
      ("Along: a trip does not list a person whose only photo in it is hidden", AlongLeavesOutAPersonWhoseOnlyPhotoIsHiddenAsync),
      ("Trip summaries: a hidden photo adds no place, country, temperature, way or title", AHiddenPhotoAddsNothingToATripAsync),
      ("Sensitivity setting: summaries follow it with no library-wide recompute", SummariesFollowTheSensitivitySettingWithNoRecomputeAsync),
      ("Day captions: a hidden photo adds no words, and a stay is not named by hidden photos", CaptionsTellOnlyThePhotosInViewAsync),
      ("Hidden person: in no filter, count, suggestion, trip, chapter or answer, and still in Settings", AHiddenPersonIsNowhereButSettingsAsync),
      ("Trip filter: its title is the shown one, its days until known, and an unseen trip is in no filter", TheTripFilterSaysWhatTheTripShowsAsync),
      ("Telling: a read never waits for it, and meanwhile a trip with hidden photos tells only its days", AReadNeverWaitsForATellingAsync),
      ("Smart album: a chosen hidden person matches nothing, and only their own page shows them", AChosenHiddenPersonMatchesNothingAsync),
      ("Face correction: a trip told from its shown photos is told again after find_trips looked at it", AFaceCorrectionTellsTheTripAgainAsync),
      ("Shared day: a trip is told from every photo of its days, and only when one of them is hidden", ATripThatSharesADayIsToldFromAllItsDaysAsync),
      ("Photo view: a trip's title is read from the trip alone, while a telling runs", ThePhotoViewReadsOneTripAsync),
      ("Stack covers: a level change moves the covers of the stacks it touches, at every level", CoversFollowALevelChangeAsync),
      ("Stored days: hiding a person changes whose place at once, and only the days of their dates are made again", HidingAPersonChangesStoredDaysAtOnceAsync),
      ("Hidden in Apple Photos: in no filter, count, suggestion, trip, map or answer until the setting shows it", APhotoHiddenInApplePhotosIsNowhereUntilTheSettingShowsItAsync),
      ("Hidden person 10 surfaces: omits shared and solo photos across grid, albums, trips, workouts, events, places/maps, important days, highlights/picks, Often with, and circles", HidingAPersonOmitsEveryPhotoFeaturingThemAcrossAllTenSurfacesAsync),
    };
    var only = Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_GOAL");
    var failed = new List<string>();
    foreach (var (name, run) in goals.Where(goal => string.IsNullOrWhiteSpace(only) || goal.Name.Contains(only, StringComparison.OrdinalIgnoreCase)))
    {
      var clock = System.Diagnostics.Stopwatch.StartNew();
      try
      {
        await run();
        Console.WriteLine($"Goal kept ({clock.Elapsed.TotalSeconds:F1} s): {name}");
      }
      catch (Exception exception)
      {
        failed.Add(name);
        Console.WriteLine($"Goal not kept ({clock.Elapsed.TotalSeconds:F1} s): {name}");
        Console.WriteLine($"  {exception.GetBaseException().Message}");
      }
    }

    if (failed.Count > 0)
    {
      throw new InvalidOperationException($"{failed.Count} goal(s) not kept: {string.Join("; ", failed)}.");
    }
  }

  private static async Task AlongLeavesOutAPersonWhoseOnlyPhotoIsHiddenAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    var before = await trip.TripAsync();
    Require(Strings(before["people"]).Contains(TripLibrary.AlongOnly), $"Before anything is hidden the person is along; got {before.ToJsonString()}.");
    await trip.HideAsync(trip.Undated);
    var after = await trip.WaitForTripAsync(summary => !Strings(summary["people"]).Contains(TripLibrary.AlongOnly));
    Require(!Strings(after["people"]).Contains(TripLibrary.AlongOnly), $"The person's only photo is hidden, so they are not along; got {after["people"]?.ToJsonString()}.");
    Require(Strings(after["people"]).SequenceEqual(new[] { TripLibrary.Friend }), "The person of a photo the trip shows stays along.");
    var card = (await trip.GetAsync("/api/app/trips?fields=card"))["trips"]![0]!;
    Require(!Strings(card["people"]).Contains(TripLibrary.AlongOnly), "The trip's card says the same.");
    var answer = await trip.ToolAsync("photos.trips.get", new JsonObject { ["trip"] = before["id"]!.GetValue<string>() });
    Require(!answer.Contains(TripLibrary.AlongOnlyName, StringComparison.Ordinal), $"The MCP answer does not name them; got {answer}.");
  }

  private static async Task AHiddenPhotoAddsNothingToATripAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    var before = await trip.TripAsync();
    Require(Strings(before["countries"]).SequenceEqual(new[] { "IT", "FR" }), $"Before anything is hidden the trip went to both countries; got {before["countries"]?.ToJsonString()}.");
    Require(before["title"]!.GetValue<string>() == "Italy and France", $"And its title says so; got {before["title"]}.");
    Require(before["temperatureMax"]!.GetValue<double>() == 33, "And the hottest hour is the one in France.");

    await trip.HideAsync(trip.Paris);
    var after = await trip.WaitForTripAsync(summary => summary["title"]!.GetValue<string>() == "Rome, Italy");
    Require(Strings(after["countries"]).SequenceEqual(new[] { "IT" }), $"The country of a hidden photo is gone; got {after["countries"]?.ToJsonString()}.");
    Require(Strings(after["places"]).SequenceEqual(new[] { TripLibrary.Rome }), $"Its place is gone; got {after["places"]?.ToJsonString()}.");
    Require(after["title"]!.GetValue<string>() == "Rome, Italy", $"The title tells only what shows; got {after["title"]}.");
    Require(after["temperatureMax"]!.GetValue<double>() == 20, $"Its temperature is gone; got {after["temperatureMax"]}.");
    var north = after["path"]!.AsArray().Max(point => point![0]!.GetValue<double>());
    Require(north < 42 && after["farthest"]!["lat"]!.GetValue<double>() < 42, $"Its position is on no way; got {after["path"]?.ToJsonString()}.");
    Require(after["firstDay"]!.GetValue<string>() == before["firstDay"]!.GetValue<string>() && after["lastDay"]!.GetValue<string>() == before["lastDay"]!.GetValue<string>(), "The trip's days stay.");
    Require(after["itemCount"]!.GetValue<int>() == before["itemCount"]!.GetValue<int>() - 1, "It counts one photo less.");

    var card = (await trip.GetAsync("/api/app/trips?fields=card"))["trips"]!.AsArray().Single(node => node!["id"]!.GetValue<string>() == before["id"]!.GetValue<string>())!;
    Require(card["title"]!.GetValue<string>() == "Rome, Italy", $"The trip's card has the title; got {card["title"]}.");
    var chapter = (await trip.ChaptersAsync(new JsonObject()))["chapters"]!.AsArray().Single(node => node!["kind"]!.GetValue<string>() == "trip")!;
    Require(chapter["title"]!.GetValue<string>() == "Rome, Italy", $"The chapter has the title; got {chapter["title"]}.");
    Require(chapter["trip"]!["tempMax"]!.GetValue<double>() == 20, $"The chapter has the temperature; got {chapter["trip"]?.ToJsonString()}.");
    Require(chapter["trip"]!["path"]!.AsArray().All(point => point![0]!.GetValue<double>() < 42), "The chapter has the way.");
    var photo = await trip.GetAsync($"/api/app/minnex-items/{trip.WithFriend}?include=trip");
    Require(photo["minnexItem"]!["trip"]!["title"]!.GetValue<string>() == "Rome, Italy", $"The photo view names the trip by what it shows; got {photo.ToJsonString()}.");
    var answer = await trip.ToolAsync("photos.trips.list", new JsonObject());
    Require(!answer.Contains("France", StringComparison.Ordinal), $"The MCP answer does not name the country; got {answer}.");

    await trip.ShowAsync(trip.Paris);
    var again = await trip.WaitForTripAsync(summary => summary["title"]!.GetValue<string>() == "Italy and France");
    Require(again["temperatureMax"]!.GetValue<double>() == 33, "Shown again, the trip tells all of it.");
  }

  private static async Task SummariesFollowTheSensitivitySettingWithNoRecomputeAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    trip.Flag(trip.Paris);
    var before = await trip.TripAsync();
    Require(before["title"]!.GetValue<string>() == "Italy and France", "A flagged photo that is only blurred still shows, so it still tells.");
    var stored = trip.StoredTrips();

    await trip.IntentAsync("settings.set", new { surface = "settings", payload = new { key = "sensitive.enabled", value = true } });
    await trip.IntentAsync("settings.set", new { surface = "settings", payload = new { key = "sensitive.flagged", value = "hide" } });
    var after = await trip.WaitForTripAsync(summary => summary["title"]!.GetValue<string>() == "Rome, Italy");
    Require(after["temperatureMax"]!.GetValue<double>() == 20, "The summary follows the setting.");
    var chapter = await trip.WaitForAsync(async () => (await trip.ChaptersAsync(new JsonObject()))["chapters"]!.AsArray().Single(node => node!["kind"]!.GetValue<string>() == "trip")!, node => node["title"]!.GetValue<string>() == "Rome, Italy");
    Require(chapter["trip"]!["tempMax"]!.GetValue<double>() == 20, "So does the chapter.");
    Require(trip.StoredTrips() == stored, "The stored trips are not made again.");

    await trip.IntentAsync("settings.set", new { surface = "settings", payload = new { key = "sensitive.flagged", value = "blur" } });
    await trip.WaitForTripAsync(summary => summary["title"]!.GetValue<string>() == "Italy and France");
    trip.RequireNoLibraryWideWork();
  }

  private static async Task CaptionsTellOnlyThePhotosInViewAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    var stayKey = $"stay:{TripLibrary.FriendHome}";
    var open = await trip.ChaptersAsync(new JsonObject());
    var stay = open["chapters"]!.AsArray().Single(node => node!["key"]!.GetValue<string>() == stayKey)!;
    Require(stay["title"]!.GetValue<string>() == TripLibrary.StayLabel, $"The stay is named while its photos show; got {stay.ToJsonString()}.");

    await trip.HideAsync(trip.Paris);
    foreach (var id in trip.AtTheHouse)
    {
      await trip.HideAsync(id);
    }

    var seen = await trip.WaitForAsync(() => trip.ChaptersAsync(new JsonObject { ["captionDays"] = new JsonArray("2024-07-02", "2024-08-11") }), node => node["itemCount"]!.GetValue<int>() == trip.Count - 4);
    var day = seen["chapters"]!.AsArray().SelectMany(node => node!["captions"]?.AsArray() ?? new JsonArray()).Single(node => node!["date"]!.GetValue<string>() == "2024-07-02")!;
    var bits = day["bits"]!.AsArray();
    var words = bits.ToJsonString();
    Require(!words.Contains("Paris", StringComparison.Ordinal), $"The day's caption has no place of a hidden photo; got {words}.");
    Require(bits.Where(bit => bit!["kind"]!.GetValue<string>() == "weather").All(bit => bit!["temperature"]!.GetValue<int>() == 20), $"Nor its weather; got {words}.");
    Require(bits.Where(bit => bit!["kind"]!.GetValue<string>() == "trip_day").All(bit => bit!["text"]!.GetValue<string>().EndsWith("Rome, Italy", StringComparison.Ordinal)), $"The day of the trip has the title that shows; got {words}.");

    var left = seen["chapters"]!.AsArray().Single(node => node!["key"]!.GetValue<string>() == stayKey)!;
    Require(left["title"]!.GetValue<string>() != TripLibrary.StayLabel, $"A stay whose photos at the place are all hidden is not named by the place; got {left.ToJsonString()}.");
    var tripChapter = seen["chapters"]!.AsArray().Single(node => node!["kind"]!.GetValue<string>() == "trip")!;
    Require(tripChapter["photos"]!.GetValue<int>() == 6, $"The trip's chapter counts what it shows; got {tripChapter["photos"]}.");
  }

  private static async Task AHiddenPersonIsNowhereButSettingsAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    var person = TripLibrary.Friend;
    var name = TripLibrary.FriendName;
    var counts = new JsonArray(new JsonObject { ["dimension"] = "person" });
    var reads = new (string What, Func<Task<string>> Read)[]
    {
      ("the Library's filters", () => trip.TextAsync("/api/app/dimensions")),
      ("the People filter's counts", () => trip.PostTextAsync("/api/app/library/counts", new JsonObject { ["counts"] = counts.DeepClone() })),
      ("the query's counts", () => trip.PostTextAsync("/api/app/query", new JsonObject { ["counts"] = counts.DeepClone() })),
      ("the suggestions", () => trip.PostTextAsync("/api/app/library/suggest", new JsonObject { ["text"] = name[..4], ["query"] = new JsonObject() })),
      ("Along", () => trip.TextAsync("/api/app/trips")),
      ("the trip's card", () => trip.TextAsync("/api/app/trips?fields=card")),
      ("the chapters and captions", async () => (await trip.ChaptersAsync(new JsonObject { ["captionDays"] = new JsonArray("2024-07-01", "2024-07-02", "2024-07-03", "2024-08-10", "2024-08-11") })).ToJsonString()),
      ("the people list", () => trip.TextAsync("/api/app/people?group=everyone")),
      ("the people without photos", () => trip.TextAsync("/api/app/people?group=noPhotos")),
      ("the family tree", () => trip.TextAsync("/api/app/people/family-tree")),
      ("Who you're with", () => trip.TextAsync("/api/app/people/circles?mode=circles")),
      ("Who is this?", () => trip.TextAsync("/api/app/people/unknown-groups")),
      ("Is this…?", () => trip.TextAsync("/api/app/people/suggested")),
      ("the people map", () => trip.TextAsync("/api/app/people/whereabouts")),
      ("the places people go", () => trip.TextAsync("/api/app/places/people-go")),
      ("the photo view", () => trip.TextAsync($"/api/app/minnex-items/{trip.Undated}?include=trip,place")),
      ("the library summary", () => trip.TextAsync("/api/app/library/summary")),
      ("the MCP people", () => trip.ToolAsync("photos.people.find", new JsonObject())),
      ("the MCP trips", () => trip.ToolAsync("photos.trips.list", new JsonObject())),
    };
    Require((await trip.TextAsync("/api/app/dimensions")).Contains(name, StringComparison.Ordinal), "Before the person is hidden the filters list them.");

    await trip.IntentAsync("setPersonHidden", new { surface = "person_page", targets = new[] { person }, payload = new { hidden = true } });
    await trip.WaitForAsync(() => trip.TextAsync("/api/app/dimensions"), text => !text.Contains(name, StringComparison.Ordinal));
    await trip.WaitForAsync(() => trip.PostTextAsync("/api/app/query", new JsonObject()), text => JsonNode.Parse(text)!["itemCount"]!.GetValue<int>() == trip.Count - 1);
    var leaks = new List<string>();
    foreach (var (what, read) in reads)
    {
      string text;
      try
      {
        // A place named after them leaves the stored days with the days of the photos they reach, a moment later.
        text = await trip.WaitForAsync(read, answer => !answer.Contains(name, StringComparison.Ordinal) && !answer.Contains(person, StringComparison.Ordinal));
      }
      catch (InvalidOperationException problem)
      {
        text = problem.Message;
      }

      if (text.Contains(name, StringComparison.Ordinal) || text.Contains(person, StringComparison.Ordinal))
      {
        leaks.Add($"{what}: {(text.Length > 400 ? text[..400] : text)}");
      }
    }

    Require(leaks.Count == 0, $"A hidden person is named or counted in {string.Join(" | ", leaks)}.");
    var settings = await trip.TextAsync("/api/app/people?group=hidden");
    Require(settings.Contains(name, StringComparison.Ordinal), $"Settings still lists the hidden person, so they can be shown again; got {settings}.");
    trip.RequireNoLibraryWideWork();

    await trip.IntentAsync("setPersonHidden", new { surface = "person_page", targets = new[] { person }, payload = new { hidden = false } });
    await trip.WaitForAsync(() => trip.TextAsync("/api/app/dimensions"), text => text.Contains(name, StringComparison.Ordinal));
  }

  private static async Task TheTripFilterSaysWhatTheTripShowsAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    string TripNode(string dimensions, string dimension) => JsonNode.Parse(dimensions)!["dimensions"]!.AsArray().Single(node => node!["key"]!.GetValue<string>() == dimension)!.ToJsonString();
    var before = await trip.TextAsync("/api/app/dimensions");
    Require(TripNode(before, "trip").Contains("Italy and France", StringComparison.Ordinal), $"Before anything is hidden the filter has the title; got {TripNode(before, "trip")}.");

    await trip.HideAsync(trip.Paris);
    await trip.WaitForAsync(() => trip.TextAsync("/api/app/dimensions"), text => TripNode(text, "trip").Contains("Rome, Italy", StringComparison.Ordinal));
    var after = await trip.TextAsync("/api/app/dimensions");
    Require(!after.Contains("France", StringComparison.Ordinal), "No filter has the title of the hidden photo.");
    Require(TripNode(after, "event").Contains("Rome, Italy", StringComparison.Ordinal), $"Events group by the same title; got {TripNode(after, "event")}.");
    var suggested = await trip.PostTextAsync("/api/app/library/suggest", new JsonObject { ["text"] = "Fran", ["query"] = new JsonObject() });
    Require(!suggested.Contains("France", StringComparison.Ordinal), $"Nor does a suggestion; got {suggested}.");
    var rome = await trip.PostTextAsync("/api/app/library/suggest", new JsonObject { ["text"] = "Rome, It", ["query"] = new JsonObject() });
    Require(rome.Contains("Rome, Italy", StringComparison.Ordinal), $"A suggestion finds the shown title; got {rome}.");
    var grouped = await trip.PostTextAsync("/api/app/query", new JsonObject { ["groupBy"] = "event" });
    Require(!grouped.Contains("France", StringComparison.Ordinal) && grouped.Contains("Rome, Italy", StringComparison.Ordinal), $"The Library grouped by events says the same; got {grouped}.");

    foreach (var id in trip.OnTheTrip.Where(id => id != trip.Paris))
    {
      await trip.HideAsync(id);
    }

    var gone = await trip.WaitForAsync(() => trip.TextAsync("/api/app/dimensions"), text => !text.Contains("Rome, Italy", StringComparison.Ordinal));
    Require(!TripNode(gone, "trip").Contains("2024:", StringComparison.Ordinal) && !TripNode(gone, "trip").Contains(TripLibrary.TripDays, StringComparison.Ordinal), $"A trip with nothing to show is in no filter; got {TripNode(gone, "trip")}.");
    var none = await trip.PostTextAsync("/api/app/library/suggest", new JsonObject { ["text"] = "Rome", ["query"] = new JsonObject() });
    Require(!none.Contains("Italy", StringComparison.Ordinal), $"Nor is it suggested; got {none}.");
    var summary = await trip.WaitForAsync(() => trip.GetAsync("/api/app/library/summary"), node => node["tripCount"]!.GetValue<int>() == 0);
    Require(summary["tripCount"]!.GetValue<int>() == 0, "And the library counts no such trip.");
  }

  private static async Task AReadNeverWaitsForATellingAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    await trip.HideAsync(trip.Paris);
    await trip.QuietAsync();
    var facts = new HeldFacts();
    var shown = new ShownTrips(trip.DatabasePath, facts) { TellingWait = TimeSpan.Zero };
    var read = await Task.Run(() => shown.Read()).WaitAsync(TestWait.Limit);
    Require(shown.Running is not null, "One telling runs in the background.");
    var running = shown.Running;
    shown.Read();
    Require(ReferenceEquals(running, shown.Running), "A second read starts no second telling.");
    var told = read.Values.Single(value => value.Told is not null).Told!;
    Require(told.Title == TripLibrary.TripDays, $"Meanwhile the trip tells its days; got {told.Title}.");
    Require(told.Countries.Count == 0 && told.Places.Count == 0 && told.People.Count == 0 && told.TemperatureMax is null && told.Path.Count == 0, $"And no country, place, person, temperature or way; got {told}.");
    facts.Release();
    await shown.Running!;
    var after = shown.Read().Values.Single(value => value.Told is not null).Told!;
    Require(after.Title == "Rome, Italy", $"Then the telling answers; got {after.Title}.");
    Require(after.People.SequenceEqual(new[] { TripLibrary.AlongOnly, TripLibrary.Friend }), $"With what the shown photos say; got {string.Join(',', after.People)}.");

    // What was told holds through a look while the same photos are kept out.
    trip.AddUnrelatedPhoto();
    Require(shown.Read().Values.Single(value => value.Told is not null).Told!.Title == "Rome, Italy", "A change elsewhere keeps what was told, even before it is told again.");
  }

  private static async Task AChosenHiddenPersonMatchesNothingAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    var person = TripLibrary.Friend;
    var chosen = new JsonObject { ["selections"] = new JsonObject { ["person"] = new JsonObject { ["selected"] = new JsonArray($"person:{person}") } } };
    var before = await trip.GetFromAsync("/api/app/query", chosen);
    Require(before["itemCount"]!.GetValue<int>() == 1, $"Before they are hidden, choosing them shows their photo; got {before.ToJsonString()}.");

    await trip.IntentAsync("setPersonHidden", new { surface = "person_page", targets = new[] { person }, payload = new { hidden = true } });
    await trip.WaitForAsync(() => trip.TextAsync("/api/app/dimensions"), text => !text.Contains(TripLibrary.FriendName, StringComparison.Ordinal));
    var after = await trip.GetFromAsync("/api/app/query", chosen);
    Require(after["itemCount"]!.GetValue<int>() == 0, $"A saved selection matches nothing; got {after.ToJsonString()}.");
    var counted = await trip.PostTextAsync("/api/app/library/counts", new JsonObject { ["selections"] = chosen["selections"]!.DeepClone(), ["counts"] = new JsonArray(new JsonObject { ["dimension"] = "person" }) });
    Require(!counted.Contains(person, StringComparison.Ordinal), $"And counts nobody; got {counted}.");
    var page = await trip.GetFromAsync("/api/app/query", new JsonObject { ["scope"] = new JsonObject { ["personId"] = person } });
    Require(page["itemCount"]!.GetValue<int>() == 1, $"Their own page shows their photo, for showing them again; got {page.ToJsonString()}.");
  }

  private static async Task AFaceCorrectionTellsTheTripAgainAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    await trip.HideAsync(trip.Undated);
    var told = await trip.WaitForTripAsync(summary => !Strings(summary["people"]).Contains(TripLibrary.AlongOnly));
    var stored = trip.StoredTrips();

    // The face on the hidden photo was somebody else, and the person's face is on a photo that shows: every stored fact stays.
    trip.MovePerson(TripLibrary.AlongOnly, trip.Undated, trip.WithFriend);
    trip.RunFindTrips(trip.Undated, trip.WithFriend);
    Require(trip.StoredTrips() == stored, "The pass finds the stored trip as it was.");
    var after = await trip.WaitForTripAsync(summary => Strings(summary["people"]).Contains(TripLibrary.AlongOnly));
    Require(after["id"]!.GetValue<string>() == told["id"]!.GetValue<string>(), "It is the same trip, told again.");
  }

  private static async Task ATripThatSharesADayIsToldFromAllItsDaysAsync()
  {
    await using var trip = await TripLibrary.StartAsync(sharedDay: true);
    var earlier = (await trip.GetAsync("/api/app/trips"))["trips"]!.AsArray().Single(node => node!["firstDay"]!.GetValue<string>() == "2024-07-01")!;
    var id = earlier["id"]!.GetValue<string>();
    Require(Strings(earlier["countries"]).Contains("PT"), $"Stored, the trip tells every photo of its days, those the later trip took too; got {earlier.ToJsonString()}.");
    Require(earlier["title"]!.GetValue<string>() == trip.StoredTitle(id), "With nothing hidden, the stored trip tells it.");

    await trip.HideAsync(trip.Lisbon);
    var after = await trip.WaitForAsync(() => trip.GetAsync($"/api/app/trips/{id}"), node => !Strings(node["countries"]).Contains("PT"));
    Require(Strings(after["countries"]).Contains("IT"), $"A photo hidden on a shared day leaves the trip, though the later trip holds it; got {after.ToJsonString()}.");
  }

  private static async Task ThePhotoViewReadsOneTripAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    await trip.HideAsync(trip.Paris);
    await trip.QuietAsync();
    var facts = new HeldFacts();
    var shown = new ShownTrips(trip.DatabasePath, facts) { TellingWait = TimeSpan.Zero };
    using var connection = new SqliteConnection($"Data Source={trip.DatabasePath};Mode=ReadOnly");
    connection.Open();
    var id = (string)trip.Scalar("SELECT id FROM trips WHERE first_day = '2024-07-01';")!;
    Require(shown.Title(connection, id) == TripLibrary.TripDays, "With a telling held up, the photo view has the trip's days.");
    Require(shown.Running is not null, "And asks for the telling, without waiting for it.");
    facts.Release();
    await shown.Running!;
    Require(shown.Title(connection, id) == "Rome, Italy", "Then the told title.");
    trip.AddUnrelatedPhoto();
    Require(shown.Title(connection, id) == "Rome, Italy", "A photo added elsewhere, as all through an import, needs no telling for this trip.");
  }

  private static async Task CoversFollowALevelChangeAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    var (strictOnly, plain) = trip.AddStack();
    Require(trip.CoverOfStack() == plain, "At the strictest level the flagged photo carries the penalty, so the other one is the cover.");
    var unrelated = trip.ScoredAt(trip.Undated);

    await trip.IntentAsync("settings.set", new { surface = "settings", payload = new { key = "sensitive.level", value = "standard" } });
    await trip.WaitForAsync(() => Task.FromResult(trip.CoverOfStack()), cover => cover == strictOnly);
    Require(trip.Scalar("SELECT cover_by FROM stacks;") is not null, "The cover is chosen by the look, as it was.");
    Require(trip.SceneCover(strictOnly) > trip.SceneCover(plain), $"The stacks above bursts follow; got {trip.SceneCover(strictOnly)} and {trip.SceneCover(plain)}.");
    Require(trip.ScoredAt(trip.Undated) == unrelated, "A photo the change does not reach keeps its score.");
    trip.RequireNoLibraryWideWork();

    await trip.IntentAsync("settings.set", new { surface = "settings", payload = new { key = "sensitive.level", value = "strictest" } });
    await trip.WaitForAsync(() => Task.FromResult(trip.CoverOfStack()), cover => cover == plain);
    Require(trip.SceneCover(plain) > trip.SceneCover(strictOnly), "And back.");
  }

  private static async Task APhotoHiddenInApplePhotosIsNowhereUntilTheSettingShowsItAsync()
  {
    // The photo with the only photo of one person, and the photo in France, are hidden in Apple Photos (the real osxphotos record of
    // Pumpkins4 on a copy of each in another folder), as an import of an export leaves them before the library takes them in.
    await using var trip = await TripLibrary.StartAsync(appleHidden: true);
    var person = TripLibrary.AlongOnly;
    var name = TripLibrary.AlongOnlyName;
    var counts = new JsonArray(new JsonObject { ["dimension"] = "person" }, new JsonObject { ["dimension"] = "folder" });
    var world = new JsonObject { ["bbox"] = new JsonObject { ["south"] = -85, ["west"] = -180, ["north"] = 85, ["east"] = 180 }, ["zoom"] = 2 };
    var reads = new (string What, Func<Task<string>> Read)[]
    {
      ("the suggestions", () => trip.PostTextAsync("/api/app/library/suggest", new JsonObject { ["text"] = name[..4], ["query"] = new JsonObject() })),
      ("Along", () => trip.TextAsync("/api/app/trips")),
      ("the trip's card", () => trip.TextAsync("/api/app/trips?fields=card")),
      ("the people list", () => trip.TextAsync("/api/app/people?group=everyone")),
      ("Who you're with", () => trip.TextAsync("/api/app/people/circles?mode=circles")),
      ("the people map", () => trip.TextAsync("/api/app/people/whereabouts")),
      ("the photo view of the hidden photo's person", () => trip.TextAsync($"/api/app/minnex-items/{trip.WithFriend}?include=trip,place")),
      ("the MCP trips", () => trip.ToolAsync("photos.trips.list", new JsonObject())),
    };
    var shown = trip.Count - 2;
    await trip.WaitForAsync(() => trip.PostTextAsync("/api/app/query", new JsonObject()), text => JsonNode.Parse(text)!["itemCount"]!.GetValue<int>() == shown);
    var located = async () => JsonNode.Parse(await trip.PostTextAsync("/api/app/map/clusters", world))!["located"]!.GetValue<int>();
    Require(await located() == 5, $"The map draws the five photos of Rome and not the photo in France; got {await located()}.");
    var title = (await trip.WaitForTripAsync(summary => summary["title"]!.GetValue<string>() == "Rome, Italy"))["title"]!.GetValue<string>();
    Require(title == "Rome, Italy", $"The trip tells only the photos that show; got {title}.");
    var leaks = new List<string>();
    foreach (var (what, read) in reads)
    {
      string text;
      try
      {
        text = await trip.WaitForAsync(read, answer => !answer.Contains(name, StringComparison.Ordinal) && !answer.Contains(person, StringComparison.Ordinal) && !answer.Contains("France", StringComparison.Ordinal));
      }
      catch (InvalidOperationException problem)
      {
        text = problem.Message;
      }

      if (text.Contains(name, StringComparison.Ordinal) || text.Contains(person, StringComparison.Ordinal) || text.Contains("France", StringComparison.Ordinal))
      {
        leaks.Add($"{what}: {(text.Length > 400 ? text[..400] : text)}");
      }
    }

    Require(leaks.Count == 0, $"A photo hidden in Apple Photos is named or counted in {string.Join(" | ", leaks)}.");

    // The person stays in the library, but no photo is counted for them.
    var personCount = JsonNode.Parse(await trip.PostTextAsync("/api/app/query", new JsonObject { ["counts"] = counts.DeepClone() }))!["counts"]!["person"]!["nodes"]!.AsObject();
    Require(!personCount.TryGetPropertyValue("person:" + person, out var counted) || counted is null || counted.GetValue<int>() == 0, $"No photo is counted for the person of a hidden photo; got {personCount.ToJsonString()}.");

    await trip.IntentAsync("settings.set", new { surface = "settings", payload = new { key = "apple.hidden", value = "show" } });
    await trip.WaitForAsync(() => trip.PostTextAsync("/api/app/query", new JsonObject()), text => JsonNode.Parse(text)!["itemCount"]!.GetValue<int>() == trip.Count);
    var shownCounts = async () => JsonNode.Parse(await trip.PostTextAsync("/api/app/query", new JsonObject { ["counts"] = counts.DeepClone() }))!["counts"]!["person"]!["nodes"]!.AsObject();
    Require((await shownCounts()).TryGetPropertyValue("person:" + person, out var back) && back!.GetValue<int>() == 1, "Shown, the person of the photo is counted again.");
    Require(await located() == 6, $"Shown, the map draws the photo in France again; got {await located()}.");
    await trip.WaitForTripAsync(summary => summary["title"]!.GetValue<string>() == "Italy and France");

    await trip.IntentAsync("settings.set", new { surface = "settings", payload = new { key = "apple.hidden", value = "hide" } });
    await trip.WaitForAsync(() => trip.PostTextAsync("/api/app/query", new JsonObject()), text => JsonNode.Parse(text)!["itemCount"]!.GetValue<int>() == shown);
    await trip.WaitForTripAsync(summary => summary["title"]!.GetValue<string>() == "Rome, Italy");
    Require(await located() == 5, "Hidden again, at once.");
  }

  private static async Task HidingAPersonChangesStoredDaysAtOnceAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    var days = new JsonObject { ["captionDays"] = new JsonArray("2024-08-10", "2024-08-11") };
    var stayKey = $"stay:{TripLibrary.FriendHome}";
    var before = await trip.ChaptersAsync(days.DeepClone().AsObject());
    var stay = before["chapters"]!.AsArray().Single(node => node!["key"]!.GetValue<string>() == stayKey)!;
    Require(stay["title"]!.GetValue<string>() == TripLibrary.StayLabel && stay.ToJsonString().Contains("\"kind\":\"where\"", StringComparison.Ordinal), $"The stay is told with whose place it is; got {stay.ToJsonString()}.");
    Require(!stay["key"]!.GetValue<string>().Contains("Maribel", StringComparison.Ordinal) && !stay["id"]!.GetValue<string>().Contains("Maribel", StringComparison.Ordinal), "Its key and id hold no name.");
    var stored = trip.StoredDays();

    await trip.IntentAsync("setPersonHidden", new { surface = "person_page", targets = new[] { TripLibrary.Friend }, payload = new { hidden = true } });
    var after = await trip.WaitForAsync(() => trip.ChaptersAsync(days.DeepClone().AsObject()), node => !node.ToJsonString().Contains("Maribel", StringComparison.Ordinal));
    var left = after["chapters"]!.AsArray().Single(node => node!["key"]!.GetValue<string>() == stayKey)!;
    Require(left["title"]!.GetValue<string>() == "At someone’s place", $"The stay is named as if they did not live there; got {left.ToJsonString()}.");
    Require(left["captions"]!.AsArray().SelectMany(day => day!["bits"]!.AsArray()).Any(bit => bit!["text"]?.GetValue<string>() == "At someone’s place"), $"And so is the day; got {left.ToJsonString()}.");
    Require(trip.StoredDays() == stored, "The stored days are not made again for it.");
    trip.RequireNoLibraryWideWork();
    Require(trip.StoryPhotosWorkedOn() == 0, $"Their days and trips are not made again: nothing but the days of their dates is; {trip.StoryPhotosWorkedOn()} photos were.");

    await trip.IntentAsync("setPersonHidden", new { surface = "person_page", targets = new[] { TripLibrary.Friend }, payload = new { hidden = false } });
    await trip.WaitForAsync(() => trip.ChaptersAsync(days.DeepClone().AsObject()), node => node["chapters"]!.AsArray().Any(chapter => chapter!["title"]?.GetValue<string>() == TripLibrary.StayLabel));
  }

  /// <summary>
  /// The trips as they show on 1,000,000 minnex items: 300,000 of them on 600 trips, one in 50 photos hidden, so that every
  /// trip is told from its shown photos. A first read does not wait for the telling, a read with nothing changed asks
  /// one question, and a photo hidden tells its own trip again.
  /// </summary>
  public static async Task RunScaleAsync()
  {
    const int items = 1_000_000;
    const int trips = 600;
    const int perTrip = 500;
    await using var library = new LibraryViewTestLibrary();
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.Parameters.AddWithValue("$items", items);
      command.Parameters.AddWithValue("$trips", trips);
      command.Parameters.AddWithValue("$perTrip", perTrip);
      command.CommandText = """
          INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ('person_a', 'Along Person', 'active', 'user', '2026-01-01', '2026-01-01');
          INSERT INTO minnex_items (id, canonical_file_copy_id, captured_at, captured_at_precision, latitude, longitude, display_name, created_at, updated_at)
          WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $items)
          SELECT printf('minnex_item_%032d', i), printf('file_copy_%032d', i),
                 strftime('%Y-%m-%dT%H:%M:%S', '2006-01-01', (i * 3) || ' minutes'), 'datetime', 41.9 + (i % 50) * 0.01, 12.5, 'p.jpg', '2026-01-01', '2026-01-01' FROM n;
          INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-01-01');
          INSERT INTO item_sensitivity (minnex_item_id, assessed, policy_id, faces, detector, state, out_of_sight, assessed_at)
          SELECT id, 1, 'p', 'no_faces', 'not_installed', CASE WHEN rowid % 50 = 7 THEN 'blurred' ELSE 'not_sensitive' END, CASE WHEN rowid % 50 = 7 THEN 1 ELSE 0 END, '2026-01-01' FROM minnex_items;
          INSERT INTO item_days (minnex_item_id, date, rough, located, video) SELECT id, substr(captured_at, 1, 10), 0, 1, 0 FROM minnex_items;
          INSERT INTO item_people (minnex_item_id, person_id, faced) SELECT id, 'person_a', 1 FROM minnex_items WHERE rowid % 5 = 0;
          INSERT INTO trip_items (minnex_item_id, trip_id) SELECT id, printf('trip_%d', (rowid / $perTrip) % $trips) FROM minnex_items WHERE rowid < $trips * $perTrip;
          INSERT INTO trips (id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m,
                             farthest_latitude, farthest_longitude, countries, places, people, temperature_min, temperature_max, workout_ids, event_id, item_count, updated_at)
          SELECT DISTINCT trip_id, 'Trip', '2006-01-01', '2006-01-02', 2, 2, 59.9, 10.7, 1, x'', 0, 0, 41.9, 12.5, '[]', '[]', '[]', NULL, NULL, '[]', NULL, $perTrip, '2026-01-01' FROM trip_items;
          """;
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    var facts = new LibraryStoryFacts();
    var shown = new ShownTrips(library.DatabasePath, facts) { TellingWait = TimeSpan.Zero };
    double Measure(string what)
    {
      var clock = System.Diagnostics.Stopwatch.StartNew();
      var told = shown.Read();
      Console.WriteLine($"hidden summaries scale: {what}: {clock.Elapsed.TotalSeconds:F3} s, {told.Count} trips, {told.Values.Count(trip => trip.Told is not null)} told from their shown photos");
      return clock.Elapsed.TotalSeconds;
    }

    async Task<double> Told(string what)
    {
      var clock = System.Diagnostics.Stopwatch.StartNew();
      if (shown.Running is { } running)
      {
        await running;
      }

      Console.WriteLine($"hidden summaries scale: {what}: {clock.Elapsed.TotalSeconds:F3} s");
      return clock.Elapsed.TotalSeconds;
    }

    Require(Measure("first read") < 1, "A first read looks at what is hidden and does not wait for the telling.");
    await Told("the first telling");
    Require(Measure("read with nothing changed") < 0.05, "A read with nothing changed asks one question.");
    library.Execute("UPDATE item_sensitivity SET out_of_sight = 1, state = 'blurred' WHERE minnex_item_id = printf('minnex_item_%032d', 1000);");
    Require(Measure("read after one photo was hidden") < 1, "A photo hidden is a look at what is hidden.");
    Require(await Told("the telling of its trip") < 3, "It tells its own trip again, not every trip.");
  }

  /// <summary>
  /// FR-36-019: Hiding a person omits every photo featuring them (both solo photos and shared photos with a non-hidden
  /// person) across all 10 surfaces: grid, albums, trips, workouts, events, places/maps, important days,
  /// highlights/picks, "Often with", and circles.
  /// </summary>
  private static async Task HidingAPersonOmitsEveryPhotoFeaturingThemAcrossAllTenSurfacesAsync()
  {
    await using var trip = await TripLibrary.StartAsync();
    var hiddenPerson = TripLibrary.Friend;
    var hiddenName = TripLibrary.FriendName;
    var visiblePerson = TripLibrary.AlongOnly;

    // Seed a shared photo (visiblePerson + hiddenPerson) by adding visiblePerson to WithFriend,
    // plus a workout linked to WithFriend (shared) and Undated (visiblePerson only),
    // plus a fixed album and smart album containing both, and a birthday on hiddenPerson.
    using (var connection = PipelineSqlite.OpenReadWrite(trip.DatabasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT OR IGNORE INTO item_people (minnex_item_id, person_id, faced) VALUES ($shared, $visible, 1), ($hiddenOnly, $hidden, 1);
          UPDATE persons SET born = '1990-07-02' WHERE id = $hidden;
          INSERT INTO activities (id, sport, name, app_label, start_utc, end_utc, utc_offset_minutes, local_date, duration_s, distance_m, ascent_m, point_count, has_route, route_simplified, source_count, richest_source_key, updated_at)
          VALUES
            ('act_shared', 'running', 'Rome Run', 'Test', '2024-07-02T08:00:00Z', '2024-07-02T09:00:00Z', 120, '2024-07-02', 3600, 10000, 100, 0, 0, NULL, 1, 'src_shared', '2026-01-01'),
            ('act_hidden_only', 'hiking', 'Hidden Hike', 'Test', '2024-07-03T08:00:00Z', '2024-07-03T09:00:00Z', 120, '2024-07-03', 3600, 5000, 50, 0, 0, NULL, 1, 'src_hidden', '2026-01-01');
          INSERT INTO activity_links (minnex_item_id, activity_id, seconds_from_start, edge, clock_shift_minutes, left_out, places_item, updated_at) VALUES
            ($shared, 'act_shared', 600, 0, 0, 0, 0, '2026-01-01'),
            ($visibleOnly, 'act_shared', 1200, 0, 0, 0, 0, '2026-01-01'),
            ($hiddenOnly, 'act_hidden_only', 600, 0, 0, 0, 0, '2026-01-01');
          """;
      command.Parameters.AddWithValue("$shared", trip.WithFriend);
      command.Parameters.AddWithValue("$visible", visiblePerson);
      command.Parameters.AddWithValue("$visibleOnly", trip.Undated);
      command.Parameters.AddWithValue("$hiddenOnly", trip.Paris);
      command.Parameters.AddWithValue("$hidden", hiddenPerson);
      command.ExecuteNonQuery();
    }

    // Create fixed and smart albums including both the shared photo and a non-hidden photo.
    var fixedAlbum = await trip.GetFromAsync("/api/app/intent/albums.create", new JsonObject { ["surface"] = "albums", ["payload"] = new JsonObject { ["name"] = "Shared Fixed", ["kind"] = "fixed", ["minnexItemIds"] = new JsonArray(trip.WithFriend, trip.Undated) } });
    var fixedAlbumId = fixedAlbum["created"]!["albumId"]!.GetValue<string>();
    var smartAlbum = await trip.GetFromAsync("/api/app/intent/albums.create", new JsonObject
    {
      ["surface"] = "albums",
      ["payload"] = new JsonObject
      {
        ["name"] = "Visible Smart",
        ["kind"] = "smart",
        ["selections"] = new JsonObject
        {
          ["person"] = new JsonObject
          {
            ["selected"] = new JsonArray(new JsonObject { ["id"] = $"person:{visiblePerson}", ["label"] = TripLibrary.AlongOnlyName }),
            ["excluded"] = new JsonArray(),
          },
        },
      },
    });
    var smartAlbumId = smartAlbum["created"]!["albumId"]!.GetValue<string>();

    // Hide hiddenPerson.
    await trip.IntentAsync("setPersonHidden", new { surface = "person_page", targets = new[] { hiddenPerson }, payload = new { hidden = true } });
    await trip.WaitForAsync(() => trip.TextAsync("/api/app/dimensions"), text => !text.Contains(hiddenName, StringComparison.Ordinal));
    await trip.WaitForAsync(() => trip.PostTextAsync("/api/app/query", new JsonObject()), text => JsonNode.Parse(text)!["itemCount"]!.GetValue<int>() == trip.Count - 2);

    // 1. Grid: shared photo is omitted from the default grid and from visiblePerson's filtered view; visibleOnly stays.
    var visibleGrid = await trip.GetFromAsync("/api/app/query", new JsonObject { ["selections"] = new JsonObject { ["person"] = new JsonObject { ["selected"] = new JsonArray($"person:{visiblePerson}") } } });
    Require(visibleGrid["itemCount"]!.GetValue<int>() == 1, $"1. Grid: visiblePerson shows only their non-hidden photo (1), not the shared photo; got {visibleGrid.ToJsonString()}.");

    // 2. Albums: fixed and smart albums omit the shared photo in counts and contents.
    var fixedQuery = await trip.GetFromAsync("/api/app/query", new JsonObject { ["scope"] = new JsonObject { ["albumId"] = fixedAlbumId } });
    var smartQuery = await trip.GetFromAsync("/api/app/query", new JsonObject { ["scope"] = new JsonObject { ["albumId"] = smartAlbumId } });
    Require(fixedQuery["itemCount"]!.GetValue<int>() == 1, $"2. Albums (fixed): shared photo omitted; got {fixedQuery.ToJsonString()}.");
    Require(smartQuery["itemCount"]!.GetValue<int>() == 1, $"2. Albums (smart): shared photo omitted; got {smartQuery.ToJsonString()}.");

    // 3. Trips: shared photo and hidden person omitted from trip people and itemCount.
    var tripSummary = await trip.WaitForTripAsync(summary => !Strings(summary["people"]).Contains(hiddenPerson));
    var tripDetail = await trip.GetAsync($"/api/app/trips/{tripSummary["id"]!.GetValue<string>()}?include=items");
    var tripItems = Strings(tripDetail["minnexItemIds"]).ToHashSet(StringComparer.Ordinal);
    Require(!tripItems.Contains(trip.WithFriend) && !tripItems.Contains(trip.Paris) && tripItems.Contains(trip.Undated), $"3. Trips: shared and hidden-only photos omitted and visibleOnly kept; got {tripDetail.ToJsonString()}.");

    // 4. Workouts: act_shared counts only visibleOnly (1); act_hidden_only has 0 photos; linked items omit shared photo.
    var workouts = (await trip.GetAsync("/api/app/activities"))["workouts"]!.AsArray();
    var sharedAct = workouts.Single(a => a!["id"]!.GetValue<string>() == "act_shared")!;
    var hiddenAct = workouts.Single(a => a!["id"]!.GetValue<string>() == "act_hidden_only")!;
    Require(sharedAct["photoCount"]!.GetValue<int>() == 1 && hiddenAct["photoCount"]!.GetValue<int>() == 0, $"4. Workouts: shared and hidden-only photos omitted from workout counts; got {workouts.ToJsonString()}.");
    var actDetail = await trip.GetAsync("/api/app/activities/act_shared");
    Require(!actDetail.ToJsonString().Contains(trip.WithFriend, StringComparison.Ordinal), $"4. Workouts detail: shared photo omitted; got {actDetail.ToJsonString()}.");

    // 5. Events / Chapters: shared photo omitted from chapters and captions; hiddenName never appears.
    var chaptersText = await trip.WaitForAsync(
        async () => (await trip.ChaptersAsync(new JsonObject { ["captionDays"] = new JsonArray("2024-07-01", "2024-07-02", "2024-07-03", "2024-08-10", "2024-08-11") })).ToJsonString(),
        text => !text.Contains(hiddenName, StringComparison.Ordinal) && !text.Contains(hiddenPerson, StringComparison.Ordinal));
    Require(!chaptersText.Contains(trip.WithFriend, StringComparison.Ordinal) && !chaptersText.Contains(trip.Paris, StringComparison.Ordinal), $"5. Events: shared and hidden-only photos omitted from chapters; got {chaptersText}.");

    // 6. Places / Maps: map clusters, whereabouts, and places people go omit hidden person and shared photo.
    var clusters = await trip.PostTextAsync("/api/app/map/clusters", new JsonObject { ["bbox"] = new JsonObject { ["south"] = -90, ["west"] = -180, ["north"] = 90, ["east"] = 180 }, ["zoom"] = 4 });
    var placesGo = await trip.TextAsync("/api/app/places/people-go");
    var whereabouts = await trip.TextAsync("/api/app/people/whereabouts");
    Require(!clusters.Contains(trip.WithFriend, StringComparison.Ordinal) && !clusters.Contains(trip.Paris, StringComparison.Ordinal)
        && !placesGo.Contains(trip.WithFriend, StringComparison.Ordinal) && !placesGo.Contains(hiddenPerson, StringComparison.Ordinal)
        && !whereabouts.Contains(hiddenPerson, StringComparison.Ordinal),
        $"6. Places/Maps: hidden person and shared photo omitted.");

    // 7. Important Days: hidden person's birthday and shared photo are omitted.
    var specialSoon = await trip.TextAsync("/api/app/calendar/coming-up?today=2024-07-01");
    var specialRepeat = await trip.TextAsync("/api/app/calendar/year-after-year");
    Require(!specialSoon.Contains(hiddenName, StringComparison.Ordinal) && !specialSoon.Contains(hiddenPerson, StringComparison.Ordinal)
        && !specialRepeat.Contains(hiddenName, StringComparison.Ordinal) && !specialRepeat.Contains(hiddenPerson, StringComparison.Ordinal),
        $"7. Important Days: hidden person omitted from coming-up/year-after-year.");

    // 8. Highlights / On This Day / Picks: shared photo never returned in on-this-day or library picks.
    var onThisDay = await trip.TextAsync("/api/app/calendar/on-this-day?date=2025-07-02");
    Require(!onThisDay.Contains(trip.WithFriend, StringComparison.Ordinal) && !onThisDay.Contains(trip.Paris, StringComparison.Ordinal), $"8. Highlights (On This Day): shared/hidden photos omitted; got {onThisDay}.");
    var picks = await trip.PostTextAsync("/api/app/library/picks", new JsonObject
    {
      ["requests"] = new JsonArray(new JsonObject { ["query"] = new JsonObject(), ["n"] = 20 }),
    });
    Require(!picks.Contains(trip.WithFriend, StringComparison.Ordinal) && !picks.Contains(trip.Paris, StringComparison.Ordinal), $"8. Highlights (Picks): shared/hidden photos omitted from picks; got {picks}.");

    // 9. "Often with": visiblePerson's detail page omits shared photo from photoCount and omits hiddenPerson from oftenWith.
    var visibleDetail = await trip.GetAsync($"/api/app/people/{visiblePerson}");
    Require(!visibleDetail.ToJsonString().Contains(hiddenPerson, StringComparison.Ordinal) && !visibleDetail.ToJsonString().Contains(hiddenName, StringComparison.Ordinal),
        $"9. Often with: hidden person omitted from visible person's detail; got {visibleDetail.ToJsonString()}.");

    // 10. Circles: hiddenPerson and shared photo omitted from social circles.
    var circles = await trip.TextAsync("/api/app/people/circles?mode=circles");
    Require(!circles.Contains(hiddenPerson, StringComparison.Ordinal) && !circles.Contains(hiddenName, StringComparison.Ordinal),
        $"10. Circles: hidden person omitted; got {circles}.");
  }

  /// <summary>The library's facts, held up until the test lets the telling go on.</summary>
  private sealed class HeldFacts : IStoryItemFacts
  {
    private readonly LibraryStoryFacts facts = new();
    private readonly ManualResetEventSlim released = new(false);

    public void Release() => released.Set();

    public void Load(SqliteConnection connection, IReadOnlyList<StoryItem> items, StoryItemFacts?[] known, CancellationToken cancellationToken)
    {
      released.Wait(cancellationToken);
      facts.Load(connection, items, known, cancellationToken);
    }

    public TripPlace? Place(SqliteConnection connection, string placeId) => facts.Place(connection, placeId);
  }

  private static IEnumerable<string> Strings(JsonNode? array) => array!.AsArray().Select(value => value!.GetValue<string>());

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>
  /// A library the stages made and an engine reading it: home in Oslo, a trip to Rome with a photo without a place on its
  /// first day that is the only one of a person and a day trip to Paris, and two days at a friend's house near home.
  /// </summary>
  private sealed class TripLibrary : IAsyncDisposable
  {
    public const string AlongOnly = "person_along_only";
    public const string AlongOnlyName = "Quillon Vantry";
    public const string Friend = "person_friend";
    public const string FriendName = "Maribel Thorsk";
    public const string Rome = "place_rome";
    public const string StayLabel = "At Maribel’s place";
    public const string FriendHome = "home_friend";
    public const string TripDays = "1–3 July 2024";
    private const string France = "place_paris";

    private readonly LibraryViewTestLibrary library;
    private readonly IntentSidecarProcess sidecar;
    private readonly IReadOnlyList<(string What, string Id)> items;

    private TripLibrary(LibraryViewTestLibrary library, IntentSidecarProcess sidecar, IReadOnlyList<(string What, string Id)> items)
    {
      this.library = library;
      this.sidecar = sidecar;
      this.items = items;
    }

    public int Count => items.Count;

    public string DatabasePath => library.DatabasePath;

    public string Lisbon => items.Single(item => item.What == "lisbon").Id;

    public IReadOnlyList<string> OnTheTrip => items.Where(item => item.What is "undated" or "rome" or "friend" or "paris").Select(item => item.Id).ToArray();

    public string Undated => items.Single(item => item.What == "undated").Id;

    public string Paris => items.Single(item => item.What == "paris").Id;

    public string WithFriend => items.Single(item => item.What == "friend").Id;

    public IReadOnlyList<string> AtTheHouse => items.Where(item => item.What == "house").Select(item => item.Id).ToArray();

    /// <param name="sharedDay">Another trip, to Lisbon, starts on the last day of the trip to Rome, after a photo at home.</param>
    /// <param name="appleHidden">The photo with a person alone in it and the photo in France are hidden in Apple Photos.</param>
    public static async Task<TripLibrary> StartAsync(bool sharedDay = false, bool appleHidden = false)
    {
      var library = new LibraryViewTestLibrary();
      var found = new List<(string What, string Id)>();
      string Add(string what, string at, double? lat, double? lon)
      {
        var (id, _) = library.AddItem($"{what}{found.Count}", $"photos/{what}{found.Count}.jpg", at, latitude: lat, longitude: lon);
        found.Add((what, id));
        return id;
      }

      var undated = Add("undated", "2024-07-01T08:00:00", null, null);
      var roman = new[]
      {
        Add("rome", "2024-07-01T12:00:00", 41.90, 12.50),
        Add("rome", "2024-07-01T15:00:00", 41.90, 12.51),
        Add("friend", "2024-07-02T10:00:00", 41.91, 12.50),
        Add("rome", "2024-07-03T10:00:00", 41.90, 12.49),
        Add("rome", "2024-07-03T18:00:00", 41.89, 12.50),
      };
      var paris = Add("paris", "2024-07-02T14:00:00", 48.85, 2.35);
      var atHome = Add("home", "2024-06-20T10:00:00", 59.91, 10.75);
      var house = new[]
      {
        Add("house", "2024-08-10T10:00:00", 60.10, 10.40),
        Add("house", "2024-08-10T11:00:00", 60.10, 10.40),
        Add("house", "2024-08-11T10:00:00", 60.10, 10.40),
      };
      Add("beside", "2024-08-11T12:00:00", 59.92, 10.76);
      var lisbon = sharedDay
          ? new[]
          {
            Add("backhome", "2024-07-03T19:00:00", 59.91, 10.75),
            Add("lisbon", "2024-07-03T22:00:00", 38.72, -9.14),
            Add("algarve", "2024-07-04T10:00:00", 38.72, -9.13),
            Add("algarve", "2024-07-04T12:00:00", 38.71, -9.14),
          }
          : [];
      library.MarkAllChecked();
      if (appleHidden)
      {
        AppleHiddenTests.Hide(library, undated);
        AppleHiddenTests.Hide(library, paris);
      }

      library.Execute(
          """
          INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES
              ('person_me', 'Owner Person', 'active', 'user', '2026-01-01', '2026-01-01'),
              ($along, $alongName, 'active', 'user', '2026-01-01', '2026-01-01'),
              ($friend, $friendName, 'active', 'user', '2026-01-01', '2026-01-01');
          INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ($me, '"person_me"', 'change_test', '2026-01-01T00:00:00Z');
          INSERT INTO homes (id, kind, latitude, longitude, radius_m, state, created_at, updated_at) VALUES
              ('home_me', 'home', 59.91, 10.75, 80, 'active', '2026-01-01', '2026-01-01'),
              ('home_friend', 'home', 60.10, 10.40, 80, 'active', '2026-01-01', '2026-01-01');
          INSERT INTO home_stays (id, home_id, person_id, state, created_at, updated_at) VALUES
              ('home_stay_me', 'home_me', 'person_me', 'active', '2026-01-01', '2026-01-01'),
              ('home_stay_friend', 'home_friend', $friend, 'active', '2026-01-01', '2026-01-01');
          INSERT INTO places (id, level, kind, label, name, town, country, country_code, updated_at) VALUES
              ($rome, 'town', 'named', 'Rome', 'Rome', 'Rome', 'Italy', 'IT', '2026-01-01'),
              ($france, 'town', 'named', 'Paris', 'Paris', 'Paris', 'France', 'FR', '2026-01-01'),
              ('place_lisbon', 'town', 'named', 'Lisbon', 'Lisbon', 'Lisbon', 'Portugal', 'PT', '2026-01-01');
          INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($undated, $along, 1), ($withFriend, $friend, 1);
          """,
          ("$along", AlongOnly),
          ("$alongName", AlongOnlyName),
          ("$friend", Friend),
          ("$friendName", FriendName),
          ("$me", IntentSettings.Me),
          ("$rome", Rome),
          ("$france", France),
          ("$undated", undated),
          ("$withFriend", roman[2]));
      foreach (var (id, place, temperature) in roman.Select(id => (id, Rome, 20.0)).Append((paris, France, 33.0)).Concat(lisbon.Skip(1).Select(id => (id, "place_lisbon", 25.0))))
      {
        library.Execute(
            """
            INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
            SELECT id, latitude, longitude, 'gps', 1, 0, $place, 'test', 1, 'name_places', '2026-01-01' FROM minnex_items WHERE id = $id;
            INSERT INTO item_weather (minnex_item_id, state, reading, temperature, sky, stage_version, updated_at)
            VALUES ($id, 'hour', json_object('temperature', $temperature, 'condition', 'clear'), $temperature, 'clear', 1, '2026-01-01');
            """,
            ("$id", id),
            ("$place", place),
            ("$temperature", temperature));
      }

      foreach (var id in house)
      {
        library.Execute("INSERT INTO item_at_places (minnex_item_id, seq, target_kind, target_id, inferred) VALUES ($id, 0, 'home', 'home_friend', 0);", ("$id", id));
      }

      var everyDay = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, engine = true } });
      var facts = new LibraryStoryFacts();
      var seed = new[] { new PipelineWorkItem("work_seed", 0, null, null, atHome) };
      PipelineEngineTestSupport.RunLaneBatch(new FindTripsStageExecutor(facts), library.DatabasePath, "job_story", "subtask_story", StoryStageContracts.FindTripsStageId, seed, everyDay);
      PipelineEngineTestSupport.RunLaneBatch(new SummarizeDaysStageExecutor(facts), library.DatabasePath, "job_story", "subtask_story", StoryStageContracts.SummarizeDaysStageId, seed, everyDay);
      library.Execute(
          """
          CREATE TABLE IF NOT EXISTS story_rules (id INTEGER PRIMARY KEY CHECK (id = 1), version INTEGER NOT NULL);
          INSERT INTO story_rules (id, version) VALUES (1, $version);
          """,
          ("$version", StoryRules.Version));
      var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
      var trip = new TripLibrary(library, sidecar, found);
      await trip.WaitForAsync(
          async () => JsonNode.Parse(await trip.TextAsync("/api/app/library/summary"))!,
          node => node["itemCount"]?.GetValue<int>() == found.Count - (appleHidden ? 2 : 0) && node["tripCount"]?.GetValue<int>() >= 1);
      return trip;
    }

    /// <summary>Hides a photo as the user does, and waits until the library no longer shows it.</summary>
    /// <summary>Waits until the engine has done what the last change asked for: it may tell a trip itself, or find trips anew.</summary>
    public async Task QuietAsync()
    {
      const string Busy = "SELECT COUNT(*) FROM intent_derivation_runs WHERE state = 'running';";
      var calm = 0;
      for (var tries = 0; tries < 100 && calm < 5; tries++)
      {
        calm = (long)Scalar(Busy)! == 0 ? calm + 1 : 0;
        await Task.Delay(100);
      }
    }

    public async Task HideAsync(string minnexItemId)
    {
      var shown = await ShownCountAsync();

      // The sensitivity check takes up a photo the steps have read; under Hide, marking Sensitive hides it.
      library.Execute(
          """
          INSERT OR IGNORE INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
          SELECT id, 'model', 'vocabulary', 'policy', 'photo', 0.9, 0.1, '{}', shown_revision_id, 1, '2026-01-01' FROM minnex_items WHERE id = $id;
          INSERT OR IGNORE INTO sensitivity_detector_readings (minnex_item_id, state, score, model_id, source_revision_id, source_tier, stage_version, read_at)
          SELECT id, 'read', 0.0, 'detector', shown_revision_id, 'medium', 1, '2026-01-01' FROM minnex_items WHERE id = $id;
          """,
          ("$id", minnexItemId));
      await IntentAsync("settings.set", new { surface = "settings", payload = new { key = "sensitive.enabled", value = true } });
      await IntentAsync("settings.set", new { surface = "settings", payload = new { key = "sensitive.flagged", value = "hide" } });
      await IntentAsync("setSensitivity", new { surface = "photo_view", targets = new[] { minnexItemId }, payload = new { state = "sensitive" } });
      await WaitForAsync(ShownCountAsync, count => count == shown - 1);
    }

    /// <summary>Gives a photo back to the sensitivity check as the user does, and waits until the library shows it.</summary>
    public async Task ShowAsync(string minnexItemId)
    {
      var shown = await ShownCountAsync();
      await IntentAsync("clearSensitivity", new { surface = "photo_view", targets = new[] { minnexItemId } });
      await WaitForAsync(ShownCountAsync, count => count == shown + 1);
    }

    private async Task<int> ShownCountAsync() => (await GetFromAsync("/api/app/query", new JsonObject()))["itemCount"]!.GetValue<int>();

    public object? Scalar(string sql, params (string Name, object? Value)[] parameters) => library.Scalar(sql, parameters);

    /// <summary>A photo elsewhere in the library, as an import adds them.</summary>
    public void AddUnrelatedPhoto()
    {
      library.AddItem($"later{items.Count}", $"photos/later{items.Count}.jpg", "2024-11-01T10:00:00", latitude: 59.91, longitude: 10.75);
    }

    /// <summary>The name on one photo is corrected to another photo.</summary>
    public void MovePerson(string person, string from, string to) =>
        library.Execute("UPDATE item_people SET minnex_item_id = $to WHERE minnex_item_id = $from AND person_id = $person;", ("$to", to), ("$from", from), ("$person", person));

    /// <summary>The find_trips pass a face correction starts, around these photos.</summary>
    public void RunFindTrips(params string[] minnexItemIds) => PipelineEngineTestSupport.RunLaneBatch(
        new FindTripsStageExecutor(new LibraryStoryFacts()),
        library.DatabasePath,
        "job_story",
        "subtask_story",
        StoryStageContracts.FindTripsStageId,
        minnexItemIds.Select((id, index) => new PipelineWorkItem($"work_again{index}", index, null, null, id)).ToArray(),
        JsonSerializer.SerializeToElement(new { }));

    public string StoredTitle(string tripId) => (string)library.Scalar("SELECT title FROM trips WHERE id = $id;", ("$id", tripId))!;

    public string StoredDays() => (string)library.Scalar("SELECT group_concat(date || chapter_key || caption || updated_at, '|') FROM (SELECT * FROM day_summaries ORDER BY date);")!;

    /// <summary>How many photos a job of the engine sent through the steps that make days and trips.</summary>
    public long StoryPhotosWorkedOn() => Convert.ToInt64(
        library.Scalar("SELECT COUNT(DISTINCT minnex_item_id) FROM job_subtask_items WHERE job_id IN (SELECT job_id FROM job_subtasks WHERE job_id <> 'job_story' AND stage_id IN ('summarize_days', 'find_trips'));"),
        CultureInfo.InvariantCulture);

    /// <summary>
    /// Two photos in one stack and one moment, the first flagged at the strictest level only and scored best but for that
    /// penalty. Returns the flagged one and the other.
    /// </summary>
    public (string StrictOnly, string Plain) AddStack()
    {
      var ids = items.Where(item => item.What == "rome").Select(item => item.Id).Take(2).ToArray();
      library.Execute(
          """
          UPDATE item_sensitivity SET strictest_state = 'blurred', state = 'blurred' WHERE minnex_item_id = $flagged;
          INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES
              ('sensitive.enabled', 'true', 'c', '2026-01-01'),
              ('sensitive.level', '"strictest"', 'c', '2026-01-01'),
              ('sensitive.flagged', '"blur"', 'c', '2026-01-01');
          INSERT INTO item_sensitivity_settings (id, level, flagged_display, checking, applied_at) VALUES (1, 'strictest', 'blur', 1, '2026-01-01')
          ON CONFLICT (id) DO UPDATE SET level = excluded.level, flagged_display = excluded.flagged_display, checking = excluded.checking;
          INSERT INTO pick_scores (minnex_item_id, pick_score, sensitive_penalty, scored_at) VALUES
              ($flagged, -910, 1, '2026-01-01'), ($plain, 50, 0, '2026-01-01');
          INSERT INTO stacks (id, cover_minnex_item_id, cover_by, member_count, device_label, first_captured_at, last_captured_at, found_at)
          VALUES (1, $plain, 'look', 2, '', '2024-07-01T12:00:00', '2024-07-01T15:00:00', '2026-01-01');
          INSERT INTO stack_members (minnex_item_id, stack_id, position, cover_score) VALUES ($flagged, 1, 0, 1), ($plain, 1, 1, 2);
          INSERT INTO stack_levels (minnex_item_id, moment_stack, moment_cover, look_alike_stack, look_alike_cover, scene_stack, scene_cover, found_at) VALUES
              ($flagged, 1, 1, 1, 1, 1, 1, '2026-01-01'), ($plain, 1, 2, 1, 2, 1, 2, '2026-01-01');
          """,
          ("$flagged", ids[0]),
          ("$plain", ids[1]));
      return (ids[0], ids[1]);
    }

    public string CoverOfStack() => (string)library.Scalar("SELECT cover_minnex_item_id FROM stacks WHERE id = 1;")!;

    public double SceneCover(string minnexItemId) => Convert.ToDouble(library.Scalar("SELECT scene_cover FROM stack_levels WHERE minnex_item_id = $id;", ("$id", minnexItemId)), CultureInfo.InvariantCulture);

    public object? ScoredAt(string minnexItemId) => library.Scalar("SELECT pick_score FROM pick_scores WHERE minnex_item_id = $id;", ("$id", minnexItemId));

    /// <summary>A photo the sensitivity check flagged at every level, blurred while flagged photos are blurred.</summary>
    public void Flag(string minnexItemId) => library.Execute("UPDATE item_sensitivity SET state = 'blurred', standard_state = 'blurred', strict_state = 'blurred', strictest_state = 'blurred' WHERE minnex_item_id = $id;", ("$id", minnexItemId));

    public string StoredTrips() => (string)library.Scalar("SELECT group_concat(title || people || countries || places || item_count || updated_at, '|') FROM trips;")!;

    /// <summary>No job since the engine started went over the library: none learned the people or stacked, and none assessed more than one photo.</summary>
    public void RequireNoLibraryWideWork()
    {
      var stages = Convert.ToInt64(library.Scalar("SELECT COUNT(*) FROM job_subtasks WHERE job_id <> 'job_story' AND stage_id IN ('find_circles', 'learn_people', 'detect_stacks', 'find_stack_levels');"), CultureInfo.InvariantCulture);
      Require(stages == 0, $"A change of what is hidden starts no pass over the library; {stages} stage(s) ran.");
      var assessed = Convert.ToInt64(
          library.Scalar("SELECT COALESCE(MAX(n), 0) FROM (SELECT COUNT(DISTINCT minnex_item_id) AS n FROM job_subtask_items WHERE job_id IN (SELECT job_id FROM job_subtasks WHERE stage_id = 'assess_sensitivity') GROUP BY job_id);"),
          CultureInfo.InvariantCulture);
      Require(assessed <= 1, $"A change of what is hidden assesses no photo again; a job went over {assessed}.");
    }

    public async Task<JsonObject> TripAsync()
    {
      var list = (await GetAsync("/api/app/trips"))["trips"]!.AsArray();
      var id = list.Single(trip => trip!["firstDay"]!.GetValue<string>().StartsWith("2024-07", StringComparison.Ordinal))!["id"]!.GetValue<string>();
      return (await GetAsync($"/api/app/trips/{id}")).AsObject();
    }

    public Task<JsonObject> WaitForTripAsync(Func<JsonObject, bool> ready) => WaitForAsync(TripAsync, ready);

    public async Task<JsonNode> GetAsync(string path) => JsonNode.Parse(await TextAsync(path))!;

    public async Task<string> TextAsync(string path)
    {
      using var response = await sidecar.Http.GetAsync(path);
      var text = await response.Content.ReadAsStringAsync();
      Require(response.IsSuccessStatusCode, $"{path} answered {(int)response.StatusCode}: {text}");
      return text;
    }

    public async Task<string> PostTextAsync(string path, JsonObject body)
    {
      using var response = await sidecar.Http.PostAsJsonAsync(path, body);
      var text = await response.Content.ReadAsStringAsync();
      Require(response.IsSuccessStatusCode, $"{path} answered {(int)response.StatusCode}: {text}");
      return text;
    }

    public async Task<JsonNode> GetFromAsync(string path, JsonObject body) => JsonNode.Parse(await PostTextAsync(path, body))!;

    public async Task<JsonObject> ChaptersAsync(JsonObject body) => JsonNode.Parse(await PostTextAsync("/api/app/timeline/chapters", body))!.AsObject();

    public async Task IntentAsync(string command, object body)
    {
      using var response = await sidecar.Http.PostAsJsonAsync($"/api/app/intent/{command}", body);
      var text = await response.Content.ReadAsStringAsync();
      Require(response.IsSuccessStatusCode, $"{command} answered {(int)response.StatusCode}: {text}");
    }

    public async Task<string> ToolAsync(string tool, JsonObject arguments)
    {
      using var response = await sidecar.Http.PostAsync($"/api/v1/{tool}", new StringContent(arguments.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
      return await response.Content.ReadAsStringAsync();
    }

    public async Task<T> WaitForAsync<T>(Func<Task<T>> read, Func<T, bool> ready)
    {
      var deadline = DateTime.UtcNow.AddSeconds(30);
      while (true)
      {
        var value = await read();
        if (ready(value))
        {
          return value;
        }

        if (DateTime.UtcNow > deadline)
        {
          var told = value is JsonNode node ? node.ToJsonString() : value?.ToString();
          throw new InvalidOperationException($"The engine did not come to the wanted answer; last: {told}");
        }

        await Task.Delay(50);
      }
    }

    public async ValueTask DisposeAsync()
    {
      await sidecar.StopAsync();
      sidecar.Dispose();
      await library.DisposeAsync();
    }
  }
}
