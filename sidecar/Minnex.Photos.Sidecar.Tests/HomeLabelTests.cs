using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static GeodataTestSupport;

/// <summary>
/// A person's home, cabin or other place labels the photos taken there in its period, and only those: the photo view
/// and the day captions say "At Anna’s place" after every add, change and removal of the place or of its period, and
/// undo puts the earlier labels back. Each change runs through the engine's own derivations (the dispatcher, the
/// scheduler and the place and story stages), which reach only the photos at the place before the change and those
/// within reach of it in its period after it, never the whole library.
/// </summary>
internal static class HomeLabelTests
{
  private const string AtAnnas = "At Anna’s place";

  private static (double Lat, double Lon) Town => GeodataTests.Town;
  private static (double Lat, double Lon) Suburb => GeodataTests.Suburb;
  private static (double Lat, double Lon) Farmland => GeodataTests.Farmland;
  private static (double Lat, double Lon) Hillside => GeodataTests.Hillside;

  public static void Run()
  {
    AHomeRelabelsThePhotosTakenThereInItsPeriodOnly();
    ACabinAndAnOtherPlaceLabelTheirPhotosToo();
    AHomeWithoutAPositionLabelsNoPhotoUntilItIsPlaced();
    AChangeOfTheUsersOwnHomeReachesTheDaysOfItsPeriods();
    TheUsersOwnHomeOverAllTimeFindsTheTripsInOnePassOverTheLibrary();
    RenamingHidingOrRemovingAHomesPersonRetellsTheDaysTakenThere();
    MergingAPersonWithHomesLearnsThePeopleOverTheLibrary();
    ALibraryWhoseCaptionsWereMadeBeforeTheyToldWhosePlaceTellsItOnce();
  }

  private static void AHomeRelabelsThePhotosTakenThereInItsPeriodOnly()
  {
    using var engine = new HomeLabelEngine();
    var anna = engine.Library.Person("Anna Berg");
    var townIn = engine.Photo(Stamp(2021, 5, 17), Town);
    var townOut = engine.Photo(Stamp(2019, 5, 18), North(Town.Lat, Town.Lon, 30));
    var farmIn = engine.Photo(Stamp(2021, 6, 1), Farmland);
    var farmOut = engine.Photo(Stamp(2019, 3, 2), Farmland);
    var far = engine.Photo(Stamp(2021, 6, 2), Hillside);
    engine.Imported();
    var photos = new[] { townIn, townOut, farmIn, farmOut, far };
    engine.Expect(photos, [], "Before any home, no photo is at someone's place");

    // A home for a period labels the photo taken there in the period, not the one taken there before it, nor one
    // taken elsewhere in the period.
    var added = engine.Apply("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01", to = "2022-12" }, [anna]);
    var home = added.Result.Created["homeId"]!.GetValue<string>();
    engine.Expect(photos, [townIn], "A home labels the photo taken there in its period");
    Require(added.Seeds.SequenceEqual([townIn]), $"Adding the home works on the photos taken there in its period only, never the whole library; got {string.Join(", ", added.Seeds)}.");
    Require(added.Jobs.All(job => !job.WholeLibrary) && added.Jobs.Any(job => job.Name == "Updating 1 photo after your change"), $"Activity shows the work as a change of one photo: {string.Join(", ", added.Jobs.Select(job => job.Name))}.");

    // A changed period: the photo of the old period leaves it, the photo of the new one joins it.
    var period = engine.Apply("homes.update", new { from = "2018-01", to = "2019-12" }, [home]);
    engine.Expect(photos, [townOut], "A changed period moves the label to the photo taken there in the new period");
    Require(period.Seeds.Order(StringComparer.Ordinal).SequenceEqual(new[] { townIn, townOut }.Order(StringComparer.Ordinal)), $"A changed period works on the photos taken there in the old and the new period; got {string.Join(", ", period.Seeds)}.");

    // A changed address: the photo at the old address leaves it, the photo at the new address in the period joins it.
    var moved = engine.Apply("homes.update", new { location = new { lat = Farmland.Lat, lon = Farmland.Lon } }, [home]);
    engine.Expect(photos, [farmOut], "A changed address moves the label to the photo taken at the new address in the period");
    Require(moved.Seeds.Contains(townOut) && moved.Seeds.Contains(farmOut) && !moved.Seeds.Contains(far) && !moved.Seeds.Contains(farmIn), $"A changed address works on the photos at the old and the new address in the period; got {string.Join(", ", moved.Seeds)}.");

