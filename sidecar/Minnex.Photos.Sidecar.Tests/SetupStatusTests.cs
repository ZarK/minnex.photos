using System.Text.Json;
using Minnex.Node.Runtime;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using static GeodataTestSupport;

/// <summary>
/// What the engine says it cannot do until a pack is installed: the offline map and the sensitivity check in every
/// state of Minnex Node and its packs, how far the check has come, what checks the photos now, an answer kept and shared
/// for a few seconds, looking again without a restart (reading never starts Node; Check again does), and Check them now.
/// </summary>
internal static class SetupStatusTests
{
  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static readonly NodePacks Nothing = new([]);

  private static string? Fine(string id, string folder) => null;

  private static NodePack Installed(string id) => new(id, "installed", $"/packs/{id}", 0, 0);

  public static async Task RunAsync()
  {
    TheMapNeedsItsPacksOnlyWhenNoneIsThere();
    AMapThatDrawsAsksForNothingMore();
    ArrivingAndDamagedPacksAreToldApart();
    WhileNodeIsAwayNoPackIsSaidToBeMissing();
    PlaceSearchNeedsTheNamesAndTheAddresses();
    TheSensitivityCheckNeedsItsClassifierAndDetector();
    await TheRoutesAnswerWithoutStartingNodeAsync();
    await AnAnswerIsKeptAndSharedAsync();
    await CheckingAgainStartsNodeOnceAsync();
    ThePhotosLeftAreAskedForOnce();
    await ThePhotosLeftWaitForAJobThatChecksThemAsync();
    LookingAgainLoadsTheMapWithoutARestart();
    APackRepairedInItsFolderLoadsAgain();
  }

  private static void TheMapNeedsItsPacksOnlyWhenNoneIsThere()
  {
    var none = SetupNeeds.ForMap(Nothing, Fine);
    Require(none.State == "missing" && none.Commands.Count == 3, "With no pack installed the map needs the world, the detailed map and the assets.");
    Require(none.Commands[0] == "minnex-node packs install map-world-z8" && none.Commands[2] == "minnex-node packs install map-assets", "The commands are the ones of docs/setup-resources.md.");
    Require(none.Packs.Select(pack => pack.Id).SequenceEqual(["map-world-z8", "map-nordics-z15", "map-assets"]), "The map lists the packs it asks for.");

    var noAssets = SetupNeeds.ForMap(new NodePacks([Installed("map-world-z8")]), Fine);
    Require(noAssets.State == "missing" && noAssets.Commands.SequenceEqual(["minnex-node packs install map-assets"]), "An archive without the assets asks for the assets only.");
  }

  private static void AMapThatDrawsAsksForNothingMore()
  {
    var world = SetupNeeds.ForMap(new NodePacks([Installed("map-world-z8"), Installed("map-assets")]), Fine);
    Require(world.State == "ready" && world.Commands.Count == 0, "The world map and the assets draw the map; the detailed map only adds detail.");
    Require(world.Packs.Count == 0, "A map that draws asks for no pack.");
  }

  private static void ArrivingAndDamagedPacksAreToldApart()
  {
    var arriving = new NodePacks(
        [new NodePack("map-world-z8", "installing", null, 50, 200), new NodePack("map-nordics-z15", "installing", null, 5, 100), new NodePack("map-assets", "installing", null, 1, 2)]);
    var installing = SetupNeeds.ForMap(arriving, Fine);
    Require(installing.State == "installing" && installing.Commands.Count == 0, "Packs on their way are told as installing, with no command.");
    Require(installing.Packs[0].BytesDone == 50 && installing.Packs[0].BytesTotal == 200, "The progress of an installing pack is carried.");

    var mixed = SetupNeeds.ForMap(new NodePacks([new NodePack("map-world-z8", "installing", null, 1, 2), Installed("map-assets")]), Fine);
    Require(mixed.State == "missing" && mixed.Commands.SequenceEqual(["minnex-node packs install map-nordics-z15"]), "One pack arriving and another missing is told as missing, for the one to install.");

    var damaged = SetupNeeds.ForMap(new NodePacks([Installed("map-world-z8"), Installed("map-assets")]), (id, _) => id == "map-world-z8" ? "It holds no map archive that can be read." : null);
    Require(damaged.State == "broken" && damaged.Packs[0].Problem is not null && damaged.Commands.SequenceEqual(["minnex-node packs install map-world-z8", "minnex-node packs install map-nordics-z15"]), "A pack with a broken archive is told as broken, and installing it again is the way forward.");

    var waiting = SetupNeeds.ForMap(new NodePacks([new NodePack("map-world-z8", "needs-acceptance", null, 0, 0), Installed("map-assets")]), Fine);
    Require(waiting.Packs[0].State == "needs-acceptance" && waiting.Commands.SequenceEqual(["minnex-node packs install map-nordics-z15"]), "A pack that waits for its licence is told so and not asked for again.");
  }

