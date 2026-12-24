using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>The intent REST routes of a running sidecar: the command envelope, its errors, settings, histories and the change feed.</summary>
internal static class IntentEndpointTests
{
  public static async Task RunAsync()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-endpoints", Guid.NewGuid().ToString("N"));
    var library = Path.Combine(root, "library");
    Directory.CreateDirectory(library);
    using var sidecar = await IntentSidecarProcess.StartAsync(Path.Combine(root, "db", LibraryLocation.DatabaseFileName), library);
    try
    {
      await CommandsAnswerWithTheirLogEntries(sidecar.Http);
      await InvalidCommandsAnswerValidationErrors(sidecar.Http);
      await OnlyJsonFromTheEnginesOwnPagesIsACommand(sidecar.Http);
      await SettingsHistoriesAndTheChangeFeed(sidecar.Http);
      await TheImportRoutesAnswerWhenThereIsNoImport(sidecar.Http);
      await TheWorkRoutesAnswer(sidecar.Http);
      await APersonIsFoundByTheContactTheyAreLinkedTo(sidecar.Http);
    }
    catch (Exception exception)
    {
      throw new InvalidOperationException($"{exception.Message}\nSidecar output:\n{sidecar.Output}", exception);
    }
    finally
    {
      await sidecar.StopAsync();
    }