    // A removed home labels nothing.
    var removed = engine.Apply("homes.remove", null, [home]);
    engine.Expect(photos, [], "A removed home labels no photo");
    Require(removed.Seeds.SequenceEqual([farmOut]), $"Removing the home works on the photos that were at it; got {string.Join(", ", removed.Seeds)}.");

    // Undo puts back each earlier label, the newest change first.
    engine.Undo(removed);
    engine.Expect(photos, [farmOut], "Undoing the removal puts the label back");
    engine.Undo(moved);
    engine.Expect(photos, [townOut], "Undoing the new address puts the label back at the old address");
    engine.Undo(period);
    engine.Expect(photos, [townIn], "Undoing the new period puts the label back on the photo of the old period");
    engine.Undo(added);
    engine.Expect(photos, [], "Undoing the home takes its label away");
  }

  private static void ACabinAndAnOtherPlaceLabelTheirPhotosToo()
  {
    using var engine = new HomeLabelEngine();
    var ben = engine.Library.Person("Ben Dahl");
    var atCabin = engine.Photo(Stamp(2021, 7, 10), Hillside);
    var beforeCabin = engine.Photo(Stamp(2020, 7, 10), Hillside);
    var onBoat = engine.Photo(Stamp(2022, 8, 1), Suburb);
    engine.Imported();
    var photos = new[] { atCabin, beforeCabin, onBoat };

    var cabin = engine.Apply("homes.add", new { kind = "cabin", location = new { lat = Hillside.Lat, lon = Hillside.Lon }, from = "2021-01" }, [ben]);
    engine.Expect(photos, [atCabin], "A cabin labels the photos taken there since it was theirs", "At Ben’s cabin");
    var boat = engine.Apply("homes.add", new { kind = "other", label = "boat", location = new { lat = Suburb.Lat, lon = Suburb.Lon }, from = "2022-01", to = "2022-12" }, [ben]);
    Require(engine.Label(onBoat) == "At Ben’s boat" && engine.DayWhere(onBoat) == "At Ben’s boat", $"Another place labels its photos by its name: {engine.Label(onBoat)} / {engine.DayWhere(onBoat)}.");
    engine.Apply("homes.update", new { from = "2020-01" }, [cabin.Result.Created["homeId"]!.GetValue<string>()]);
    engine.Expect([atCabin, beforeCabin], [atCabin, beforeCabin], "A cabin's earlier start labels the photos of the earlier years too", "At Ben’s cabin");
    engine.Undo(boat);
    Require(engine.Label(onBoat) is null && engine.DayWhere(onBoat) != "At Ben’s boat", "Undoing the other place takes its label away.");
  }

  /// <summary>
  /// A home saved without a position (a typed address that was never found on the map) is at no position, so it labels
  /// no photo and makes no work; once it is placed, the photos taken there in its period say whose place it is.
  /// </summary>
  private static void AHomeWithoutAPositionLabelsNoPhotoUntilItIsPlaced()
  {
    using var engine = new HomeLabelEngine();
    var anna = engine.Library.Person("Anna Berg");
    var inPeriod = engine.Photo(Stamp(2015, 4, 12), Town);
    var after = engine.Photo(Stamp(2017, 4, 12), Town);
    engine.Imported();
    var photos = new[] { inPeriod, after };

    var typed = engine.Apply("homes.add", new { kind = "home", label = "Storgata 5", from = "2014-05", to = "2016-08" }, [anna]);
    engine.Expect(photos, [], "A home without a position labels no photo");
    Require(typed.Seeds.Count == 0 && typed.Jobs.Count == 0, "A home without a position has no photo within reach, so no work runs for it.");
    var report = IntentDerivationEndpoints.Read(engine.Library.Path, typed.Result.ChangeSetId!)!;
    Require(
        report["derivations"]!.AsArray().Single(node => node!["derivation"]!.GetValue<string>() == "whose_place")!["reason"]!.GetValue<string>() == "No photo lies within reach of the places that changed.",
        "The change says why nothing ran.");

    engine.Apply("homes.update", new { location = new { lat = Town.Lat, lon = Town.Lon } }, [typed.Result.Created["homeId"]!.GetValue<string>()]);
    engine.Expect(photos, [inPeriod], "Once placed, the home labels the photo taken there in its period");
  }

  /// <summary>
  /// The user's own home also decides the trips and the school holidays of every day in its period, wherever its photos
  /// were taken: a change of it works out whose place for the photos taken at it in its period, finds the trips again
  /// in one pass over the library, and makes the days of those photos and the days whose trips or special days changed.
  /// </summary>
  private static void AChangeOfTheUsersOwnHomeReachesTheDaysOfItsPeriods()
  {
    using var engine = new HomeLabelEngine();
    var anna = engine.Library.Person("Anna Berg");
    engine.Library.Run("people.setMe", targets: [anna], surface: "people_page");
    var home = engine.Photo(Stamp(2021, 5, 17), Town);
    var away = engine.Photo(Stamp(2021, 6, 1), Farmland);
    var before = engine.Photo(Stamp(2019, 3, 2), Farmland);
    engine.Imported();

    var added = engine.Apply("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01", to = "2022-12" }, [anna]);
    Require(engine.Label(home) == "At home" && engine.DayWhere(home) == "At home", $"The user's own home is home: {engine.Label(home)} / {engine.DayWhere(home)}.");
    Require(engine.Label(away) is null && !added.Seeds.Contains(before), "A photo taken away from home, or on a day outside the period, is at nobody's place and left alone.");
    RequireUsersHomeWork(added, home, "Adding the user's own home");

    // Undoing the add takes away the home and works on the photo taken there, as adding it did.
    var undone = engine.Undo(added);
    Require(engine.Label(home) is null && engine.DayWhere(home) != "At home", $"Undoing the home takes its label away: {engine.Label(home)} / {engine.DayWhere(home)}.");
    RequireUsersHomeWork(undone, home, "Undoing the user's own home");
  }

  /// <summary>
  /// The user's own home from no known start and still theirs (the home sheet's first answer) decides the trips and the
  /// school holidays of every day of the library: its photos say "At home" after a change of it, as when it is added and
  /// when the add is undone, whose place is worked out and the days are made for the photos taken there only, and the
  /// trips are found again in one pass over the library, never in a pass for each few thousand photos.
  /// </summary>
  private static void TheUsersOwnHomeOverAllTimeFindsTheTripsInOnePassOverTheLibrary()
  {
    using var engine = new HomeLabelEngine();
    var anna = engine.Library.Person("Anna Berg");
    engine.Library.Run("people.setMe", targets: [anna], surface: "people_page");
    var home = engine.Photo(Stamp(2021, 5, 17), Town);
    var away = engine.Photo(Stamp(2021, 6, 1), Farmland);
    var longAgo = engine.Photo(Stamp(2009, 3, 2), Hillside);
    engine.Imported();

    var added = engine.Apply("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon } }, [anna]);
    Require(engine.Label(home) == "At home" && engine.DayWhere(home) == "At home", $"The user's own home is home: {engine.Label(home)} / {engine.DayWhere(home)}.");
    Require(engine.Label(away) is null && engine.Label(longAgo) is null, "The photos taken away from home are at nobody's place.");
    RequireUsersHomeWork(added, home, "Adding the user's own home over all time");

    var undone = engine.Undo(added);
    Require(engine.Label(home) is null && engine.DayWhere(home) != "At home", $"Undoing the home takes its label away: {engine.Label(home)} / {engine.DayWhere(home)}.");
    RequireUsersHomeWork(undone, home, "Undoing the user's own home over all time");
  }

  /// <summary>
  /// A change of the user's own home works out whose place and makes the days for the photo taken at the home only, and
  /// finds the trips again in one pass over the library, seeded with one photo that stands for it.
  /// </summary>
  private static void RequireUsersHomeWork(Applied change, string home, string what)
  {
    string Jobs(IEnumerable<ChangeJob> jobs) => string.Join("; ", jobs.Select(job => $"{job.Name} {string.Join("+", job.Stages)} {job.WholeLibrary} {string.Join(",", job.Seeds)}"));
    var places = change.Jobs.Where(job => job.Stages.Contains("name_places")).ToArray();
    Require(places.Length == 1 && !places[0].WholeLibrary && places[0].Seeds.SequenceEqual([home]), $"{what} works out whose place for the photo taken at the home only: {Jobs(change.Jobs)}.");
    var trips = change.Jobs.Where(job => job.Stages.Contains("find_trips")).ToArray();
    Require(trips.Length == 1 && trips[0].WholeLibrary && trips[0].Seeds.Count == 1, $"{what} finds the trips again in one pass over the library: {Jobs(change.Jobs)}.");
    var days = change.Jobs.Where(job => job.Stages.Contains("summarize_days")).ToArray();
    Require(days.Length == 1 && !days[0].WholeLibrary && days[0].Seeds.SequenceEqual([home]), $"{what} makes the days of the photo taken at the home: {Jobs(change.Jobs)}.");
  }

  /// <summary>
  /// A home's label names its person, so their days say whose place it was again when the person is renamed, hidden,
  /// shown again or removed, also for the photos taken there that do not show them; a hidden person's name is never told.
  /// </summary>
  private static void RenamingHidingOrRemovingAHomesPersonRetellsTheDaysTakenThere()
  {
    using var engine = new HomeLabelEngine();
    var anna = engine.Library.Person("Anna Berg");
    var atHome = engine.Photo(Stamp(2021, 5, 17), Town);
    var elsewhere = engine.Photo(Stamp(2021, 6, 2), Hillside);
    engine.Imported();
    var photos = new[] { atHome, elsewhere };
    engine.Apply("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01", to = "2022-12" }, [anna]);
    engine.Expect(photos, [atHome], "A home labels the photo taken there in its period");

    var renamed = engine.Apply("people.update", new { name = "Cora Lund" }, [anna]);
    engine.Expect(photos, [atHome], "A renamed person's home says their new name", "At Cora’s place");
    var retold = renamed.Jobs.Where(job => !job.WholeLibrary).ToArray();
    Require(retold.Length == 1 && retold[0].Seeds.SequenceEqual([atHome]), $"The rename tells again the days of the photo taken at the home only: {string.Join("; ", renamed.Jobs.Select(job => $"{job.Name} {job.WholeLibrary} {string.Join(",", job.Seeds)}"))}.");

    engine.Apply("setPersonHidden", new { hidden = true }, [anna]);
    engine.Expect(photos, [atHome], "A hidden person's home never names them", "At someone’s place");
    engine.Apply("setPersonHidden", new { hidden = false }, [anna]);
    engine.Expect(photos, [atHome], "A person shown again is named again", "At Cora’s place");

    engine.Apply("people.remove", null, [anna]);
    engine.Expect(photos, [atHome], "A removed person's home names nobody", "At someone’s place");
  }

  /// <summary>
  /// A merge of a person who has homes moves them to the person they are merged into: the people are learnt again over
  /// the library, as for a merge without homes (an old home where no photo was taken works on no photo, and never keeps
  /// the merge from its work), and the photos taken at the homes say whose place it is by the person's new name.
  /// </summary>
  private static void MergingAPersonWithHomesLearnsThePeopleOverTheLibrary()
  {
    using var engine = new HomeLabelEngine();
    var anna = engine.Library.Person("Anna Berg");
    var dag = engine.Library.Person("Dag Moe");
    var atHome = engine.Photo(Stamp(2021, 5, 17), Town);
    var elsewhere = engine.Photo(Stamp(2021, 6, 2), Hillside);
    engine.Imported();
    var photos = new[] { atHome, elsewhere };
    engine.Apply("homes.add", new { kind = "home", location = new { lat = Farmland.Lat, lon = Farmland.Lon }, from = "1935-01", to = "2000-12" }, [anna]);
    engine.Apply("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01", to = "2022-12" }, [anna]);
    engine.Expect(photos, [atHome], "A home labels the photo taken there in its period");

    var merged = engine.Apply("people.merge", new { intoPersonId = dag }, [anna]);
    var names = merged.Derivation(engine, "names");
    Require(names.State == "queued" && names.Reason is null, $"A merge with homes learns the people again: {names.State} {names.Reason}.");
    Require(merged.Jobs.Any(job => job.WholeLibrary), $"A merge with homes learns the people over the library, as a merge without homes does: {string.Join("; ", merged.Jobs.Select(job => $"{job.Name} {job.WholeLibrary}"))}.");
    engine.Expect(photos, [atHome], "The photo taken at a merged person's home says the name they were merged into", "At Dag’s place");
  }

  /// <summary>
  /// A library whose day captions were made before they told whose place the photos were taken at makes the days of the
  /// photos taken at homes and workplaces again once, at the start, and no others.
  /// </summary>
  private static void ALibraryWhoseCaptionsWereMadeBeforeTheyToldWhosePlaceTellsItOnce()
  {
    using var engine = new HomeLabelEngine();
    var anna = engine.Library.Person("Anna Berg");
    var atHome = engine.Photo(Stamp(2021, 5, 17), Town);
    var elsewhere = engine.Photo(Stamp(2021, 6, 2), Hillside);
    engine.Imported();
    engine.Apply("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01", to = "2022-12" }, [anna]);
    StoryRules.RequestStale(engine.Library.Path, engine.Requests);
    engine.Drain();

    // The caption the older rules stored names no place; the timeline reads it again after a pass of the days.
    var day = engine.Library.Scalar<string>("SELECT date FROM item_days WHERE minnex_item_id = $id;", ("$id", atHome));
    engine.Library.Execute("UPDATE day_summaries SET caption = '[]' WHERE date = $day;", ("$day", day));
    engine.Library.Execute("UPDATE story_sweep_versions SET version = version + 1 WHERE stage_id = 'summarize_days';");
    engine.Library.Execute("UPDATE story_rules SET version = 3;");
    Require(engine.DayWhere(atHome) is null, "The older caption tells no place.");

    var before = engine.Library.Rows("SELECT id FROM jobs;").ToHashSet(StringComparer.Ordinal);
    StoryRules.RequestStale(engine.Library.Path, engine.Requests);
    Require(
        engine.Library.Scalar<string>("SELECT minnex_item_ids FROM engine_requests WHERE derivation = $derivation;", ("$derivation", EngineDerivationRequests.StoryRules)) == JsonSerializer.Serialize(new[] { atHome }),
        "The start asks for the days of the photos taken at homes again, and no others.");
    engine.Drain();
    Require(engine.DayWhere(atHome) == AtAnnas, $"The day of the photo taken at the home says whose place it was: {engine.DayWhere(atHome)}.");
    Require(engine.Library.Rows("SELECT id FROM jobs;").Count(id => !before.Contains(id)) == 1, "The days are made again in one job.");
    StoryRules.RequestStale(engine.Library.Path, engine.Requests);
    Require(!engine.Requests.AnyPending && engine.Library.Scalar<long>("SELECT COUNT(*) FROM engine_requests;") == 0, "A start that finds the rules made the days asks for nothing more.");
    Require(engine.Label(elsewhere) is null, "The photo taken elsewhere stays at nobody's place.");
  }

  private static string Stamp(int year, int month, int day) =>
      new DateTime(year, month, day, 14, 0, 0).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>
  /// A job a change made: its name, its stages, whether it works over the whole library (over every photo, or seeded with
  /// one that stands for the library), and the photos it was seeded with.
  /// </summary>
  private sealed record ChangeJob(string Id, string Name, IReadOnlyList<string> Stages, bool WholeLibrary, IReadOnlyList<string> Seeds);

  /// <summary>An applied change: the command's result, the jobs it made and the photos they were seeded with.</summary>
  private sealed record Applied(IntentCommandResult Result, IReadOnlyList<ChangeJob> Jobs, IReadOnlyList<string> Seeds)
  {
    /// <summary>The state and reason the change's report gives one of its derivations.</summary>
    public (string State, string? Reason) Derivation(HomeLabelEngine engine, string derivation)
    {
      var node = IntentDerivationEndpoints.Read(engine.Library.Path, Result.ChangeSetId!)!["derivations"]!.AsArray().Single(entry => entry!["derivation"]!.GetValue<string>() == derivation)!;
      return (node["state"]!.GetValue<string>(), node["reason"]?.GetValue<string>());
    }
  }

  /// <summary>
  /// A places library with the engine's derivations of the owner's changes as the engine wires them: the dispatcher with
  /// the engine's requests (the follow-ups of changes about people), a scheduler with the place and story stages, and
  /// the reads the photo view and the day captions use.
  /// </summary>
  private sealed class HomeLabelEngine : IDisposable
  {
    private readonly IntentDerivationDispatcher dispatcher;
    private readonly PipelineSchedulerService scheduler;
    private readonly TimelineChapters chapters;
    private readonly SummarizeDaysStageExecutor days;
    private readonly FindTripsStageExecutor trips;
    private readonly List<string> photos = [];
    private DateTimeOffset clock = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    public HomeLabelEngine()
    {
      Library = new PlacesTestLibrary();
      Library.Execute("UPDATE jobs SET state = 'completed' WHERE id = 'job_places';");
      Library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ($key, '\"NO\"', 'change_test', '2026-01-01T00:00:00Z');", ("$key", IntentSettings.HomeCountry));
      var facts = new LibraryStoryFacts();
      days = new SummarizeDaysStageExecutor(facts);
      trips = new FindTripsStageExecutor(facts);
      var registry = PipelineReferenceStages.CreateProductionRegistry();
      Requests = new EngineDerivationRequests(Library.Path);

      // Every pass is a second later, so the engine's requests gathered on one pass are taken on the next.
      dispatcher = new IntentDerivationDispatcher(
          Library.Path,
          Library.Intent,
          new PipelineJobCreationService(Library.Path, registry) { WriteTurn = WriteTurnPriority.Interactive },
          registry,
          () => { },
          Library.Changes,
          utcNow: () => clock = clock.AddSeconds(1),
          engineRequests: Requests);
      scheduler = new PipelineSchedulerService(Library.Path, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { Library.NamePlaces, trips, days }));
      chapters = new TimelineChapters(Library.Path, facts) { ReloadPause = TimeSpan.Zero, ReloadWait = TimeSpan.FromSeconds(30) };
    }

    public PlacesTestLibrary Library { get; }

    /// <summary>The engine's own requests for derivations, which the dispatcher runs.</summary>
    public EngineDerivationRequests Requests { get; }

    public string Photo(string takenAt, (double Lat, double Lon) at)
    {
      var id = Library.AddItem(takenAt, at.Lat, at.Lon);
      photos.Add(id);
      return id;
    }

    /// <summary>
    /// What an import leaves: every photo named, with its trips and days, and the work of the changes made so far (the
    /// people) ended, whether its steps could run here or not.
    /// </summary>
    public void Imported()
    {
      Library.Name([.. photos]);
      var all = PlacesTestLibrary.WorkItems(photos);
      var parameters = JsonSerializer.SerializeToElement(new { });
      PipelineEngineTestSupport.RunLaneBatch(trips, Library.Path, "job_places", "subtask_trips", trips.StageId, all, parameters);
      PipelineEngineTestSupport.RunLaneBatch(days, Library.Path, "job_places", "subtask_days", days.StageId, all, parameters);
      Drain();
    }

    /// <summary>Runs the engine's work for the changes made so far, and the work it asks for after them, to its end.</summary>
    public void Drain()
    {
      for (var turn = 0; ; turn++)
      {
        dispatcher.RunPass();
        if (Library.Scalar<long>("SELECT COUNT(*) FROM intent_derivation_runs WHERE state = 'running';") == 0
            && !Requests.AnyPending
            && Library.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled');") == 0)
        {
          return;
        }

        Require(turn < 40, "The engine's work for the changes did not end.");
        scheduler.Tick();
      }
    }

    /// <summary>Runs an intent command and the engine's work it makes to its end.</summary>
    public Applied Apply(string command, object? payload, string[] targets)
    {
      var result = Library.Run(command, payload, targets, surface: "person_page");
      return Settle(result);
    }

    public Applied Undo(Applied change) => Settle(Library.Run("undo", new { changeSetId = change.Result.ChangeSetId }, surface: "person_page"));

    private Applied Settle(IntentCommandResult result)
    {
      var before = Library.Rows("SELECT id FROM jobs;").ToHashSet(StringComparer.Ordinal);
      Drain();

      var jobs = Library.Rows("SELECT id, name, COALESCE(json_extract(job_params, '$.work.wholeLibrary'), 0) OR COALESCE(json_extract(job_params, '$.work.marker'), 0) FROM jobs ORDER BY created_at, id;")
          .Select(row => row.Split('|'))
          .Where(row => !before.Contains(row[0]))
          .Select(row => new ChangeJob(
              row[0],
              row[1],
              Library.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $job ORDER BY stage_id;", ("$job", row[0])),
              row[2] == "1",
              Library.Rows("SELECT DISTINCT i.minnex_item_id FROM job_subtask_items AS i JOIN job_subtasks AS s ON s.id = i.subtask_id WHERE s.job_id = $job ORDER BY i.minnex_item_id;", ("$job", row[0]))))
          .ToArray();
      // The steps this engine has (whose place, the days and trips) complete; the others (learning the people, the
      // sensitivity and the scores) fail here for want of their models.
      var steps = Library.Rows(
          "SELECT j.name || ' ' || s.stage_id || ' ' || s.state FROM job_subtasks AS s JOIN jobs AS j ON j.id = s.job_id WHERE s.job_id IN (SELECT value FROM json_each($jobs)) AND s.stage_id IN ('name_places', 'summarize_days', 'find_trips') ORDER BY j.created_at, s.stage_id;",
          ("$jobs", JsonSerializer.Serialize(jobs.Select(job => job.Id))));
      Require(steps.All(step => step.EndsWith(" completed", StringComparison.Ordinal)), $"Every step of the change completed: {string.Join(", ", steps)}.");
      var seeds = Library.Rows("SELECT DISTINCT i.minnex_item_id FROM job_subtask_items AS i JOIN job_subtasks AS s ON s.id = i.subtask_id WHERE s.job_id IN (SELECT value FROM json_each($jobs)) ORDER BY i.minnex_item_id;", ("$jobs", JsonSerializer.Serialize(jobs.Select(job => job.Id))));
      return new Applied(result, jobs, seeds);
    }

    /// <summary>The first "At" line of the photo view's place details, as the photo view reads it.</summary>
    public string? Label(string photo)
    {
      using var connection = Library.Open();
      using var stream = new MemoryStream();
      using (var writer = new Utf8JsonWriter(stream))
      {
        new PlaceDetailPart().Write(writer, connection, photo, CancellationToken.None);
      }

      var at = JsonNode.Parse(stream.ToArray())!["atPlaces"]?.AsArray();
      return at is { Count: > 0 } ? at[0]!["label"]!.GetValue<string>() : null;
    }

    /// <summary>The place word of the caption of the photo's day, as the day captions read it.</summary>
    public string? DayWhere(string photo)
    {
      var day = Library.Scalar<string>("SELECT date FROM item_days WHERE minnex_item_id = $id;", ("$id", photo));
      var members = photos.Select(Library.Ordinal).ToArray();
      while (chapters.Loading is { } loading)
      {
        loading.GetAwaiter().GetResult();
      }

      var answer = chapters.Query(members, options: new TimelineChapterOptions(OnlyOpen: true, CaptionDays: [day]));
      var caption = answer["chapters"]!.AsArray().SelectMany(chapter => chapter!["captions"]!.AsArray()).Single(entry => entry!["date"]!.GetValue<string>() == day)!;
      return caption["bits"]!.AsArray().FirstOrDefault(bit => bit!["kind"]!.GetValue<string>() == "where")?["text"]?.GetValue<string>();
    }

    /// <summary>Requires the photos in <paramref name="labelled"/>, and only those of <paramref name="photosToCheck"/>, to say the label in the photo view and in their day's caption.</summary>
    public void Expect(IReadOnlyList<string> photosToCheck, IReadOnlyList<string> labelled, string what, string label = AtAnnas)
    {
      foreach (var photo in photosToCheck)
      {
        var shown = Label(photo);
        var caption = DayWhere(photo);
        if (labelled.Contains(photo))
        {
          Require(shown == label && caption == label, $"{what}: photo {photos.IndexOf(photo)} should say “{label}” in the photo view and its day caption; got “{shown}” and “{caption}”.");
        }
        else
        {
          Require(shown is null && caption?.StartsWith("At ", StringComparison.Ordinal) != true, $"{what}: photo {photos.IndexOf(photo)} should be at nobody's place; got “{shown}” and “{caption}”.");
        }
      }
    }

    public void Dispose()
    {
      scheduler.DisposeAsync().AsTask().GetAwaiter().GetResult();
      Library.Dispose();
    }
  }
}