  private static void WhileNodeIsAwayNoPackIsSaidToBeMissing()
  {
    foreach (var away in new[] { NodePacks.Unreachable(NodePacks.NotRunning), NodePacks.Unreachable(NodePacks.NotAnswering) })
    {
      var map = SetupNeeds.ForMap(away, Fine);
      var places = SetupNeeds.ForPlaces(away, Fine);
      Require(map.State == "unknown" && map.Packs.Count == 0 && map.Commands.Count == 0, "While Node cannot say, the map says so and asks for no pack.");
      Require(places.State == "unknown" && places.Commands.Count == 0, "While Node cannot say, place search asks for no pack.");
    }

    Require(NodePacks.Unreachable(NodePacks.NotAnswering).Problem == "Minnex Node runs but does not answer." && NodePacks.Unreachable(NodePacks.NotRunning).Problem == "Minnex Node is not running."
        && new NodePacks([]).Problem is null, "Why Node cannot say is told in plain words, never with the launcher's paths or ports.");
  }

  private static void PlaceSearchNeedsTheNamesAndTheAddresses()
  {
    var none = SetupNeeds.ForPlaces(Nothing, Fine);
    Require(none.State == "missing" && none.Commands.SequenceEqual(["minnex-node packs install places-no-names", "minnex-node packs install places-no-addresses"]), "Without the registers place search needs both packs.");
    var names = SetupNeeds.ForPlaces(new NodePacks([Installed("places-no-names")]), Fine);
    Require(names.Packs.Single().Id == "places-no-addresses", "With the names there the addresses are still asked for.");
    Require(SetupNeeds.ForPlaces(new NodePacks([Installed("places-no-names"), Installed("places-no-addresses")]), Fine).State == "ready", "Both registers there is ready.");
  }

  private static void TheSensitivityCheckNeedsItsClassifierAndDetector()
  {
    (string, string?) Files(string id) => id == ModelCatalog.SiglipBaseId ? ("ready", null) : ("missing", "A file is missing.");
    var missing = SetupNeeds.ForSensitivity(Nothing, Files);
    Require(missing.State == "missing" && missing.Commands.SequenceEqual([$"minnex-node packs install {ModelCatalog.SensitivityDetectorId}"]), "A detector that is not installed is the one pack to install.");

    var arriving = SetupNeeds.ForSensitivity(new NodePacks([new NodePack(ModelCatalog.SensitivityDetectorId, "installing", null, 10, 40)]), Files);
    Require(arriving.State == "installing" && arriving.Packs.Single(pack => pack.State == "installing").BytesTotal == 40 && arriving.Commands.Count == 0, "A detector arriving is told with its progress.");

    var damaged = SetupNeeds.ForSensitivity(Nothing, id => ("broken", "A file has another checksum."));
    Require(damaged.State == "broken" && damaged.Commands.Count == 2, "Models whose files do not match are told as broken.");

    var ready = SetupNeeds.ForSensitivity(Nothing, id => ("ready", null));
    Require(ready.State == "ready" && ready.Commands.Count == 0, "Both models in place is ready.");
  }

