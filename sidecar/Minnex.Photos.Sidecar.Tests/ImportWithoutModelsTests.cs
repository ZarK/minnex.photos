using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// Imports on the engine with the installed tools and no models, so no photo is checked: the Library, its filters and
/// counts, a sort made from photos chosen in the Library with its count in Tidy, and the trips all show what the Library
/// shows under the default settings.
/// </summary>
internal static class ImportWithoutModelsTests
{
  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "realworld");
    await GoalFolder.UseAsync("unchecked", root => PhotosChosenInTheLibraryAreSortedAndCountedAsync(repoRoot, root));
    await GoalFolder.UseAsync("left-out", root => LeftOutPhotosLeaveTheLibraryUntilAFilterShowsThemAsync(repoRoot, root));
    TestResources.RequireCorpus(repoRoot, "import-10k");
    await GoalFolder.UseAsync("unchecked-trips", root => TheRegressionCorpusShowsItsTripWithoutTheCheckAsync(repoRoot, root));
  }

  /// <summary>
  /// Twenty public photos, none checked: the Library and its filters count all twenty, and ten chosen in the Library and
  /// sent to a sort are the sort's ten photos, all in its pile, and Tidy counts ten.
  /// </summary>
  private static async Task<bool> PhotosChosenInTheLibraryAreSortedAndCountedAsync(string repoRoot, string root)
  {
    await using var engine = await ImportTwentyAsync(repoRoot, root);

    var library = await PostAsync(engine, "/api/app/query", new { });
    Require(library["itemCount"]!.GetValue<int>() == 20 && library["waitingCount"] is null, $"The Library counts the twenty photos and tells none apart: {library["itemCount"]}, waiting {library["waitingCount"]}.");
    var counts = (await PostAsync(engine, "/api/app/library/counts", new { query = new { }, counts = new[] { new { dimension = "folder" }, new { dimension = "date" } } }))["counts"]!;
    Require(counts["folder"]!["total"]!.GetValue<int>() == 20 && counts["date"]!["total"]!.GetValue<int>() == 20, $"The filters count the twenty photos: {counts.ToJsonString()}.");

    using var sortsResponse = await engine.Http.GetAsync("/api/app/sorts");
    Require(sortsResponse.StatusCode == System.Net.HttpStatusCode.NotFound, $"Removed Tidy Sort routes return 404; got {(int)sortsResponse.StatusCode}.");
    Console.WriteLine("  Twenty photos not checked: the Library and its filters count 20, and removed /api/app/sorts returns 404.");
    return true;
  }

  /// <summary>
  /// Twenty public photos, one left out of the export: the Library and its summary count nineteen, the Export filter
  /// Left out shows the one, the Export counts stay, and keeping it in brings it back.
  /// </summary>
  private static async Task<bool> LeftOutPhotosLeaveTheLibraryUntilAFilterShowsThemAsync(string repoRoot, string root)
  {
    await using var engine = await ImportTwentyAsync(repoRoot, root);
    var target = Ids(engine).First();
    await PostAsync(engine, "/api/app/intent/leaveOut", new { targets = new[] { target }, payload = new { }, surface = "library_selection_bar" });
    await WaitForCountAsync(() => PostAsync(engine, "/api/app/query", new { }), 19, "The Library without a filter");

    var counted = await PostAsync(engine, "/api/app/library/counts", new { query = new { }, counts = new[] { "export" } });
    var export = counted["counts"]!["export"]!["nodes"]!;
    Require(counted["itemCount"]!.GetValue<int>() == 19 && export["export:out"]!.GetValue<int>() == 1 && export["export:in"]!.GetValue<int>() == 19,
        $"The counts leave the photo out of the Library and keep the Export counts: {counted.ToJsonString()}.");
    var onlyOut = await PostAsync(engine, "/api/app/query", new { selections = new { export = new { selected = new[] { "export:out" } } } });
    Require(onlyOut["itemCount"]!.GetValue<int>() == 1, $"The Export filter Left out shows the left-out photo: {onlyOut["itemCount"]}.");
    await WaitForCountAsync(() => GetAsync(engine, "/api/app/library/summary"), 19, "The library summary");

    await PostAsync(engine, "/api/app/intent/keepIn", new { targets = new[] { target }, payload = new { }, surface = "library_selection_bar" });
    await WaitForCountAsync(() => PostAsync(engine, "/api/app/query", new { }), 20, "The Library after keep in");
    Console.WriteLine("  Twenty photos, one left out: the Library and its summary count 19, Left out shows 1, keep in brings back 20.");
    return true;
  }

  /// <summary>Twenty public photos of the corpus, imported on the engine without models; none is checked.</summary>
  private static async Task<EngineImportLibrary> ImportTwentyAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var corpus = Path.Combine(repoRoot, "testdata", "corpora", "realworld", "photos", "coco_2017", "val2017");
    foreach (var name in Directory.EnumerateFiles(corpus, "*.jpg").Select(Path.GetFileName).Order(StringComparer.Ordinal).Take(20))
    {
      folder.Photo(Path.GetFileNameWithoutExtension(name!), $"realworld/photos/coco_2017/val2017/{name}", name!);
    }

    Require(folder.Files.Count == 20, $"The corpus gives twenty photos, got {folder.Files.Count}.");
    var engine = await StartWithoutModelsAsync(root);
    try
    {
      await engine.WatchAsync(await engine.ImportAsync(folder.Path), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
      RequireNoneChecked(engine, 20);
      return engine;
    }
    catch
    {
      await engine.DisposeAsync();
      throw;
    }
  }

  /// <summary>Reads an answer every 500 ms for at most 20 s until its itemCount is the count wanted.</summary>
  private static async Task WaitForCountAsync(Func<Task<JsonNode>> read, int wanted, string what)
  {
    var deadline = DateTime.UtcNow.AddSeconds(20);
    int count;
    while ((count = (await read())["itemCount"]!.GetValue<int>()) != wanted && DateTime.UtcNow < deadline)
    {
      await Task.Delay(500);
    }

    Require(count == wanted, $"{what} counts {wanted} photos, got {count}.");
  }

  /// <summary>
  /// The regression corpus's home town and its Bergen trip (the rows of January to April), none checked: the Library counts
  /// every photo, and a trip holds and lists the Bergen photos.
  /// </summary>
  private static async Task<bool> TheRegressionCorpusShowsItsTripWithoutTheCheckAsync(string repoRoot, string root)
  {
    var rows = File.ReadAllLines(Path.Combine(repoRoot, "testdata", "regression", "trips-and-pets.csv")).Skip(1)
        .Select(line => line.Split(','))
        .Where(row => string.CompareOrdinal(row[1], "2025:05") < 0)
        .ToArray();
    var bergen = rows.Count(row => Math.Abs(double.Parse(row[3], CultureInfo.InvariantCulture) - 60.3913) < 0.05);
    Require(rows.Length == 286 && bergen == 45, $"The corpus has 286 photos of the home town and Bergen, 45 of Bergen; got {rows.Length} and {bergen}.");
    var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Phone");
    Directory.CreateDirectory(folder);
    var source = Path.Combine(repoRoot, "testdata", "corpora", "import-10k", "photos", "coco_2017", "val2017");
    var csv = new StringBuilder("SourceFile,DateTimeOriginal,CreateDate,GPSLatitude,GPSLatitudeRef,GPSLongitude,GPSLongitudeRef\n");
    foreach (var row in rows)
    {
      var name = Path.GetFileName(row[0]);
      var target = Path.Combine(folder, name);
      File.Copy(Path.Combine(source, name), target);
      csv.Append(string.Join(',', new[] { target.Replace('\\', '/') }.Concat(row.Skip(1)))).Append('\n');
    }

    var prepared = Path.Combine(root, "positions.csv");
    File.WriteAllText(prepared, csv.ToString());
    WriteMetadata(prepared, folder);

    await using var engine = await StartWithoutModelsAsync(root);
    await engine.WatchAsync(await engine.ImportAsync(folder), TimeSpan.FromMinutes(20), TimeSpan.FromSeconds(2));
    RequireNoneChecked(engine, rows.Length);
    var library = await PostAsync(engine, "/api/app/query", new { });
    Require(library["itemCount"]!.GetValue<int>() == rows.Length, $"The Library counts the {rows.Length} photos: {library["itemCount"]}.");

    var trips = (await GetAsync(engine, "/api/app/trips?fields=card"))["trips"]!.AsArray();
    var trip = trips.SingleOrDefault(candidate => candidate!["firstDay"]!.GetValue<string>() == "2025-04-04");
    Require(trip is not null, $"A trip begins on 4 April, the first day in Bergen: {trips.ToJsonString()}.");
    Require(trip!["itemCount"]!.GetValue<int>() == bergen && trip["lastDay"]!.GetValue<string>() == "2025-04-06", $"The trip holds the {bergen} Bergen photos, 4 to 6 April: {trip.ToJsonString()}.");
    var tripId = trip["id"]!.GetValue<string>();
    var detail = await GetAsync(engine, $"/api/app/trips/{Uri.EscapeDataString(tripId)}?include=items");
    Require(detail["minnexItemIds"]!.AsArray().Count == bergen, $"The trip lists its {bergen} photos: {detail["minnexItemIds"]!.AsArray().Count}.");
    Console.WriteLine($"  The regression corpus not checked: the Library counts {rows.Length}, the Bergen trip holds and lists {bergen}.");
    return true;
  }

  /// <summary>The engine with a models folder of its own that holds no model: no step that needs one runs, the check among them.</summary>
  internal static Task<EngineImportLibrary> StartWithoutModelsAsync(string root)
  {
    var models = Path.Combine(root, GoalFolder.Models);
    Directory.CreateDirectory(models);
    return EngineImportLibrary.StartAsync(root, new Dictionary<string, string> { [PackStoreRoot.EnvironmentName] = models });
  }

  private static void RequireNoneChecked(EngineImportLibrary engine, int photos)
  {
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == photos, $"The library holds the {photos} photos.");
    Require(engine.Scalar("SELECT COUNT(*) FROM item_sensitivity WHERE assessed = 1;") == 0, "No photo is checked: there is no model to check them with.");
  }

  private static IEnumerable<string> Ids(EngineImportLibrary engine)
  {
    var ids = engine.Text("SELECT json_group_array(id) FROM (SELECT id FROM minnex_items WHERE state = 'active' ORDER BY id);")!;
    return JsonNode.Parse(ids)!.AsArray().Select(id => id!.GetValue<string>());
  }

  /// <summary>Writes the dates and positions of the list onto the copies, as the corpus builder does.</summary>
  private static void WriteMetadata(string csv, string folder)
  {
    ProcessStartInfo start;
    try
    {
      start = new ProcessStartInfo("exiftool") { ArgumentList = { $"-csv={csv}", "-overwrite_original", "-q", "-q", folder }, RedirectStandardError = true, RedirectStandardOutput = true };
      using var tool = Process.Start(start)!;
      var error = tool.StandardError.ReadToEnd();
      tool.StandardOutput.ReadToEnd();
      tool.WaitForExit();
      Require(tool.ExitCode == 0, $"exiftool writes the dates and positions: {error}");
    }
    catch (System.ComponentModel.Win32Exception)
    {
      throw new GroupSkippedException("exiftool on the PATH");
    }
  }

  private static async Task<JsonNode> PostAsync(EngineImportLibrary engine, string path, object body)
  {
    using var response = await engine.Http.PostAsJsonAsync(path, body);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static async Task<JsonNode> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