    TestFileSystem.DeleteDirectoryWithRetry(root);
    Console.WriteLine("Intent endpoint tests passed.");
  }

  private static async Task CommandsAnswerWithTheirLogEntries(HttpClient http)
  {
    using var created = await Post(http, "people.create", new { command = "people.create", surface = "people_page", payload = new { name = "Anna" }, traceId = "trace-intent" });
    Require(created.StatusCode == HttpStatusCode.OK, $"A valid command answers 200: {created.Body}");
    var result = created.Json.RootElement;
    var personId = result.GetProperty("created").GetProperty("personId").GetString()!;
    Require(result.GetProperty("logIds").GetArrayLength() == 2 && result.GetProperty("changeSetId").GetString() == result.GetProperty("group").GetString(), "The answer holds the log ids and the change set, its own group.");
    Require(result.GetProperty("affectedPersonIds").EnumerateArray().Single().GetString() == personId, "The answer names the affected person.");
    Require(result.GetProperty("derivations").EnumerateArray().Select(item => item.GetString()).SequenceEqual(new[] { "names", "automatic_naming_limits", "people_stories" }), "The answer names the derivations queued.");

    using var update = await Post(http, "people.update", new { targets = new[] { personId }, surface = "person_page", payload = new { born = "1980" }, group = "answer-1", session = "session-1" });
    Require(update.StatusCode == HttpStatusCode.OK && update.Json.RootElement.GetProperty("group").GetString() == "answer-1", "A command keeps the group it is given.");
    using var undo = await Post(http, "undo", new { surface = "person_page", payload = new { session = "session-1" } });
    var revert = undo.Json.RootElement.GetProperty("revert");
    Require(undo.StatusCode == HttpStatusCode.OK && revert.GetProperty("reverted").GetInt32() == 1 && revert.GetProperty("changedSince").GetInt32() == 0, $"Undo answers what it reverted: {undo.Body}");

    using var history = await Get(http, $"/api/app/people/{personId}/history");
    var entries = history.Json.RootElement.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("text").GetString()).ToArray();
    Require(entries.SequenceEqual(new[] { "Reverted: Born 1980", "Born 1980", "Name set to Anna", "Person added" }), $"The person's history reads newest first: {string.Join(" / ", entries)}");
    Require(history.Json.RootElement.GetProperty("entries")[0].GetProperty("canPutBack").GetBoolean(), "The newest entry offers Put back.");
  }

  private static async Task InvalidCommandsAnswerValidationErrors(HttpClient http)
  {
    await RequireValidationError(http, "people.create", new { surface = "people_page", payload = new { name = "" } }, "payload.name");
    await RequireValidationError(http, "people.fly", new { surface = "people_page" }, "command");
    await RequireValidationError(http, "people.create", new { command = "people.update", surface = "people_page", payload = new { name = "x" } }, "command");
    await RequireValidationError(http, "people.create", new { payload = new { name = "x" } }, "surface");
    await RequireValidationError(http, "setTitle", new { targets = new[] { "minnex_item_unknown" }, surface = "photo_view", payload = new { text = "x" } }, "targets[0]");
    await RequireValidationError(http, "setTitle", new { targets = new object[] { 7 }, surface = "photo_view", payload = new { text = "x" } }, "targets[0]");
    await RequireValidationError(http, "settings.set", new { surface = "settings", payload = new[] { 1 } }, "payload");

    using var malformed = new StringContent("{\"surface\":", Encoding.UTF8, "application/json");
    using var response = await http.PostAsync("/api/app/intent/people.create", malformed);
    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Require(response.StatusCode == HttpStatusCode.BadRequest && body.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString() == "body", "Malformed JSON is a validation error of the body.");

    using var wrongMethod = await http.GetAsync("/api/app/intent/people.create");
    Require(wrongMethod.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, "A command is only posted.");
  }

  /// <summary>
  /// A command is JSON, sent by the engine's own pages or by a program without a page. A form or a page of another site
  /// cannot change settings: it can only send text or form data, and its origin is not the engine's.
  /// </summary>
  private static async Task OnlyJsonFromTheEnginesOwnPagesIsACommand(HttpClient http)
  {
    const string body = """{"surface":"settings","payload":{"key":"ui.textScale","value":1.25}}""";
    async Task<HttpStatusCode> Send(string contentType, string? origin)
    {
      using var request = new HttpRequestMessage(HttpMethod.Post, "/api/app/intent/settings.set") { Content = new StringContent(body, Encoding.UTF8) };
      request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
      if (origin is not null) request.Headers.Add("Origin", origin);
      using var response = await http.SendAsync(request);
      return response.StatusCode;
    }

    var own = http.BaseAddress!.GetLeftPart(UriPartial.Authority);
    Require(await Send("text/plain", null) == HttpStatusCode.UnsupportedMediaType, "Text is no command.");
    Require(await Send("application/x-www-form-urlencoded", own) == HttpStatusCode.UnsupportedMediaType, "A form is no command.");
    Require(await Send("application/json", "https://example.invalid") == HttpStatusCode.Forbidden, "A page of another site sends no command.");
    Require(await Send("application/json", "null") == HttpStatusCode.Forbidden, "A page without an origin sends no command.");
    using (var settings = await Get(http, "/api/app/settings"))
    {
      Require(settings.Json.RootElement.GetProperty("viewer").GetProperty("ui.textScale").GetProperty("isDefault").GetBoolean(), $"The refused commands changed nothing: {settings.Body}");
    }

    Require(await Send("application/json; charset=utf-8", own) == HttpStatusCode.OK, "The engine's own pages send commands.");
    Require(await Send("application/json", null) == HttpStatusCode.OK, "A program without a page sends commands.");
  }

  private static async Task SettingsHistoriesAndTheChangeFeed(HttpClient http)
  {
    using var settings = await Get(http, "/api/app/settings");
    Require(settings.Json.RootElement.GetProperty("library").GetProperty("sensitive.enabled").GetProperty("value").GetBoolean() == false
        && settings.Json.RootElement.GetProperty("library").GetProperty("sensitive.level").GetProperty("value").GetString() == "standard"
        && settings.Json.RootElement.GetProperty("library").GetProperty("sensitive.flagged").GetProperty("value").GetString() == "blur", "Settings answer the library's defaults.");
    Require(settings.Json.RootElement.GetProperty("hostId").GetString()?.StartsWith("host_", StringComparison.Ordinal) == true, "Settings name this host.");
    using var set = await Post(http, "settings.set", new { surface = "sensitive_filter", payload = new { key = "sensitive.level", value = "strict" } });
    Require(set.StatusCode == HttpStatusCode.OK, $"A library setting is set: {set.Body}");
    using var preference = await Post(http, "settings.set", new { surface = "settings", payload = new { key = "ui.textScale", value = 1.5 } });
    Require(preference.StatusCode == HttpStatusCode.OK && preference.Json.RootElement.GetProperty("logIds").GetArrayLength() == 0, "A viewer preference is stored without a log entry.");
    using var after = await Get(http, "/api/app/settings");
    Require(after.Json.RootElement.GetProperty("viewer").GetProperty("ui.textScale").GetProperty("value").GetDouble() == 1.5, "The host's text size is kept.");
    using var settingsHistory = await Get(http, "/api/app/settings/history?limit=1");
    Require(settingsHistory.Json.RootElement.GetProperty("total").GetInt32() == 1 && settingsHistory.Json.RootElement.GetProperty("entries")[0].GetProperty("text").GetString() == "Sensitive level: strict", "The settings history lists the change.");

    using var feed = await Get(http, "/api/app/intent/changes?after=0&limit=100");
    var sets = feed.Json.RootElement.GetProperty("changeSets").EnumerateArray().ToArray();
    Require(sets.Select(item => item.GetProperty("command").GetString()).SequenceEqual(new[] { "people.create", "people.update", "undo", "settings.set" }), "The change feed lists the change sets in the order they were written.");
    var cursor = feed.Json.RootElement.GetProperty("cursor").GetInt64();
    // A work's details name as many changes as one read of them by id takes: the ids, as a client escapes them, fit
    // the request line.
    var settingsChange = sets[^1].GetProperty("changeSetId").GetString()!;
    var named = Enumerable.Range(0, EngineWork.DetailIds - 1).Select(_ => $"intent_change_set_{Guid.CreateVersion7():N}").Append(settingsChange);
    using var byId = await Get(http, $"/api/app/intent/changes?ids={Uri.EscapeDataString(string.Join(",", named))}&idsCap=20");
    Require(
        byId.StatusCode == HttpStatusCode.OK && byId.Json.RootElement.GetProperty("changeSets").EnumerateArray().Select(item => item.GetProperty("changeSetId").GetString()).SequenceEqual(new[] { settingsChange }),
        $"The changes a work's details name are read in one request: {byId.StatusCode}.");
    using var empty = await Get(http, $"/api/app/intent/changes?after={cursor}");
    Require(empty.Json.RootElement.GetProperty("changeSets").GetArrayLength() == 0 && empty.Json.RootElement.GetProperty("cursor").GetInt64() == cursor, "Reading from the last cursor finds nothing new.");
    using var badPage = await Get(http, "/api/app/intent/changes?limit=0");
    Require(badPage.StatusCode == HttpStatusCode.BadRequest, "A limit out of range is refused.");
    using var itemHistory = await Get(http, "/api/app/minnex-items/minnex_item_unknown/history");
    Require(itemHistory.StatusCode == HttpStatusCode.OK && itemHistory.Json.RootElement.GetProperty("total").GetInt32() == 0, "An item without changes has an empty history.");
  }

  private static async Task TheWorkRoutesAnswer(HttpClient http)
  {
    using var list = await Get(http, "/api/app/work");
    Require(list.StatusCode == HttpStatusCode.OK && list.Json.RootElement.GetProperty("work").ValueKind == JsonValueKind.Array, $"The background work is listed: {list.Body}");
    using var unknown = await Get(http, "/api/app/work/work_unknown");
    Require(unknown.StatusCode == HttpStatusCode.NotFound, "An unknown work is not found.");
  }

  private static async Task TheImportRoutesAnswerWhenThereIsNoImport(HttpClient http)
  {
    using var recent = await Get(http, "/api/app/imports/recent?limit=12");
    Require(recent.StatusCode == HttpStatusCode.OK && recent.Json.RootElement.GetProperty("imports").GetArrayLength() == 0, $"A library without imports lists none: {recent.Body}");
    using var tallies = await Get(http, "/api/app/jobs/job_unknown/tallies");
    Require(tallies.StatusCode == HttpStatusCode.NotFound, "An unknown import has no tallies.");
    using var badCap = await Get(http, "/api/app/intent/changes?idsCap=-1");
    Require(badCap.StatusCode == HttpStatusCode.BadRequest && badCap.Json.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString() == "idsCap", "A cap out of range is refused.");
    using var capped = await Get(http, "/api/app/intent/changes?before=0&idsCap=1");
    Require(capped.StatusCode == HttpStatusCode.OK && capped.Json.RootElement.GetProperty("changeSets")[0].GetProperty("minnexItemCount").GetInt32() == 0, "The feed tells how many photos each change set has.");
  }

  /// <summary>
  /// The person a record of another app names, by its parts and by its key app:kind:id; a hidden person is nobody. The
  /// person answer carries the reference's parts, and an engine without Contacts suggests nothing and fails nothing.
  /// </summary>
  private static async Task APersonIsFoundByTheContactTheyAreLinkedTo(HttpClient http)
  {
    using var created = await Post(http, "people.create", new { surface = "people_page", payload = new { name = "Kari Link", contactRef = new { app = "contacts", kind = "person", id = "person_k1" } } });
    var personId = created.Json.RootElement.GetProperty("created").GetProperty("personId").GetString()!;
    using (var byParts = await Get(http, "/api/app/people/by-contact?app=contacts&kind=person&id=person_k1"))
    using (var byKey = await Get(http, "/api/app/people/by-contact/contacts:person:person_k1"))
    {
      Require(byParts.StatusCode == HttpStatusCode.OK && byParts.Json.RootElement.GetProperty("personId").GetString() == personId, $"The reference names the person: {byParts.Body}");
      Require(byKey.StatusCode == HttpStatusCode.OK && byKey.Json.RootElement.GetProperty("personId").GetString() == personId, $"So does its key: {byKey.Body}");
    }

    using (var colon = await Get(http, "/api/app/people/by-contact?app=contacts&kind=person&id=a:b"))
    using (var shortKey = await Get(http, "/api/app/people/by-contact/contacts:person"))
    using (var nobody = await Get(http, "/api/app/people/by-contact/contacts:person:person_none"))
    {
      Require(colon.StatusCode == HttpStatusCode.BadRequest && shortKey.StatusCode == HttpStatusCode.BadRequest && nobody.StatusCode == HttpStatusCode.NotFound,
          $"A part with a colon, a key without three parts, and a reference no one has: {colon.StatusCode}, {shortKey.StatusCode}, {nobody.StatusCode}");
    }

    using (var person = await Get(http, $"/api/app/people/{personId}?parts=core"))
    {
      var contactRef = person.Json.RootElement.GetProperty("contactRefs").EnumerateArray().Single();
      Require(contactRef.GetProperty("id").GetString() == "person_k1" && !contactRef.TryGetProperty("key", out _), $"The person answer carries the reference's parts: {contactRef}");
    }

    using (var card = await Get(http, $"/api/app/people/{personId}/contact-card"))
    using (var birthdays = await Get(http, "/api/app/people/contacts/birthdays"))
    {
      Require(card.StatusCode == HttpStatusCode.OK && !card.Json.RootElement.GetProperty("configured").GetBoolean()
              && birthdays.StatusCode == HttpStatusCode.OK && !birthdays.Json.RootElement.GetProperty("configured").GetBoolean(),
          $"An engine without Contacts suggests nothing: {card.Body} {birthdays.Body}");
    }

    using (await Post(http, "setPersonHidden", new { targets = new[] { personId }, surface = "person_page", payload = new { hidden = true } }))
    using (var hidden = await Get(http, "/api/app/people/by-contact/contacts:person:person_k1"))
    using (var hiddenCard = await Get(http, $"/api/app/people/{personId}/contact-card"))
    {
      Require(hidden.StatusCode == HttpStatusCode.NotFound && hiddenCard.StatusCode == HttpStatusCode.NotFound, $"A hidden person is nobody here: {hidden.StatusCode}, {hiddenCard.StatusCode}");
    }
  }

  private static async Task RequireValidationError(HttpClient http, string command, object body, string field)
  {
    using var response = await Post(http, command, body);
    Require(response.StatusCode == HttpStatusCode.BadRequest, $"{command} should answer 400 for {field}: {response.Body}");
    var error = response.Json.RootElement.GetProperty("error");
    Require(error.GetProperty("code").GetString() == "VALIDATION_ERROR" && error.GetProperty("details").GetProperty("field").GetString() == field, $"{command} should name {field}: {response.Body}");
  }

  private static async Task<Answer> Post(HttpClient http, string command, object body)
  {
    using var response = await http.PostAsJsonAsync($"/api/app/intent/{command}", body);
    return await Answer.ReadAsync(response);
  }

  private static async Task<Answer> Get(HttpClient http, string path)
  {
    using var response = await http.GetAsync(path);
    return await Answer.ReadAsync(response);
  }

  private sealed record Answer(HttpStatusCode StatusCode, string Body, JsonDocument Json) : IDisposable
  {
    public static async Task<Answer> ReadAsync(HttpResponseMessage response)
    {
      var body = await response.Content.ReadAsStringAsync();
      return new Answer(response.StatusCode, body, JsonDocument.Parse(body.Length == 0 ? "{}" : body));
    }

    public void Dispose() => Json.Dispose();
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