  /// <summary>
  /// A library of five photos: two checked (one without the detector), one the classifier failed on, one waiting for
  /// the detector, one with no row at all; jobs of other work.
  /// </summary>
  private static string WriteLibrary(string folder)
  {
    var path = Path.Combine(folder, "library.sqlite");
    using var connection = new SqliteConnection($"Data Source={path}");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
      CREATE TABLE minnex_items (id TEXT NOT NULL UNIQUE, state TEXT NOT NULL, ordinal INTEGER PRIMARY KEY AUTOINCREMENT, shown_revision_id TEXT);
      CREATE TABLE thumbnail_artifacts (revision_id TEXT NOT NULL, size_tier TEXT NOT NULL, content_sha256 TEXT, UNIQUE (revision_id, size_tier));
      CREATE TABLE sensitivity_detector_readings (minnex_item_id TEXT NOT NULL UNIQUE, state TEXT NOT NULL, problem TEXT, source_revision_id TEXT NOT NULL, source_tier TEXT NOT NULL, source_tier_sha256 TEXT, stage_version INTEGER NOT NULL);
      CREATE TABLE image_embeddings (minnex_item_id TEXT NOT NULL UNIQUE, state TEXT NOT NULL, problem TEXT, source_revision_id TEXT NOT NULL, source_tier TEXT NOT NULL, source_tier_sha256 TEXT, stage_version INTEGER NOT NULL);
      -- Every photo shows a revision named after it, which has its medium tier.
      CREATE TRIGGER minnex_item_shows_a_tier AFTER INSERT ON minnex_items
      BEGIN
        UPDATE minnex_items SET shown_revision_id = new.id WHERE id = new.id;
        INSERT INTO thumbnail_artifacts VALUES (new.id, 'medium', NULL);
      END;
      CREATE TABLE item_sensitivity (minnex_item_id TEXT NOT NULL, assessed INTEGER NOT NULL, not_assessed_reason TEXT, detector TEXT NOT NULL DEFAULT 'read');
      CREATE INDEX idx_item_sensitivity_without_detector ON item_sensitivity(minnex_item_id) WHERE detector = 'not_installed';
      CREATE TABLE library_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
      CREATE TABLE jobs (id TEXT PRIMARY KEY, state TEXT NOT NULL, enabled_stages TEXT NOT NULL);
      INSERT INTO jobs VALUES ('import', 'completed_with_errors', '["assess_sensitivity"]'), ('sweep', 'running', '["find_trips"]');
      INSERT INTO minnex_items (id, state) VALUES ('a', 'active'), ('b', 'active'), ('c', 'active'), ('d', 'active'), ('e', 'active'), ('gone', 'deleted');
      INSERT INTO item_sensitivity VALUES ('a', 1, NULL, 'read'), ('b', 1, NULL, 'not_installed'), ('d', 0, 'fast_path_failed', 'pending'), ('e', 0, 'waiting_for_detector', 'pending'), ('gone', 0, 'waiting_for_fast_path', 'pending');
      """;
    command.ExecuteNonQuery();
    return path;
  }

  private static void Execute(string library, string sql)
  {
    using var connection = new SqliteConnection($"Data Source={library}");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static async Task TheRoutesAnswerWithoutStartingNodeAsync()
  {
    var folder = TempDirectory("setup-status");
    try
    {
      var library = WriteLibrary(folder);
      var packs = Nothing;
      var starts = 0;
      using var geodata = new GeodataService(new GeodataOptions(() => new GeodataFolders(), Path.Combine(folder, "index")));
      var status = new SetupStatus(_ => Task.FromResult(packs), _ => { starts++; return Task.CompletedTask; }, geodata, new ModelRegistry(Path.Combine(folder, "packs")), library, fresh: TimeSpan.Zero);
      var builder = WebApplication.CreateSlimBuilder();
      builder.WebHost.UseUrls("http://127.0.0.1:0");
      builder.Logging.ClearProviders();
      await using var app = builder.Build();
      app.MapSetupEndpoints(status);
      await app.StartAsync();
      using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

      using var first = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/status"));
      var root = first.RootElement;
      Require(root.GetProperty("node").GetProperty("reachable").GetBoolean() && root.GetProperty("node").GetProperty("state").GetString() == "running" && root.GetProperty("map").GetProperty("state").GetString() == "missing", "The status tells the map is missing.");
      var progress = root.GetProperty("sensitivity").GetProperty("progress");
      Require(progress.GetProperty("photos").GetInt32() == 5 && progress.EnumerateObject().Count() == 1, "The status says how many photos the library holds, and nothing else of them.");
      Require(root.GetProperty("sensitivity").GetProperty("need").GetProperty("state").GetString() == "ready"
          && root.GetProperty("sensitivity").GetProperty("need").GetProperty("packs").GetArrayLength() == 0
          && root.GetProperty("sensitivity").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(["need", "progress"]),
          "With sensitivity detection off by default, the status asks for no sensitivity packs.");

      Execute(library, "INSERT OR REPLACE INTO library_settings (key, value) VALUES ('sensitive.enabled', 'true');");
      using var enabledStatus = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/status"));
      var enabledRoot = enabledStatus.RootElement;
      Require(enabledRoot.GetProperty("sensitivity").GetProperty("need").GetProperty("state").GetString() == "missing"
          && enabledRoot.GetProperty("sensitivity").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(["need", "progress"]),
          "Once sensitivity detection is enabled without its models, the sensitivity check is missing its packs.");
      NothingCountsThePhotosLeft(await client.GetStringAsync("/api/app/setup/status"), "with photos left and no job");

      Execute(library, "INSERT INTO jobs VALUES ('paused', 'paused', '[\"embed_image\", \"assess_sensitivity\"]');");
      NothingCountsThePhotosLeft(await client.GetStringAsync("/api/app/setup/status"), "with a paused job that checks photos");
      Execute(library, "INSERT INTO jobs VALUES ('rerun', 'running', '[\"assess_sensitivity\"]');");
      NothingCountsThePhotosLeft(await client.GetStringAsync("/api/app/setup/status"), "with a running job that checks photos");
      Require((await client.PostAsync("/api/app/setup/check-photos", null)).StatusCode == System.Net.HttpStatusCode.NotFound, "No route asks for the check of photos: the engine asks by itself.");

      var world = Path.Combine(folder, "world");
      Directory.CreateDirectory(world);
      WritePmTiles(Path.Combine(world, "world.pmtiles"), new Dictionary<(int, int, int), byte[]> { [(0, 0, 0)] = [1] }, 0, 0, (-180, -85, 180, 85));
      packs = new NodePacks([new NodePack("map-world-z8", "installed", world, 0, 0)]);
      using var arrived = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/status"));
      Require(geodata.Archives().Single().Name == "world.pmtiles", "Asking for the status loads the map from the packs as they are now, with no restart.");
      var map = arrived.RootElement.GetProperty("map");
      Require(map.GetProperty("state").GetString() == "missing" && map.GetProperty("packs").EnumerateArray().Select(pack => pack.GetProperty("id").GetString()).SequenceEqual(["map-assets"]), "With the world map in place the assets are what the map still asks for.");

      packs = NodePacks.Unreachable(NodePacks.NotAnswering);
      using var away = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/status"));
      var node = away.RootElement.GetProperty("node");
      Require(!node.GetProperty("reachable").GetBoolean() && node.GetProperty("state").GetString() == "not-answering" && node.GetProperty("problem").GetString() == "Minnex Node runs but does not answer.", "The status says, in plain words, that Node does not answer.");
      Require(away.RootElement.GetProperty("map").GetProperty("state").GetString() == "unknown" && geodata.Archives().Single().Name == "world.pmtiles", "While Node does not answer no pack is said to be missing, and the map loaded before stays.");
      Require(starts == 0, "Reading the status never starts Minnex Node.");

      var posted = await client.PostAsync("/api/app/setup/check", null);
      Require(posted.IsSuccessStatusCode && starts == 1, "Checking again starts Node by the launcher's rules.");
      Require((await client.GetAsync("/api/app/setup/check")).StatusCode == System.Net.HttpStatusCode.MethodNotAllowed, "Checking again is a command, not a read.");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      Directory.Delete(folder, recursive: true);
    }
  }

  private static async Task AnAnswerIsKeptAndSharedAsync()
  {
    var folder = TempDirectory("setup-kept");
    try
    {
      var library = WriteLibrary(folder);
      var lists = 0;
      var gate = new TaskCompletionSource();
      using var geodata = new GeodataService(new GeodataOptions(() => new GeodataFolders(), Path.Combine(folder, "index")));
      var status = new SetupStatus(async _ => { Interlocked.Increment(ref lists); await gate.Task; return Nothing; }, _ => Task.CompletedTask, geodata, new ModelRegistry(Path.Combine(folder, "packs")), library, () => 40_000, fresh: TimeSpan.FromMinutes(5));
      var many = Enumerable.Range(0, 8).Select(_ => status.ReadAsync()).ToArray();
      gate.SetResult();
      var answers = await Task.WhenAll(many);
      Require(lists == 1 && answers.All(answer => ReferenceEquals(answer, answers[0])), "Pages that ask at once share one answer: the engine reads once.");
      Require(ReferenceEquals(await status.ReadAsync(), answers[0]) && lists == 1, "An answer is kept for a few seconds.");
      using var kept = JsonDocument.Parse(JsonSerializer.Serialize(answers[0], JsonSerializerOptions.Web));
      var progress = kept.RootElement.GetProperty("sensitivity").GetProperty("progress");
      Require(progress.GetProperty("photos").GetInt32() == 40_000, "The count is the Library's own, not a count of every row of the library.");
      status.Forget();
      await status.ReadAsync();
      Require(lists == 2, "A forgotten answer is made again.");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      Directory.Delete(folder, recursive: true);
    }
  }

  private static async Task CheckingAgainStartsNodeOnceAsync()
  {
    var folder = TempDirectory("setup-check");
    try
    {
      var library = WriteLibrary(folder);
      var starts = 0;
      var started = new TaskCompletionSource();
      var packs = NodePacks.Unreachable(NodePacks.NotRunning);
      using var geodata = new GeodataService(new GeodataOptions(() => new GeodataFolders(), Path.Combine(folder, "index")));
      var status = new SetupStatus(_ => Task.FromResult(packs), async _ => { Interlocked.Increment(ref starts); await started.Task; packs = Nothing; }, geodata, new ModelRegistry(Path.Combine(folder, "packs")), library, fresh: TimeSpan.FromMinutes(5));
      using (JsonDocument.Parse(JsonSerializer.Serialize(await status.ReadAsync(), JsonSerializerOptions.Web)))
      {
      }

      var clicks = Enumerable.Range(0, 4).Select(_ => status.CheckAsync()).ToArray();
      started.SetResult();
      var answers = await Task.WhenAll(clicks);
      Require(starts == 1, "Check again pressed in several places at once starts Node once.");
      using var after = JsonDocument.Parse(JsonSerializer.Serialize(answers[0], JsonSerializerOptions.Web));
      Require(after.RootElement.GetProperty("node").GetProperty("reachable").GetBoolean(), "The answer after Check again is made anew, with the Node that started.");
      using var read = JsonDocument.Parse(JsonSerializer.Serialize(await status.ReadAsync(), JsonSerializerOptions.Web));
      Require(read.RootElement.GetProperty("node").GetProperty("reachable").GetBoolean(), "The answer kept from before Check again is not read again.");

      var failing = new SetupStatus(_ => Task.FromResult(NodePacks.Unreachable(NodePacks.NotRunning)), _ => throw new IOException(@"C:\secret\launcher failed on port 4711"), geodata, new ModelRegistry(Path.Combine(folder, "packs")), library);
      var text = JsonSerializer.Serialize(await failing.CheckAsync(), JsonSerializerOptions.Web);
      Require(!text.Contains("secret", StringComparison.Ordinal) && !text.Contains("4711", StringComparison.Ordinal) && text.Contains("Minnex Node is not running.", StringComparison.Ordinal), "A failed start is told in plain words; its details stay in the log.");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      Directory.Delete(folder, recursive: true);
    }
  }

  /// <summary>The status answer holds no count, reason or state of the photos the check has not reached.</summary>
  private static void NothingCountsThePhotosLeft(string answer, string when)
  {
    foreach (var name in new[] { "notChecked", "checked", "holding", "holdsPhotos", "waiting", "work", "working", "withoutDetector", "fast_path_failed" })
    {
      Require(!answer.Contains($"\"{name}\"", StringComparison.Ordinal), $"The status answer has no \"{name}\" {when}.");
    }
  }

  private static void ThePhotosLeftAreAskedForOnce()
  {
    var folder = TempDirectory("unchecked-photos");
    try
    {
      var library = WriteLibrary(folder);
      var offRequests = new EngineDerivationRequests();
      Require(new UncheckedPhotos(library, offRequests, () => false).Ask() == 0 && offRequests.Take(_ => false).Count == 0,
          "With sensitivity detection off by default, no unchecked photos are asked for.");

      Execute(library, "INSERT OR REPLACE INTO library_settings (key, value) VALUES ('sensitive.enabled', 'true');");
      var requests = new EngineDerivationRequests();
      var start = new UncheckedPhotos(library, requests, () => false);
      Require(start.Ask() == 3, "At the start, with no job that checks photos, the photos left are asked for: the failed one, the one waiting and the one without a row.");
      var asked = requests.Take(_ => false);
      Require(asked.Count == 1 && asked[0].Derivation == EngineDerivationRequests.SensitivityCheck && asked[0].MinnexItemIds.Order(StringComparer.Ordinal).SequenceEqual(["c", "d", "e"]), "Only the photos not checked are asked for; a checked photo and a deleted photo are not.");
      var route = IntentDerivationRoutes.For(EngineDerivationRequests.SensitivityCheck)!;
      Require(route.StageIds.Select(stage => stage.Value).SequenceEqual(["embed_image", "read_image", "detect_sensitivity", "assess_sensitivity", "score_items"]), "The request runs the classifier, the detector, the check and the pick score, nothing else.");

      // The job of the request ended and the failed photo failed again: it is not asked for again until the next start.
      var again = new EngineDerivationRequests();
      Require(new UncheckedPhotos(library, again, () => false).Ask() == 3 && start.Ask() == 0 && requests.Take(_ => false).Count == 0, "A photo is asked for once per engine start, a failed one too; the next start asks again.");
      Execute(library, "INSERT INTO minnex_items (id, state) VALUES ('new', 'active');");
      Require(start.Ask() == 1 && requests.Take(_ => false).Single().MinnexItemIds.SequenceEqual(["new"]), "A photo left since then is asked for, alone.");

      var withDetector = new EngineDerivationRequests();
      Require(new UncheckedPhotos(library, withDetector, () => true).Ask() == 5, "Once the detector is installed, the photo checked without it is asked for too.");
      Require(withDetector.Take(_ => false).SelectMany(batch => batch.MinnexItemIds).Order(StringComparer.Ordinal).SequenceEqual(["b", "c", "d", "e", "new"]), "The photo checked by the detector is not asked for again.");

      Execute(library, "WITH RECURSIVE n(v) AS (SELECT 1 UNION ALL SELECT v + 1 FROM n WHERE v < 1200) INSERT INTO minnex_items (id, state) SELECT 'x' || v, 'active' FROM n;");
      var steps = new EngineDerivationRequests();
      Require(new UncheckedPhotos(library, steps, () => false).Ask() == 1204, "Every photo without a check is asked for.");
      Require(steps.Take(_ => false).Single().MinnexItemIds.Count == 1204, "The job that checks them is seeded with them alone: nothing else of the library is read again.");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      Directory.Delete(folder, recursive: true);
    }
  }

  private static async Task ThePhotosLeftWaitForAJobThatChecksThemAsync()
  {
    var folder = TempDirectory("unchecked-photos-jobs");
    try
    {
      var library = WriteLibrary(folder);
      Execute(library, "INSERT OR REPLACE INTO library_settings (key, value) VALUES ('sensitive.enabled', 'true');");
      foreach (var state in new[] { "running", "resuming", "paused", "pending", "creating" })
      {
        Execute(library, $"INSERT OR REPLACE INTO jobs VALUES ('check', '{state}', '[\"embed_image\", \"assess_sensitivity\"]');");
        var held = new EngineDerivationRequests();
        Require(new UncheckedPhotos(library, held, () => false).Ask() == 0 && held.Take(_ => false).Count == 0, $"While a job that includes the check is {state}, nothing is asked for.");
      }

      // The job never ends: the wait for its end is bounded, and nothing is asked for.
      var requests = new EngineDerivationRequests();
      var photos = new UncheckedPhotos(library, requests, () => false, endWait: TimeSpan.FromMilliseconds(1));
      Require(await photos.AskAfterAsync("check", CancellationToken.None) == 0 && requests.Take(_ => false).Count == 0, "A job whose end the library does not show is not waited for without end, and nothing is asked for.");

      // A job of other work ends while the job that checks photos has not: still nothing.
      Require(await photos.AskAfterAsync("import", CancellationToken.None) == 0, "The end of another job asks for nothing while a job that includes the check has not ended.");

      // The job ends a moment after its end was told: the photos left are asked for then.
      var waiting = photos.AskAfterAsync("check", CancellationToken.None);
      Execute(library, "UPDATE jobs SET state = 'cancelled' WHERE id = 'check';");
      Require(await waiting == 3 && requests.Take(_ => false).Single().MinnexItemIds.Order(StringComparer.Ordinal).SequenceEqual(["c", "d", "e"]), "When a job reaches a final state, the photos left are asked for.");
      Require(await photos.AskAfterAsync("gone-job", CancellationToken.None) == 0, "A job that is gone has ended; the photos asked for are not asked for again.");

      using var stop = new CancellationTokenSource();
      Execute(library, "INSERT INTO jobs VALUES ('long', 'running', '[\"assess_sensitivity\"]');");
      var slow = new UncheckedPhotos(library, new EngineDerivationRequests(), () => false, endWait: TimeSpan.FromMinutes(1)).AskAfterAsync("long", stop.Token);
      stop.Cancel();
      try
      {
        await slow;
        Require(false, "The wait for a job's end stops when the engine stops.");
      }
      catch (OperationCanceledException)
      {
      }
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      Directory.Delete(folder, recursive: true);
    }
  }

  private static void LookingAgainLoadsTheMapWithoutARestart()
  {
    var folder = TempDirectory("setup-refresh");
    try
    {
      var maps = Path.Combine(folder, "map-world-z8");
      var current = new GeodataFolders();
      using var geodata = new GeodataService(new GeodataOptions(() => current, Path.Combine(folder, "index")));
      Require(SpinWait.SpinUntil(() => geodata.KnowsItsData, TimeSpan.FromSeconds(10)), "The first ask for the folders is answered.");
      Require(geodata.Archives().Count == 0 && !geodata.Refresh(), "With nothing installed there is no archive, and looking again changes nothing.");

      Directory.CreateDirectory(maps);
      WritePmTiles(Path.Combine(maps, "world.pmtiles"), new Dictionary<(int, int, int), byte[]> { [(0, 0, 0)] = [1] }, 0, 0, (-180, -85, 180, 85));
      Require(GeodataService.PackProblem("map-world-z8", maps) is null && GeodataService.PackProblem("map-assets", maps) is not null, "A map pack with a readable archive is fine; the same folder is no assets pack.");
      current = new GeodataFolders(Maps: [maps]);
      Require(geodata.Refresh() && geodata.Archives().Single().Name == "world.pmtiles", "Looking again after the pack arrived lists its archive.");
      Require(geodata.ResolveMapFile("world.pmtiles") is not null && !geodata.Refresh(), "The archive is served, and looking again at the same folders changes nothing.");

      current = new GeodataFolders();
      Require(geodata.Refresh() && geodata.Archives().Count == 0, "A pack that went away is gone after looking again.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(folder);
    }
  }

  /// <summary>
  /// A pack installed again in the same folder: the datasets that failed on its broken files load again, and the ones
  /// in use stay open for the requests that read them while the new ones take their place.
  /// </summary>
  private static void APackRepairedInItsFolderLoadsAgain()
  {
    var folder = TempDirectory("setup-repair");
    try
    {
      var zones = Path.Combine(folder, "places-time-zones");
      Directory.CreateDirectory(zones);
      File.WriteAllText(Path.Combine(zones, "timezones.geojson.zip"), "not an archive");
      var found = new GeodataFolders(TimeZones: zones);
      using var geodata = new GeodataService(new GeodataOptions(() => found, Path.Combine(folder, "index")));
      Require(SpinWait.SpinUntil(() => geodata.KnowsItsData, TimeSpan.FromSeconds(10)), "The folders are told.");
      Require(geodata.TimeZones.GetAwaiter().GetResult() is null, "Broken outlines load nothing.");
      var before = geodata.TimeZones;
      Require(!geodata.Refresh(found) && ReferenceEquals(before, geodata.TimeZones), "The same folders with the same files load nothing again.");

      File.Delete(Path.Combine(zones, "timezones.geojson.zip"));
      File.WriteAllText(Path.Combine(zones, "timezones.geojson.zip"), "installed again, other bytes");
      File.SetLastWriteTimeUtc(Path.Combine(zones, "timezones.geojson.zip"), DateTime.UtcNow.AddMinutes(1));
      Require(geodata.Refresh(found) && !ReferenceEquals(before, geodata.TimeZones), "The same folder holding other files loads again: a repaired pack is read anew.");
      Require(before.IsCompleted, "What was loaded before stays as it was for a request that still holds it.");
      // Wait for the reloaded load task to finish and close the file handle before cleaning up the temp directory.
      Require(geodata.TimeZones.GetAwaiter().GetResult() is null, "The repaired load task completes cleanly.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(folder);
    }
  }
}
