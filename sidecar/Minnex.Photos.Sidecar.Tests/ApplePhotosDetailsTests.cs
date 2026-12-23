using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// What Apple Photos says about a photo, as the views and filters read it: Apple's labels and caption, the person's keywords,
/// title and description, the kinds of media, the app, favourite, rating, quality scores, Apple's id, time zone and the date the
/// photo was added. Read from the osxphotos project's real test records (Fixtures/osxphotos/real-*, and the real export of
/// its test photos for the import) and, for what those never hold (a caption, a rating, a screenshot, an app other than
/// Photos), from the generated <c>caption-favorite</c> record.
/// </summary>
internal static class ApplePhotosDetailsTests
{
  /// <summary>
  /// The folder that holds the real osxphotos exports with their photos (<c>export-26.1</c>, <c>export-27.0</c>), as the public osxphotos
  /// project's test libraries give them (see Fixtures/osxphotos/NOTICE.md); the group that imports them is skipped when it is not set.
  /// </summary>
  private static readonly string RealExports = Environment.GetEnvironmentVariable("MINNEX_OSXPHOTOS_EXPORTS") ?? string.Empty;

  public static void Run(string repoRoot)
  {
    var fixtures = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos");
    ARealRecordGivesItsLabelsInTheirGroupsAndItsFacts(fixtures);
    TheGeneratedRecordGivesWhatTheRealOnesLack(fixtures);
    ARecordStoredAgainReplacesWhatItsRevisionHad(fixtures);
  }

  public static Task RunImportAsync(string repoRoot)
  {
    if (RealExports.Length == 0 || !Directory.Exists(Path.Combine(RealExports, "export-26.1")) || !Directory.Exists(Path.Combine(RealExports, "export-27.0")))
    {
      throw new GroupSkippedException("the real osxphotos exports (MINNEX_OSXPHOTOS_EXPORTS: the folder with export-26.1 and export-27.0)");
    }

    // The counts and filters this group reads hold only photos the sensitivity check has reached, which needs the image models.
    var models = ModelTestSupport.LocalModels();
    if (models is null || models.Status(ModelCatalog.SensitivityDetectorId).State == ModelInstallState.NotInstalled)
    {
      throw new GroupSkippedException($"the model packs {ModelCatalog.SiglipBaseId} and {ModelCatalog.SensitivityDetectorId}");
    }

    var fixtures = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos");
    return GoalFolder.UseAsync("apple", root => AnImportedExportIsFilteredSearchedAndShownWithItsSourcesAsync(fixtures, root));
  }

  private static JsonElement Load(string path) => JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();

  private static void ARealRecordGivesItsLabelsInTheirGroupsAndItsFacts(string fixtures)
  {
    var pumpkins = ApplePhotosDetails.Of(Load(Path.Combine(fixtures, "real-27.0", "Pumkins1.jpg.osxphotos.json")));
    Require(pumpkins.Labels.Count(label => label.Group == ApplePhotosDetails.LabelGroup) == 17 && pumpkins.Labels.Contains(("labels", "Straw Hay")) && pumpkins.Labels.Contains(("labels", "Pumpkin")),
        $"Apple's labels, each once, as written: {string.Join(",", pumpkins.Labels)}.");
    Require(pumpkins.Labels.Contains(("photographic_style", "Original Style")), "A label of search_info that is one text is a label of its group.");
    Require(!pumpkins.Labels.Any(label => label.Label == "Kids"), "The person's keyword is no label.");
    Require(pumpkins.Kinds.Count == 0 && pumpkins.Caption is null && pumpkins.Rating is null, "The real record names no kind of media, no caption and no rating.");
    Require(pumpkins.SourceApp == "com.apple.Photos" && pumpkins.SourceAppName == "Photos", $"The app as the record names it: {pumpkins.SourceApp} {pumpkins.SourceAppName}.");
    Require(pumpkins.Score is { } score && Math.Abs(score - 0.5850847959518433) < 1e-9, "Apple's overall quality score.");

    var older = ApplePhotosDetails.Of(Load(Path.Combine(fixtures, "real-26.1", "Pumkins1.jpg.osxphotos.json")));
    Require(older.Labels.All(label => label.Group != ApplePhotosDetails.LabelGroup), "The 26.1 library has no labels of Apple's own.");
    var withoutName = ApplePhotosDetails.Of(Load(Path.Combine(fixtures, "real-26.1", "IMG_1994.JPG.osxphotos.json")));
    Require(withoutName.SourceApp == "com.apple.Photos" && withoutName.SourceAppName == "Photos", "A record that gives only the bundle id still names the app.");
    var dng = Load(Path.Combine(fixtures, "real-27.0", "IMG_0003_DSC03584.dng.osxphotos.json"));
    Require(!ApplePhotosDetails.IsOn(dng, "spatial"), "osxphotos writes spatial as a number: 0 is no kind.");
    Require(ApplePhotosDetails.OffsetText(-18000) == "UTC-05:00" && ApplePhotosDetails.OffsetText(3600) == "UTC+01:00" && ApplePhotosDetails.OffsetText(19800) == "UTC+05:30", "Time zone offsets read as UTC±hh:mm.");
  }

