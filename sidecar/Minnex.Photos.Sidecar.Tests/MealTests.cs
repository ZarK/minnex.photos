using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

/// <summary>
/// The meals: which photos form one meal, what a reading of Node leaves, the change feed that Health reads, and that a
/// hidden photo tells nothing. On a real library database, with the result of the contract's food.recognize fixture.
/// A reading that fails: what Minnex Node answers for a failed job, over a pipe or socket as Node listens, and what the
/// food step keeps of it while the other meals go on.
/// </summary>
internal static class MealTests
{
  private static readonly DateTimeOffset Noon = new(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);

  private const string Succeeded = """
      {"food":true,"foodScore":0.98,"reading":"done",
       "items":[{"name":"Pasta with tomato sauce","grams":{"value":320,"low":250,"high":400}},{"name":"Green salad","grams":{"value":80,"low":50,"high":120}}],
       "nutrients":{"kcal":{"value":610,"low":480,"high":760},"protein":{"value":19,"low":14,"high":25},"fat":{"value":18,"low":11,"high":27},"carbs":{"value":92,"low":74,"high":112}}}
      """;

  public static async Task RunAsync()
  {
    TheReadingOfTheContractIsKept();
    await PhotosFormOneMealByTimeAndPlaceAsync();
    await TheFeedTellsChangesAndRemovalsAsync();
    await StepsTakeDueMealsFirstAndNeverRepeatAFailureAsync();
    await AMealHoldsItsPhotosAsTheLibraryShowsThemAsync();
    await AFailedJobOfNodeIsReadInBothShapesAsync();
    await AFailedReadingIsKeptWithItsReasonAndTheOtherMealsGoOnAsync();
    await AReaderThatCannotReadIsLeftAloneAsync();
    await UnreadyAndKeptOutPhotosAreSkippedByNextStepAsync();
    await ANoOpStepDoesNotRequeueTheSameItemsAsync();
    Console.WriteLine("Meal tests passed.");
  }

  private static void TheReadingOfTheContractIsKept()
  {
    var read = MealReading.Of(JsonNode.Parse(Succeeded)!.AsObject(), "abc");
    Require(read.Food && read.Reading == MealStore.Done && read.Dish == "Pasta with tomato sauce, Green salad" && read.Confidence == 0.98 && read.ModelHash == "abc", $"A done reading gives the dish, the score and the model; got {read}.");
    var off = MealReading.Of(JsonNode.Parse("""{"food":true,"foodScore":0.9,"reading":"off","items":[],"nutrients":null}""")!.AsObject(), null);
    Require(off.Food && off.Reading == MealStore.Off && off.Dish is null && off.Nutrients is null, "A meal no reader can read is still a meal.");
    var none = MealReading.Of(JsonNode.Parse("""{"food":false,"foodScore":0.1,"reading":"skipped","items":[],"nutrients":null}""")!.AsObject(), null);
    Require(!none.Food, "Photos without food are no meal.");
  }