  private static void TheGeneratedRecordGivesWhatTheRealOnesLack(string fixtures)
  {
    var generated = ApplePhotosDetails.Of(Load(Path.Combine(fixtures, "generated", "caption-favorite.osxphotos.json")));
    Require(generated.Caption == "Two tulips in a vase on a window sill", "Apple's caption as written (generated: no real record has one).");
    Require(generated.Rating == 4 && generated.Kinds.SequenceEqual(new[] { "screenshot" }), "Rating and kind (generated).");
    Require(generated.SourceApp == "com.apple.mobilesafari" && generated.SourceAppName == "Safari", "An app named by its bundle id only (generated).");
  }

  private static void ARecordStoredAgainReplacesWhatItsRevisionHad(string fixtures)
  {
    using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "CREATE TABLE file_copy_revisions (id TEXT PRIMARY KEY); INSERT INTO file_copy_revisions (id) VALUES ('r1'), ('r2');";
    command.ExecuteNonQuery();
    foreach (var statement in ApplePhotosDetails.SchemaPart.Statements)
    {
      command.CommandText = statement;
      command.ExecuteNonQuery();
    }

    long Scalar(string sql)
    {
      command.Parameters.Clear();
      command.CommandText = sql;
      return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    var record = Load(Path.Combine(fixtures, "real-27.0", "Pumkins1.jpg.osxphotos.json"));
    ApplePhotosDetails.Replace(command, "r1", record.GetRawText());
    ApplePhotosDetails.Replace(command, "r2", Load(Path.Combine(fixtures, "real-27.0", "IMG_0004_Tulips.jpg.osxphotos.json")).GetRawText());
    var labels = Scalar("SELECT COUNT(*) FROM apple_photos_labels WHERE revision_id = 'r1';");
    Require(labels == ApplePhotosDetails.LabelsOf(record).Count && Scalar("SELECT COUNT(*) FROM apple_photos_facts WHERE revision_id = 'r1' AND source_app = 'com.apple.Photos';") == 1, "A record's labels and facts are stored.");

    var newer = JsonNode.Parse(record.GetRawText())!.AsObject();
    newer["labels"] = new JsonArray("Pumpkin", "Lantern");
    newer["search_info"]!["labels"] = new JsonArray("Pumpkin", "Lantern");
    newer["favorite"] = true;
    newer["rating"] = 5;
    ApplePhotosDetails.Replace(command, "r1", newer.ToJsonString());
    Require(Scalar("SELECT COUNT(*) FROM apple_photos_labels WHERE revision_id = 'r1' AND label_group = 'labels';") == 2 && Scalar("SELECT COUNT(*) FROM apple_photos_labels WHERE revision_id = 'r1' AND label = 'Boot';") == 0,
        "A newer record's labels replace the ones before: none is kept twice and a dropped one is gone.");
    Require(Scalar("SELECT rating FROM apple_photos_facts WHERE revision_id = 'r1';") == 5 && Scalar("SELECT COUNT(*) FROM apple_photos_facts;") == 2, "One row of facts per revision, the newer one.");
    Require(Scalar("SELECT COUNT(*) FROM apple_photos_labels WHERE revision_id = 'r2';") > 0, "Another revision keeps its own.");
    ApplePhotosDetails.Replace(command, "r1", null);
    Require(Scalar("SELECT COUNT(*) FROM apple_photos_labels WHERE revision_id = 'r1';") == 0 && Scalar("SELECT COUNT(*) FROM apple_photos_facts WHERE revision_id = 'r1';") == 0, "A revision without a record has none.");
  }

  /// <summary>
  /// The real export of the 27.0 library and one photo with the generated record are imported by the engine. Then the
  /// Library's own requests show: the person's keywords in the Keywords filter and never Apple's labels; Apple's labels
  /// among the AI keywords, found by a search for a label word; kinds, app, favourites and rating in the Apple Photos filter;
  /// and the detail part with every value and its source.
  /// </summary>
  private static async Task<bool> AnImportedExportIsFilteredSearchedAndShownWithItsSourcesAsync(string fixtures, string root)
  {
    var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Apple");
    Directory.CreateDirectory(folder);
    foreach (var file in Directory.EnumerateFiles(Path.Combine(RealExports, "export-27.0")))
    {
      File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
    }

    // A photo the 27.0 export does not hold, with the generated record (a caption, favourite, rating 4, a screenshot from Safari).
    File.Copy(Path.Combine(RealExports, "export-26.1", "Pumpkins4.jpg"), Path.Combine(folder, "IMG_CAP.JPG"));
    File.Copy(Path.Combine(fixtures, "generated", "caption-favorite.osxphotos.json"), Path.Combine(folder, "IMG_CAP.JPG.osxphotos.json"));

    var records = Directory.EnumerateFiles(folder, "*.osxphotos.json").ToDictionary(path => Path.GetFileName(path)[..^".osxphotos.json".Length], Load, StringComparer.Ordinal);
    await using var engine = await EngineImportLibrary.StartAsync(root);
    var job = await engine.ImportAsync(folder);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);
    string PhotoOf(string name) => snapshot.PhotoOf(new PlantedFile(Path.Combine(folder, name), name, PlantedKind.Photo))
        ?? throw new InvalidOperationException($"{name} is in no photo.");

    Require(engine.Scalar("SELECT COUNT(*) FROM apple_photos_facts;") == records.Count, $"Every record gave its facts: {engine.Scalar("SELECT COUNT(*) FROM apple_photos_facts;")} of {records.Count}.");

    // The person's keywords, and no label of Apple's that the person did not also set.
    var keywordsTree = await GetAsync(engine, "/api/app/dimensions?keys=keywords");
    var keywordLabels = Nodes(keywordsTree, "keywords").Select(node => node["label"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    var personsKeywords = records.Values.SelectMany(record => record.GetProperty("keywords").EnumerateArray().Select(word => word.GetString()!)).ToHashSet(StringComparer.Ordinal);
    var applesLabels = records.Values.SelectMany(record => ApplePhotosDetails.LabelsOf(record).Select(label => label.Label)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    Require(personsKeywords.SetEquals(keywordLabels), $"The Keywords filter lists the person's keywords: {string.Join(",", keywordLabels.Order())} against {string.Join(",", personsKeywords.Order())}.");
    Require(!keywordLabels.Any(label => applesLabels.Contains(label) && !personsKeywords.Contains(label)), "No label of Apple's is a keyword.");

    var kids = records.Count(pair => pair.Value.GetProperty("keywords").EnumerateArray().Any(word => word.GetString() == "Kids"));
    Require(kids == 3 && await CountAsync(engine, "keywords", ApplePhotosFacetSource.KeywordNode("Kids")) == kids, $"Kids: {await CountAsync(engine, "keywords", ApplePhotosFacetSource.KeywordNode("Kids"))} photos, the records say {kids}");

    // Apple's labels are labels: rows of the AI keywords, with a photo for each record that names it.
    var pumpkinPhotos = records.Where(pair => ApplePhotosDetails.LabelsOf(pair.Value).Any(label => label.Label == "Pumpkin")).Select(pair => PhotoOf(pair.Key)).ToHashSet(StringComparer.Ordinal);
    var aiTree = await GetAsync(engine, "/api/app/dimensions?keys=ai");
    var pumpkinNode = Nodes(aiTree, "ai").Single(node => node["label"]!.GetValue<string>().Equals("Pumpkin", StringComparison.OrdinalIgnoreCase))["id"]!.GetValue<string>();
    Require(pumpkinPhotos.Count >= 3 && await CountAsync(engine, "ai", pumpkinNode) >= pumpkinPhotos.Count, $"Pumpkin ({pumpkinNode}) holds the {pumpkinPhotos.Count} photos Apple labelled so: {await CountAsync(engine, "ai", pumpkinNode)}.");
    Require(await CountAsync(engine, "keywords", ApplePhotosFacetSource.KeywordNode("Pumpkin")) == 0, "Pumpkin is no keyword.");

    // A search for a label word finds the label, and the label finds the photos.
    var suggest = await PostAsync(engine, "/api/app/library/suggest", new { text = "pumpk", query = new { } });
    Require(suggest["rows"]!.AsArray().Any(row => row!["kind"]?.GetValue<string>() == "value" && row["dimension"]?.GetValue<string>() == "ai" && row["nodeId"]?.GetValue<string>() == pumpkinNode),
        $"Searching for pumpk suggests the label: {suggest.ToJsonString()}");
    var found = await PostAsync(engine, "/api/app/query", new { selections = new Dictionary<string, object> { ["ai"] = new { selected = new[] { pumpkinNode } } } });
    Require(found["itemCount"]!.GetValue<long>() >= pumpkinPhotos.Count, $"The label finds its photos: {found["itemCount"]}.");
    var kidsSuggest = await PostAsync(engine, "/api/app/library/suggest", new { text = "kid", query = new { } });
    Require(kidsSuggest["rows"]!.AsArray().Any(row => row!["dimension"]?.GetValue<string>() == "keywords" && row["label"]?.GetValue<string>() == "Kids"), "Searching for kid suggests the person's keyword.");

    // Kinds, app, favourites and rating. Favourite is real (the wedding photo); the screenshot, Safari and the rating are generated.
    var favourites = records.Count(pair => OsxPhotosJson.Flag(pair.Value, "favorite"));
    Require(favourites == 2 && await CountAsync(engine, "apple", ApplePhotosFacetSource.FavoriteNode) == favourites, $"Favourites: {await CountAsync(engine, "apple", ApplePhotosFacetSource.FavoriteNode)} of {favourites}.");
    Require(await CountAsync(engine, "apple", ApplePhotosFacetSource.KindNode("screenshot")) == 1 && await CountAsync(engine, "apple", ApplePhotosFacetSource.AppNode("com.apple.mobilesafari")) == 1 && await CountAsync(engine, "apple", ApplePhotosFacetSource.RatingNode(4)) == 1,
        "The generated screenshot from Safari, rated 4.");
    Require(await CountAsync(engine, "apple", ApplePhotosFacetSource.AppNode("com.apple.Photos")) == records.Keys.Where(name => name != "IMG_CAP.JPG").Select(PhotoOf).Distinct(StringComparer.Ordinal).Count(), "Every real photo came from Photos.");
    var appleTree = await GetAsync(engine, "/api/app/dimensions?keys=apple");
    Require(Nodes(appleTree, "apple").Any(node => node["id"]!.GetValue<string>() == ApplePhotosFacetSource.AppNode("com.apple.mobilesafari") && node["label"]!.GetValue<string>() == "Safari"), "The app reads by its name.");

    // The detail part: every value with who made it.
    var detail = (await GetAsync(engine, $"/api/app/minnex-items/{PhotoOf("Pumkins1.jpg")}?include=apple"))["minnexItem"]!["apple"]!;
    Require(detail["state"]!.GetValue<string>() == "read" && detail["source"]!.GetValue<string>() == "Apple Photos", $"The photo has what Apple Photos says: {detail.ToJsonString()}");
    Require(detail["appleId"]!.GetValue<string>() == records["Pumkins1.jpg"].GetProperty("uuid").GetString() && detail["originalFilename"]!.GetValue<string>() == "Pumkins1.jpg", "Apple's id and the original file name.");
    Require(detail["title"]!["text"]!.GetValue<string>() == "Can we carry this?" && detail["title"]!["source"]!.GetValue<string>() == "You", "The title the person set, said to be theirs.");
    Require(detail["keywords"]!.AsArray().Select(word => $"{word!["text"]}|{word["source"]}").SequenceEqual(new[] { "Kids|You" }), "The person's keyword.");
    var labels = detail["labels"]!.AsArray();
    Require(labels.Count == ApplePhotosDetails.LabelsOf(records["Pumkins1.jpg"]).Count && labels.All(label => label!["source"]!.GetValue<string>() == "Apple Photos"), "Every label of Apple's, said to be Apple's.");
    Require(labels.Single(label => label!["label"]!.GetValue<string>() == "Pumpkin")!["nodeId"]!.GetValue<string>() == pumpkinNode, "Each label names its row of the AI keywords.");
    Require(detail["timeZone"]!["name"]!.GetValue<string>() == "America/Chicago" && detail["timeZone"]!["offset"]!.GetValue<string>() == "UTC-05:00", "The time zone with its offset.");
    Require(detail["dateAdded"]!.GetValue<string>() == "2025-06-11T23:46:13.963306-04:00", "The date it was added to Apple Photos, as that date.");
    Require(Math.Abs(detail["scores"]!["overall"]!.GetValue<double>() - 0.5850847959518433) < 1e-9 && detail["scores"]!.AsObject().Count > 20, "Apple's quality scores.");
    Require(detail["app"]!["label"]!.GetValue<string>() == "Photos" && detail["caption"] is null, "The app; no caption on a real record.");
    var captured = engine.Text("SELECT captured_at FROM minnex_items WHERE id = $id;", ("$id", PhotoOf("Pumkins1.jpg")));
    Require(captured is not null && !captured.StartsWith("2025-06-11", StringComparison.Ordinal), $"The date added is never the capture time: {captured}.");
    var generated = (await GetAsync(engine, $"/api/app/minnex-items/{PhotoOf("IMG_CAP.JPG")}?include=apple"))["minnexItem"]!["apple"]!;
    Require(generated["caption"]!["text"]!.GetValue<string>() == "Two tulips in a vase on a window sill" && generated["caption"]!["source"]!.GetValue<string>() == "Apple Photos"
        && generated["rating"]!.GetValue<int>() == 4 && generated["favorite"]!.GetValue<bool>() && generated["kinds"]!.AsArray().Single()!["key"]!.GetValue<string>() == "screenshot"
        && generated["app"]!["label"]!.GetValue<string>() == "Safari" && generated["timeZone"]!["offset"]!.GetValue<string>() == "UTC+01:00",
        $"Caption, rating, favourite, kind, app and time zone (generated): {generated.ToJsonString()}");
    return true;
  }

  private static IEnumerable<JsonNode> Nodes(JsonNode dimensions, string key)
  {
    var dimension = dimensions["dimensions"]!.AsArray().Single(entry => entry!["key"]!.GetValue<string>() == key)!;
    return dimension["nodes"]!.AsArray().Select(node => node!);
  }

  /// <summary>The photos of the whole Library that hold a value, as the filter panel counts them.</summary>
  private static async Task<long> CountAsync(EngineImportLibrary engine, string dimension, string nodeId)
  {
    var counts = await PostAsync(engine, "/api/app/library/counts", new { query = new { }, counts = new[] { new { dimension, nodes = new[] { nodeId } } } });
    var nodes = counts["counts"]?[dimension]?["nodes"] as JsonObject
        ?? throw new InvalidOperationException($"The counts of {dimension} are not as expected: {counts.ToJsonString()}");
    return nodes[nodeId] is { } value ? value.GetValue<long>() : 0;
  }

  private static async Task<JsonNode> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!;
  }

  private static async Task<JsonNode> PostAsync(EngineImportLibrary engine, string path, object body)
  {
    using var response = await engine.Http.PostAsJsonAsync(path, body);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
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