  private static async Task PhotosFormOneMealByTimeAndPlaceAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    var first = MealStore.Join(command, Photo("a", Noon, 59.91, 10.75), false, Noon);
    Require(MealStore.Join(command, Photo("b", Noon.AddMinutes(30), 59.9101, 10.7501), false, Noon) == first, "A photo at the same table half an hour later is the same meal.");
    Require(MealStore.Join(command, Photo("c", Noon.AddMinutes(40), null, null), false, Noon) == first, "A photo without a position joins by time.");
    Require(MealStore.Join(command, Photo("d", Noon.AddMinutes(50), 59.95, 10.75), false, Noon) != first, "A photo far away at the same time is another meal.");
    Require(MealStore.Join(command, Photo("e", Noon.AddHours(5), 59.91, 10.75), false, Noon) != first, "Five hours later is another meal, at the same place too.");
    command.CommandText = "SELECT started_at, ended_at FROM meals WHERE id = $id;";
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$id", first);
    using var reader = command.ExecuteReader();
    Require(reader.Read() && reader.GetString(0) == "2024-06-01T12:00:00Z" && reader.GetString(1) == "2024-06-01T12:40:00Z", "A meal spans its photos.");
  }

  private static async Task TheFeedTellsChangesAndRemovalsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var seen = library.AddItem("m1", "2024/06/a.jpg", "2024-06-01T12:00:00");
    var hidden = library.AddItem("m2", "2024/06/b.jpg", "2024-06-01T12:05:00");
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    var meal = MealStore.Join(command, Photo(seen.Id, Noon, null, null), false, Noon);
    foreach (var (id, hash) in new[] { (seen.Id, new string('a', 64)), (hidden.Id, new string('b', 64)) })
    {
      library.Execute("INSERT INTO item_food (minnex_item_id, meal_id, file_sha256, taken_at, looked_at) VALUES ($id, $meal, $hash, '2024-06-01T12:00:00Z', '2024-06-01T13:00:00Z');", ("$id", id), ("$meal", meal), ("$hash", hash));
    }

    library.Execute("UPDATE meals SET shown_photos = 2;");
    SetOutOfSight(library, seen.Id, 0);
    SetOutOfSight(library, hidden.Id, 0);
    var pending = MealQueries.List(connection, 0, null, null, 10);
    var waiting = pending["items"]!.AsArray().Single()!;
    Require(waiting["reading"]!.GetValue<string>() == "pending" && waiting["photos"]!.AsArray().Count == 2 && waiting["dish"] is null, $"A meal waiting for its reading is on the feed; got {pending.ToJsonString()}.");
    var since = pending["since"]!.GetValue<string>();
    Require(MealQueries.List(connection, long.Parse(since), null, null, 10)["items"]!.AsArray().Count == 0, "Nothing changed: the feed is empty after since.");

    MealStore.StoreReading(command, meal, MealReading.Of(JsonNode.Parse(Succeeded)!.AsObject(), "abc"), Noon.AddHours(1));
    var read = MealQueries.List(connection, long.Parse(since), null, null, 10);
    var done = read["items"]!.AsArray().Single()!;
    Require(done["reading"]!.GetValue<string>() == "done" && done["dish"]!.GetValue<string>().StartsWith("Pasta", StringComparison.Ordinal) && done["nutrients"]!["kcal"]!["low"]!.GetValue<int>() == 480, $"The reading comes on the feed with its ranges; got {read.ToJsonString()}.");
    Require(library.Scalar("SELECT dish FROM item_food WHERE minnex_item_id = $id;", ("$id", seen.Id)) as string == "Pasta with tomato sauce, Green salad", "The dish is on the photo too.");
    Require(library.Scalar("SELECT model_hash FROM item_food WHERE minnex_item_id = $id;", ("$id", seen.Id)) as string == "abc", "With the model that read it.");

    SetOutOfSight(library, hidden.Id, 1);
    var photos = MealQueries.Get(connection, meal)!["photos"]!.AsArray();
    Require(photos.Count == 1 && photos[0]!["sha256"]!.GetValue<string>() == new string('a', 64), "A hidden photo gives no hash and no thumbnail.");
    Require(MealQueries.PhotoOfFile(connection, new string('b', 64)) is null && MealQueries.PhotoOfFile(connection, new string('a', 64)) == seen.Id, "Only a photo in sight has a file.");

    since = read["since"]!.GetValue<string>();
    Require(MealStore.Reconcile(command, Noon.AddHours(1)) == 1, "A meal that shows another photo changes.");
    var fewer = MealQueries.List(connection, long.Parse(since), null, null, 10)["items"]!.AsArray().Single()!;
    Require(fewer["photos"]!.AsArray().Count == 1, $"The feed tells it, without the hidden photo; got {fewer.ToJsonString()}.");
    since = MealQueries.List(connection, long.Parse(since), null, null, 10)["since"]!.GetValue<string>();
    SetOutOfSight(library, seen.Id, 1);
    Require(MealStore.Reconcile(command, Noon.AddHours(2)) == 1, "A meal with every photo out of sight is removed.");
    var removed = MealQueries.List(connection, long.Parse(since), null, null, 10)["items"]!.AsArray().Single()!.AsObject();
    Require(removed["state"]!.GetValue<string>() == "removed" && removed.Count == 3, $"A removed meal says only its id, state and time; got {removed.ToJsonString()}.");
    SetOutOfSight(library, seen.Id, 0);
    Require(MealStore.Reconcile(command, Noon.AddHours(3)) == 1 && MealQueries.Get(connection, meal)!["state"]!.GetValue<string>() == "active", "It comes back with a photo in sight.");
    Require(MealStore.Reconcile(command, Noon.AddHours(3)) == 0, "Nothing changes when nothing changed.");

    var older = MealStore.Join(command, Photo("older", Noon.AddDays(-30), null, null), true, Noon);
    MealStore.StoreReading(command, older, new MealReading(true, 0.9, MealStore.Done, "Soup", null, null, "abc", "first"), Noon);
    Require(library.Scalar("SELECT read_again FROM meals WHERE id = $id;", ("$id", older)) is 0L, "A reading with the blend weights of now need not come again.");
    MealStore.StoreReading(command, meal, new MealReading(true, 0.9, MealStore.Done, "Soup", null, null, "abc", "second"), Noon);
    Require(library.Scalar("SELECT read_again FROM meals WHERE id = $id;", ("$id", older)) is 1L, "New blend weights send the older readings back to be read.");
    MealStore.Failed(command, older, Noon);
    Require(library.Scalar("SELECT next_try_at FROM meals WHERE id = $id;", ("$id", older)) as string == "2024-06-01T12:05:00Z", "A failed reading waits.");
    MealStore.Failed(command, older, Noon);
    Require(library.Scalar("SELECT next_try_at FROM meals WHERE id = $id;", ("$id", older)) as string == "2024-06-01T12:10:00Z" && library.Scalar("SELECT reading FROM meals WHERE id = $id;", ("$id", older)) as string == "done", "Each failure waits longer, and leaves the reading as it was.");
    Require(library.Scalar("SELECT reading FROM meals WHERE id = $id;", ("$id", older)) as string == "done", "They stay as they are until then.");
  }

  private static async Task StepsTakeDueMealsFirstAndNeverRepeatAFailureAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var backfill = new MealBackfill(library.DatabasePath, new EngineDerivationRequests(library.DatabasePath), _ => { });
    Require(backfill.NextStep().Count == 0, "With the switch off the food work does nothing.");
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('food.analyse', 'true', 'c', '2024-06-01T13:00:00Z');");
    var (photo, _) = library.AddItem("m1", "2024/06/a.jpg", "2024-06-01T12:00:00");
    SetOutOfSight(library, photo, 0);
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    var meal = MealStore.Join(command, Photo(photo, Noon, null, null), false, Noon);
    library.Execute("INSERT INTO item_food (minnex_item_id, meal_id, looked_at) VALUES ($id, $meal, 'now');", ("$id", photo), ("$meal", meal));
    Require(backfill.NextStep().SequenceEqual(new[] { photo }), "A meal that waits for its reading is the next step.");
    MealStore.Failed(command, meal, DateTimeOffset.UtcNow);
    Require(backfill.NextStep().Count == 0, "After a failed reading it is not asked for until its time comes.");
  }

  /// <summary>
  /// The photos of a meal are the ones the Library shows under the user's settings: one whose check let it show and one whose
  /// check has not run are both in the meal of the day, on the feed and by their files; one the settings keep out after its
  /// check is not.
  /// </summary>
  private static async Task AMealHoldsItsPhotosAsTheLibraryShowsThemAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var checkedPhoto = library.AddItem("m1", "2024/06/a.jpg", "2024-06-01T12:00:00");
    var notRun = library.AddItem("m2", "2024/06/b.jpg", "2024-06-01T12:05:00");
    var keptOut = library.AddItem("m3", "2024/06/c.jpg", "2024-06-01T12:10:00");
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    var meal = MealStore.Join(command, Photo(checkedPhoto.Id, Noon, null, null), false, Noon);
    foreach (var (id, hash) in new[] { (checkedPhoto.Id, new string('a', 64)), (notRun.Id, new string('b', 64)), (keptOut.Id, new string('d', 64)) })
    {
      library.Execute("INSERT INTO item_food (minnex_item_id, meal_id, file_sha256, taken_at, looked_at) VALUES ($id, $meal, $hash, '2024-06-01T12:00:00Z', '2024-06-01T13:00:00Z');", ("$id", id), ("$meal", meal), ("$hash", hash));
    }

    SetOutOfSight(library, checkedPhoto.Id, 0);
    SetOutOfSight(library, keptOut.Id, 1);
    MealStore.Reconcile(command, Noon.AddHours(1));
    var photos = MealQueries.Get(connection, meal)!["photos"]!.AsArray().Select(photo => photo!["sha256"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
    Require(photos.SequenceEqual(new[] { new string('a', 64), new string('b', 64) }), $"The meal holds the photo whose check let it show and the one whose check has not run, not the one kept out; got {string.Join(", ", photos.Select(hash => hash[..1]))}.");
    var listed = MealQueries.List(connection, 0, null, null, 10)["items"]!.AsArray().Single()!["photos"]!.AsArray().Count;
    Require(listed == 2, $"The feed tells the same two photos; got {listed}.");
    Require(MealQueries.PhotoOfFile(connection, new string('b', 64)) == notRun.Id && MealQueries.PhotoOfFile(connection, new string('d', 64)) is null, "The file of the photo whose check has not run is found; the one kept out is not.");
  }

  /// <summary>
  /// The job Node answers to <c>POST /v1/jobs</c> and to <c>GET /v1/jobs/{id}</c> when the model server refuses the
  /// call, as recorded from Node 0.1.0 on 25 Nov 2026; only the name of the model server is left out of the message.
  /// </summary>
  private const string WaitingJob = """
      {"job":{"id":"jb_abb0f288fef4","app":"photos","function":"photos.food-reading","lane":"background","model":null,"batchKey":"meals-2026-11-25","state":"waiting","wait":{"reason":"queued","detail":"Waiting for its turn.","since":"2026-11-25T21:42:07.9609138Z"},"progress":{"done":0,"total":1,"unit":"items"},"createdAt":"2026-11-25T21:42:07.9609138Z","startedAt":null,"finishedAt":null,"result":null,"outputs":[],"record":null,"error":null}}
      """;

  private const string Refused = """{"code":"invalid_input","message":"The model server refused the call (400): could not find suitable inference handler for gemma-4-31b-it"}""";

  private static string EndedJob(string state, string result, string error) =>
      """{"job":{"id":"jb_abb0f288fef4","app":"photos","function":"photos.food-reading","lane":"background","model":null,"batchKey":"meals-2026-11-25","state":"STATE","wait":null,"progress":{"done":0,"total":1,"unit":"items"},"createdAt":"2026-11-25T21:42:07.9609138Z","startedAt":"2026-11-25T21:42:07.960949Z","finishedAt":"2026-11-25T21:42:08.110115Z","result":RESULT,"outputs":[],"record":null,"error":ERROR}}"""
          .Replace("STATE", state, StringComparison.Ordinal).Replace("RESULT", result, StringComparison.Ordinal).Replace("ERROR", error, StringComparison.Ordinal);

  /// <summary>
  /// The reader against a server that answers what Node answers. A failed job says why with its error as Node writes it,
  /// <c>{"code","message"}</c>, and as the contract writes it, <c>{"error":{"code","message"}}</c>; neither throws.
  /// </summary>
  private static async Task AFailedJobOfNodeIsReadInBothShapesAsync()
  {
    await using var node = await NodeStandIn.StartAsync();
    var lost = 0;
    var reader = new NodeMealReader(_ => Task.FromResult<NodeEndpoint?>(node.Endpoint), () => null, _ => lost++, TimeSpan.FromMilliseconds(20));
    var photos = new[] { new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 } };

    foreach (var (shape, error) in new[] { ("as Node writes it", Refused), ("as the contract writes it", "{\"error\":" + Refused + "}") })
    {
      node.Ended = EndedJob("failed", "null", error);
      var failed = await reader.ReadAsync(photos, Noon, "meals-2024-06-01", CancellationToken.None);
      Require(failed.Reading is null && !failed.ReaderUnable && failed.Problem!.Contains("could not find suitable inference handler for gemma-4-31b-it", StringComparison.Ordinal),
          $"A failed job with its error {shape} is a failed reading that says why; got {failed}.");
    }

    var sent = JsonNode.Parse(node.Requests[0])!;
    Require(sent["app"]!.GetValue<string>() == "photos" && sent["function"]!.GetValue<string>() == "photos.food-reading" && sent["batchKey"]!.GetValue<string>() == "meals-2024-06-01"
        && sent["input"]!["images"]!.AsArray().Count == 1 && sent["input"]!["takenAt"]!.GetValue<string>() == "2024-06-01T12:00:00Z", $"Node gets the meal as a job of the food reading; got {node.Requests[0]}.");

    node.Ended = EndedJob("succeeded", Succeeded, "null");
    var read = await reader.ReadAsync(photos, Noon, "meals-2024-06-01", CancellationToken.None);
    Require(read.Reading is { Reading: MealStore.Done, Dish: "Pasta with tomato sauce, Green salad" }, $"A job that succeeded is read as before; got {read}.");

    node.Ended = EndedJob("failed", "null", "null");
    var silent = await reader.ReadAsync(photos, Noon, "meals-2024-06-01", CancellationToken.None);
    Require(silent.Reading is null && !silent.ReaderUnable && silent.Problem!.Contains("failed", StringComparison.Ordinal), $"A failed job without an error is a failed reading; got {silent}.");

    node.Created = (413, """{"error":{"code":"too_large","message":"input.images[0] is more than 4 MiB."}}""");
    var refused = await reader.ReadAsync(photos, Noon, "meals-2024-06-01", CancellationToken.None);
    Require(refused.Reading is null && !refused.ReaderUnable && refused.Problem!.Contains("more than 4 MiB", StringComparison.Ordinal), $"A job Node does not take is a failed reading that says why; got {refused}.");
    Require(lost == 0, "None of these lost the connection.");

    var nowhere = new NodeMealReader(_ => Task.FromResult<NodeEndpoint?>(NodeStandIn.NewEndpoint()), () => null, _ => lost++, TimeSpan.FromMilliseconds(20));
    var unable = await nowhere.ReadAsync(photos, Noon, "meals-2024-06-01", CancellationToken.None);
    Require(unable.ReaderUnable && unable.Reading is null && lost == 1, $"With no Node listening the reader cannot be asked, and Node is looked for again; got {unable}.");
    var absent = await new NodeMealReader(_ => Task.FromResult<NodeEndpoint?>(null), () => "Minnex Node is not installed.", _ => lost++).ReadAsync(photos, Noon, "meals-2024-06-01", CancellationToken.None);
    Require(absent.ReaderUnable && absent.Problem == "Minnex Node is not installed.", $"Without Node the reader says why; got {absent}.");
  }

  /// <summary>
  /// A reading that stops with an error the reader does not expect fails that meal only: the step ends, the meal keeps
  /// why and when to try again, the next meal of the step is read, and the failed meal is not asked for again.
  /// </summary>
  private static async Task AFailedReadingIsKeptWithItsReasonAndTheOtherMealsGoOnAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var (photos, meals) = SeedWaitingMeals(library, 2);
    var reader = new ScriptedMealReader(
        () => throw new System.Text.Json.JsonException("JSON deserialization for type 'Minnex.Node.Client.ErrorBody' was missing required properties including: 'error'."),
        () => MealRead.Of(MealReading.Of(JsonNode.Parse(Succeeded)!.AsObject(), "abc")));
    var retries = new MealRetries();
    var notes = new List<string>();
    var step = new RecognizeMealStageExecutor(library.DatabasePath, reader, Vocabularies(), retries: retries, log: notes.Add);
    var backfill = new MealBackfill(library.DatabasePath, new EngineDerivationRequests(library.DatabasePath), _ => { }, retries);
    Require(backfill.NextStep().SequenceEqual(photos), "Both meals wait for their reading, the newest first.");

    var results = RunStep(step, library, photos);
    Require(results.Count == 2 && results.All(result => result.Result.Success), "The step ends well although a reading stopped with an error.");
    Require(reader.Calls == 2, $"The meal after the failed one is read in the same step; the reader was asked {reader.Calls} times.");
    Require(library.Scalar("SELECT reading FROM meals WHERE id = $id;", ("$id", meals[1])) as string == "done", "The other meal has its reading.");
    Require(library.Scalar("SELECT reading FROM meals WHERE id = $id;", ("$id", meals[0])) as string == "pending" && library.Scalar("SELECT tries FROM meals WHERE id = $id;", ("$id", meals[0])) is 1L
        && library.Scalar("SELECT next_try_at FROM meals WHERE id = $id;", ("$id", meals[0])) is string, "The failed meal still waits, with one try and a time for the next.");
    var problem = library.Scalar("SELECT problem FROM meal_reading_problems WHERE meal_id = $id;", ("$id", meals[0])) as string;
    Require(problem is not null && problem.Contains("missing required properties", StringComparison.Ordinal), $"The meal keeps why its reading failed; got {problem}.");
    Require(backfill.NextStep().Count == 0, "The failed meal is not asked for again before its time.");
    Require(notes.Count == 0 && !retries.Paused(DateTimeOffset.UtcNow), "One failed meal does not stop the food reading.");

    // Its time has come three times, and each try failed: no tries are left until the engine starts again.
    var failing = new ScriptedMealReader(() => MealRead.Failed("The plate is unreadable."));
    var alone = new MealRetries();
    var again = new RecognizeMealStageExecutor(library.DatabasePath, failing, Vocabularies(), retries: alone, log: notes.Add);
    var asks = new MealBackfill(library.DatabasePath, new EngineDerivationRequests(library.DatabasePath), _ => { }, alone);
    alone.MealFailed(meals[0]);
    foreach (var _ in Enumerable.Range(0, 2))
    {
      library.Execute("UPDATE meals SET next_try_at = '2000-01-01T00:00:00Z' WHERE id = $id;", ("$id", meals[0]));
      Require(asks.NextStep().SequenceEqual(new[] { photos[0] }), "When its time has come the meal is asked for again.");
      RunStep(again, library, new[] { photos[0] });
      alone.Read();
    }

    library.Execute("UPDATE meals SET next_try_at = '2000-01-01T00:00:00Z' WHERE id = $id;", ("$id", meals[0]));
    Require(failing.Calls == 2 && asks.NextStep().Count == 0, $"After {MealRetries.MostTriesPerStart} failed tries the meal is not asked for until the engine starts again; the reader was asked {failing.Calls} times.");
    RunStep(again, library, new[] { photos[0] });
    Require(failing.Calls == 2, "Nor is it read when a step holds its photo.");
    Require(library.Scalar("SELECT problem FROM meal_reading_problems WHERE meal_id = $id;", ("$id", meals[0])) as string == "The plate is unreadable.", "The meal keeps the latest reason.");

    using var connection = library.Open();
    using var command = connection.CreateCommand();
    MealStore.StoreReading(command, meals[0], MealReading.Of(JsonNode.Parse(Succeeded)!.AsObject(), "abc"), Noon);
    Require(library.Scalar("SELECT COUNT(*) FROM meal_reading_problems;") is 0L, "A meal that is read keeps no reason.");
  }

  /// <summary>
  /// A reader that fails every meal, as when the model server lacks the model: after two failures in a row no meal is
  /// sent, the step is not asked for, one line says so, and each later try that fails waits longer.
  /// </summary>
  private static async Task AReaderThatCannotReadIsLeftAloneAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var (photos, meals) = SeedWaitingMeals(library, 4);
    var reader = new ScriptedMealReader(() => MealRead.Failed("Minnex Node could not read the meal: could not find suitable inference handler for gemma-4-31b-it"));
    var retries = new MealRetries();
    var notes = new List<string>();
    var now = DateTimeOffset.UtcNow;
    var step = new RecognizeMealStageExecutor(library.DatabasePath, reader, Vocabularies(), () => now, retries, notes.Add);
    var backfill = new MealBackfill(library.DatabasePath, new EngineDerivationRequests(library.DatabasePath), _ => { }, retries);

    var results = RunStep(step, library, photos);
    Require(results.All(result => result.Result.Success) && reader.Calls == 2, $"After two meals in a row failed the others are not sent; the reader was asked {reader.Calls} times.");
    Require(library.Scalar("SELECT COUNT(*) FROM meals WHERE tries = 1;") is 2L && library.Scalar("SELECT COUNT(*) FROM meals WHERE tries = 0 AND next_try_at IS NULL;") is 2L, "Only the meals that were tried count a try.");
    Require(notes.Count == 1 && notes[0].Contains("could not find suitable inference handler", StringComparison.Ordinal), $"One line says the food reading waits, and why; got {string.Join(" | ", notes)}.");
    Require(retries.Paused(now.AddMinutes(4)) && !retries.Paused(now.AddMinutes(6)), "The first wait is five minutes.");
    Require(backfill.NextStep().Count == 0, "While the reading waits no meal is asked for, so no step runs for it.");
    RunStep(step, library, photos);
    Require(reader.Calls == 2, "Nor is a meal sent when a step runs.");

    now = now.AddMinutes(6);
    RunStep(step, library, new[] { photos[2], photos[3] });
    Require(reader.Calls == 3 && retries.Paused(now.AddMinutes(9)) && !retries.Paused(now.AddMinutes(11)), $"After the wait one meal is tried, and its failure waits ten minutes; the reader was asked {reader.Calls} times.");
    Require(notes.Count == 1, "The longer wait writes no new line.");

    now = now.AddMinutes(11);
    reader.Then(() => MealRead.Of(MealReading.Of(JsonNode.Parse(Succeeded)!.AsObject(), "abc")));
    RunStep(step, library, new[] { photos[3] });
    Require(library.Scalar("SELECT reading FROM meals WHERE id = $id;", ("$id", meals[3])) as string == "done" && !retries.Paused(now) && retries.Pauses == 0, "A reading that succeeds ends the waiting.");

    var unreachable = new ScriptedMealReader(() => MealRead.Unable("Minnex Node cannot be reached."));
    var apart = new MealRetries();
    var without = new RecognizeMealStageExecutor(library.DatabasePath, unreachable, Vocabularies(), () => now, apart, notes.Add);
    library.Execute("UPDATE meals SET tries = 0, next_try_at = NULL WHERE reading = 'pending';");
    RunStep(without, library, photos);
    Require(unreachable.Calls == 1 && apart.Paused(now.AddMinutes(4)) && library.Scalar("SELECT COUNT(*) FROM meals WHERE tries > 0;") is 0L, "A reader that cannot be asked stops the step at once, and no meal counts a try.");
  }

  /// <summary>
  /// Photos that Decide() would bounce as not_ready (missing capture profile, missing fingerprint, or kept out) are not
  /// picked by MealBackfill.NextStep(), and the backfill query walks idx_mi_captured_at without a temp B-tree sort.
  /// </summary>
  private static async Task UnreadyAndKeptOutPhotosAreSkippedByNextStepAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('food.analyse', 'true', 'c', '2024-06-01T13:00:00Z');");

    var (noProfile, _) = library.AddItem("np", "2024/06/np.jpg", "2024-06-01T12:04:00");
    var (noPrint, _) = library.AddItem("nfp", "2024/06/nfp.jpg", "2024-06-01T12:03:00");
    var (keptOut, _) = library.AddItem("ko", "2024/06/ko.jpg", "2024-06-01T12:02:00");
    var (ready, _) = library.AddItem("ok", "2024/06/ok.jpg", "2024-06-01T12:01:00");

    SeedBasicFoodInputs(library, noProfile, withProfile: false, withFingerprint: true);
    SeedBasicFoodInputs(library, noPrint, withProfile: true, withFingerprint: false);
    SeedBasicFoodInputs(library, keptOut, withProfile: true, withFingerprint: true);
    library.Execute("INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ($id, 'photo', '2024-06-01T13:00:00Z');", ("$id", keptOut));
    SeedBasicFoodInputs(library, ready, withProfile: true, withFingerprint: true);
    library.MarkAllChecked();
    var (uncheckedReady, _) = library.AddItem("ok_unchecked", "2024/06/ok_unchecked.jpg", "2024-06-01T12:00:30");
    SeedBasicFoodInputs(library, uncheckedReady, withProfile: true, withFingerprint: true);

    var backfill = new MealBackfill(library.DatabasePath, new EngineDerivationRequests(library.DatabasePath), _ => { });
    var step = backfill.NextStep();
    Require(step.SequenceEqual(new[] { ready, uncheckedReady }), $"NextStep must skip unready and kept-out photos while accepting unchecked photos when sensitivity is off; got [{string.Join(", ", step)}].");

    using var connection = library.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + MealBackfill.UnlookedPhotosQuery(incrementalOnly: false);
    command.Parameters.AddWithValue("$limit", MealBackfill.PhotosPerStep);
    var plan = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        plan.Add(reader.GetString(3));
      }
    }

    var planText = string.Join(" | ", plan);
    Require(planText.Contains("idx_mi_captured_at", StringComparison.Ordinal) && !planText.Contains("TEMP B-TREE FOR ORDER BY", StringComparison.OrdinalIgnoreCase),
        $"Backfill query must use idx_mi_captured_at without a temp B-tree sort; got: {planText}");

    command.Parameters.Clear();
    command.CommandText = "EXPLAIN QUERY PLAN " + MealBackfill.UnlookedPhotosQuery(incrementalOnly: true);
    command.Parameters.AddWithValue("$since", 0L);
    command.Parameters.AddWithValue("$limit", MealBackfill.PhotosPerStep);
    var incrementalPlan = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        incrementalPlan.Add(reader.GetString(3));
      }
    }

    var incrementalPlanText = string.Join(" | ", incrementalPlan);
    Require(incrementalPlanText.Contains("INTEGER PRIMARY KEY (rowid>?)", StringComparison.Ordinal),
        $"Incremental query must seek by integer primary key ordinal; got: {incrementalPlanText}");
  }

  /// <summary>
  /// A completed pass that leaves the exact same 64 items pending at the same library state must not re-queue them
  /// indefinitely, and resumes once the library state changes.
  /// </summary>
  private static async Task ANoOpStepDoesNotRequeueTheSameItemsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('food.analyse', 'true', 'c', '2024-06-01T13:00:00Z');");

    for (var i = 0; i < MealBackfill.PhotosPerStep; i++)
    {
      var captured = Noon.AddMinutes(-i).ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
      var (id, _) = library.AddItem($"p{i}", $"2024/06/p{i}.jpg", captured);
      SeedBasicFoodInputs(library, id, withProfile: true, withFingerprint: true);
    }

    library.MarkAllChecked();

    var derivations = new EngineDerivationRequests(library.DatabasePath);
    var backfill = new MealBackfill(library.DatabasePath, derivations, _ => { });

    Require(backfill.TryRequestNextStep(), "First pass queues the 64 pending photos.");
    Require(library.Scalar("SELECT COUNT(*) FROM engine_requests WHERE derivation = $name;", ("$name", EngineDerivationRequests.Meals)) is 1L,
        "Exactly one meals derivation request is queued.");

    // Simulate a completed no-op pass: link the request to a completed job without writing any item_food rows.
    library.Execute(
        "INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, created_at) VALUES ('job_meals_noop', 'enrichment', 'Updating 64 photos', 'completed', '[]', '{}', '{}', '2024-06-01T13:00:00Z');");
    library.Execute(
        "UPDATE engine_requests SET job_id = 'job_meals_noop' WHERE derivation = $name;",
        ("$name", EngineDerivationRequests.Meals));

    Require(!backfill.TryRequestNextStep(), "Second pass with the same 64 items must not re-queue.");
    Require(!backfill.TryRequestNextStep(), "Third pass must stay idle and not reset lastStep.");
    Require(!backfill.TryRequestNextStep(), "Fourth pass must stay idle and not loop.");
    Require(library.Scalar("SELECT COUNT(*) FROM engine_requests WHERE derivation = $name;", ("$name", EngineDerivationRequests.Meals)) is 1L,
        "Still only one meals derivation request was ever queued.");

    // Negative control: a library state change lifts suppression so newly eligible work is picked up.
    var (added, _) = library.AddItem("p_new", "2024/06/p_new.jpg", Noon.AddMinutes(5).ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
    SeedBasicFoodInputs(library, added, withProfile: true, withFingerprint: true);
    library.MarkAllChecked();
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('apple.hidden', '\"show\"', 'c2', '2024-06-01T13:05:00Z');");
    Require(backfill.TryRequestNextStep(), "After library state changes, backfill resumes and queues the next step.");
    Require(library.Scalar("SELECT COUNT(*) FROM engine_requests WHERE derivation = $name;", ("$name", EngineDerivationRequests.Meals)) is 2L,
        "A second meals derivation request is queued once the library state changes.");
  }

  private static void SeedBasicFoodInputs(LibraryViewTestLibrary library, string itemId, bool withProfile, bool withFingerprint)
  {
    var revisionId = library.RevisionOf(itemId);
    library.Execute(
        """
        INSERT INTO effective_values (minnex_item_id, captured_at_local, captured_at_precision, captured_at_source, canonical_chosen_by, shown_file_count, provenance, signature, fused_at)
        VALUES ($id, '2024-06-01T12:00:00', 'datetime', 'camera', 'score', 1, jsonb('{}'), 'sig', '2024-06-01T13:00:00Z');
        """,
        ("$id", itemId));
    library.Execute(
        """
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
        VALUES ($id, 'm', 'v', 'p', 'photo', 1.0, 0.5, '{}', $rev, 1, '2024-06-01T13:00:00Z');
        """,
        ("$id", itemId), ("$rev", revisionId));
    if (withProfile)
    {
      library.Execute(
          """
          INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, origin_kind, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
          VALUES ($rev, 1, 1, 'jpeg', 'photo', 'camera', 0, 'k', 'other', jsonb(json_object()), jsonb(json_object()), '2024-06-01T13:00:00Z');
          """,
          ("$rev", revisionId));
    }

    if (withFingerprint)
    {
      var hex = revisionId.PadRight(64, '0')[..64];
      library.Execute(
          """
          INSERT INTO fingerprints (revision_id, content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, hashed_at)
          VALUES ($rev, zeroblob(32), $hex, 0, 'complete', 1, '2024-06-01T13:00:00Z');
          """,
          ("$rev", revisionId), ("$hex", hex));
    }
  }

  /// <summary>Meals that wait for their reading, one photo each with a large preview on disk, a day apart, the newest first.</summary>
  private static (string[] Photos, string[] Meals) SeedWaitingMeals(LibraryViewTestLibrary library, int count)
  {
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('food.analyse', 'true', 'c', '2024-06-01T13:00:00Z');");
    var photos = new string[count];
    var meals = new string[count];
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    foreach (var index in Enumerable.Range(0, count))
    {
      var at = Noon.AddDays(-index);
      var (photo, _) = library.AddItem($"meal{index}", $"2024/meal{index}.jpg", at.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
      var preview = (string)library.Scalar("SELECT file_path FROM thumbnail_artifacts WHERE revision_id = $revision AND size_tier = 'large';", ("$revision", library.RevisionOf(photo)))!;
      AiTestSupport.WriteTier(Path.GetDirectoryName(preview)!, Path.GetFileName(preview));
      photos[index] = photo;
      meals[index] = MealStore.Join(command, Photo(photo, at, null, null), false, at);
      library.Execute("INSERT INTO item_food (minnex_item_id, meal_id, file_sha256, taken_at, looked_at) VALUES ($id, $meal, $hash, $at, $at);", ("$id", photo), ("$meal", meals[index]), ("$hash", new string('c', 64)), ("$at", MealStore.Utc(at)));
    }

    library.MarkAllChecked();
    return (photos, meals);
  }

  /// <summary>Runs the food step over the photos and writes what it decided, as the engine does.</summary>
  private static IReadOnlyList<StageItemResult> RunStep(RecognizeMealStageExecutor step, LibraryViewTestLibrary library, IReadOnlyList<string> photos)
  {
    using var lane = step.OpenLane(new StageLaneContext(library.DatabasePath, "job_food", "subtask_food", step.StageId, PipelineExecutionClass.StreamingItemWorker, AiTestSupport.NoJobParams, 0, (_, _) => { }));
    var commit = lane.ExecuteBatch(photos.Select((id, index) => new PipelineWorkItem($"item_{id}", index, null, null, id)).ToArray(), CancellationToken.None);
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();
    return results;
  }

  private static ImageReadingVocabularies Vocabularies() => new(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);

  /// <summary>A reader that answers each call with the next of its answers, and the last one from then on.</summary>
  private sealed class ScriptedMealReader(params Func<MealRead>[] answers) : IMealReader
  {
    private Func<MealRead>[] answers = answers;
    private int next;

    public int Calls { get; private set; }

    /// <summary>From now on every call gets this answer.</summary>
    public void Then(Func<MealRead> answer)
    {
      answers = new[] { answer };
      next = 0;
    }

    public Task<MealRead> ReadAsync(IReadOnlyList<byte[]> jpegs, DateTimeOffset takenAt, string batchKey, CancellationToken cancellationToken)
    {
      Calls++;
      return Task.FromResult(answers[Math.Min(next++, answers.Length - 1)]());
    }
  }

  /// <summary>
  /// A server on a named pipe (Windows) or a Unix socket, as Minnex Node listens: it takes a job and answers the job's
  /// end at the first look.
  /// </summary>
  private sealed class NodeStandIn : IAsyncDisposable
  {
    private readonly WebApplication app;
    private readonly string? socketFile;

    private NodeStandIn(WebApplication app, NodeEndpoint endpoint, string? socketFile)
    {
      this.app = app;
      Endpoint = endpoint;
      this.socketFile = socketFile;
    }

    public NodeEndpoint Endpoint { get; }

    /// <summary>The status and body of the answer to <c>POST /v1/jobs</c>.</summary>
    public (int Status, string Body) Created { get; set; } = (202, WaitingJob);

    /// <summary>The body of the answer to <c>GET /v1/jobs/{id}</c>.</summary>
    public string Ended { get; set; } = WaitingJob;

    /// <summary>The bodies of the jobs asked for.</summary>
    public List<string> Requests { get; } = new();

    /// <summary>Where a Node of this test would listen; nothing listens there until one starts.</summary>
    public static NodeEndpoint NewEndpoint() => NodeEndpoint.ForSocket(OperatingSystem.IsWindows()
        ? $@"\\.\pipe\minnex-photos-meal-tests-{Guid.NewGuid():N}"
        : Path.Combine(Path.GetTempPath(), $"minnex-photos-meal-tests-{Guid.NewGuid():N}.sock"));

    public static async Task<NodeStandIn> StartAsync()
    {
      var endpoint = NewEndpoint();
      var builder = WebApplication.CreateBuilder();
      builder.Logging.ClearProviders();
      builder.WebHost.ConfigureKestrel(options =>
      {
        if (OperatingSystem.IsWindows())
        {
          options.ListenNamedPipe(endpoint.Socket![@"\\.\pipe\".Length..]);
        }
        else
        {
          options.ListenUnixSocket(endpoint.Socket!);
        }
      });
      var app = builder.Build();
      var node = new NodeStandIn(app, endpoint, OperatingSystem.IsWindows() ? null : endpoint.Socket);
      app.MapPost("/v1/jobs", async (HttpRequest request) =>
      {
        using var body = new StreamReader(request.Body);
        node.Requests.Add(await body.ReadToEndAsync());
        return Results.Text(node.Created.Body, "application/json; charset=utf-8", statusCode: node.Created.Status);
      });
      app.MapGet("/v1/jobs/{id}", (string id) => Results.Text(node.Ended, "application/json; charset=utf-8", statusCode: 200));
      await app.StartAsync();
      return node;
    }

    public async ValueTask DisposeAsync()
    {
      await app.DisposeAsync();
      if (socketFile is not null && File.Exists(socketFile))
      {
        File.Delete(socketFile);
      }
    }
  }

  private static void SetOutOfSight(LibraryViewTestLibrary library, string id, int value)
  {
    if (value != 0)
    {
      library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2024-06-01T13:00:00Z');");
    }

    library.Execute("""
        INSERT INTO item_sensitivity (minnex_item_id, assessed, state, policy_id, faces, detector, out_of_sight, assessed_at)
        VALUES ($id, 1, 'not_sensitive', 'p', 'pending', 'pending', $value, '2024-06-01T13:00:00Z')
        ON CONFLICT (minnex_item_id) DO UPDATE SET out_of_sight = $value;
        """, ("$id", id), ("$value", value));
  }

  private static MealPhoto Photo(string id, DateTimeOffset at, double? latitude, double? longitude) => new(id, at, 120, latitude, longitude, new string('c', 64));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
