using System.Net.Http.Json;
using System.Text.Json.Nodes;

/// <summary>
/// The user marks files of a photo as edits through the command the Compare sheet sends, on the engine with a photo of
/// the public corpus and two copies of its bytes: each mark stays on its own file, through "Not the same photo" and
/// "It is this photo", the history reads each mark and its removal, and the undo takes a mark away.
/// </summary>
internal static class FileCopyEditMarkTests
{
  public static Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "realworld");
    return GoalFolder.UseAsync("editmark", root => MarkingFilesOfAPhotoAsEditsAsync(repoRoot, root));
  }

  private static async Task<bool> MarkingFilesOfAPhotoAsEditsAsync(string repoRoot, string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var library = new PlantedFolder(Path.Combine(photos, "Pictures"), repoRoot);
    var first = library.Photo("first", "realworld/photos/coco_2017/val2017/000000000139.jpg", "2020/000000000139.jpg");
    var backup = new PlantedFolder(Path.Combine(photos, "Backup"), repoRoot);
    var old = backup.Copy(first, PlantedKind.SameBytes, "old/000000000139.jpg");
    var older = backup.Copy(first, PlantedKind.SameBytes, "older/000000000139.jpg");

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    await engine.WatchAsync(await engine.ImportAsync(library.Path), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var job = await engine.ImportAsync(backup.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var joined = engine.Snapshot(job);
    var photo = joined.PhotoOf(first)!;
    Require(joined.PhotoOf(old) == photo && joined.PhotoOf(older) == photo, "The two copies of the bytes joined the photo.");
    string FileOf(PlantedFile file) => joined.FileOfPath[EngineImportLibrary.PathKey(file.Path)];
    var (a, b, c) = (FileOf(first), FileOf(old), FileOf(older));

    var view = await FileCopiesAsync(engine, photo);
    Require(view["fileCopies"]!.AsArray().Count == 3 && Marks(view, "fileCopies").Values.All(marked => !marked), "The photo has three files and none is marked.");

    var markA = await CommandAsync(engine, "markFileCopyEdit", new[] { a }, new { edit = true });
    Require(markA is not null, "A mark answers with its change set.");
    RequireMarks(await FileCopiesAsync(engine, photo), "fileCopies", (a, true), (b, false), (c, false), "One file is marked; the two others are not.");

    var markB = await CommandAsync(engine, "markFileCopyEdit", new[] { b }, new { edit = true });
    RequireMarks(await FileCopiesAsync(engine, photo), "fileCopies", (a, true), (b, true), (c, false), "A second file is marked; the third is unchanged.");
    Require(await CommandAsync(engine, "markFileCopyEdit", new[] { b }, new { edit = true }) is null, "Marking a marked file changes nothing and has no change set.");

    await CommandAsync(engine, "markFileCopyEdit", new[] { a }, new { edit = false });
    RequireMarks(await FileCopiesAsync(engine, photo), "fileCopies", (a, false), (b, true), (c, false), "Removing the first mark leaves the second.");

    var split = await CommandAsync(engine, "splitFileCopy", new[] { photo }, new { fileCopyId = b });
    Require(split is not null, "Not the same photo is taken.");
    var apart = await FileCopiesAsync(engine, photo);
    RequireMarks(apart, "splitOff", (b, true), "The file that is not this photo keeps its mark.");
    await CommandAsync(engine, "joinFileCopy", new[] { photo, b }, new { });
    RequireMarks(await FileCopiesAsync(engine, photo), "fileCopies", (a, false), (b, true), (c, false), "It is this photo keeps the mark of the file that joined.");

    using (var detail = await engine.Http.GetAsync($"/api/app/minnex-items/{photo}?include=fileCopies"))
    {
      var body = await detail.Content.ReadAsStringAsync();
      Require(detail.IsSuccessStatusCode, $"The photo detail answers: {(int)detail.StatusCode} {body}");
      var copies = JsonNode.Parse(body)!["minnexItem"]!["fileCopies"]!.AsArray().ToDictionary(node => node!["fileCopyId"]!.GetValue<string>(), node => node!["markedEdit"]!.GetValue<bool>(), StringComparer.Ordinal);
      Require(copies.Count == 3 && copies[b] && !copies[a] && !copies[c], $"The fileCopies part of the photo detail reads the marks: {body}");
    }

    var history = await HistoryAsync(engine, photo);
    var name = Path.GetFileName(first.Path);
    Require(
        history.Count(line => line == $"{name} marked as an edit") == 2 && history.Count(line => line == $"{name} no longer marked as an edit") == 1,
        $"The history reads each mark and its removal: {string.Join(" / ", history)}");

    await CommandAsync(engine, "undo", Array.Empty<string>(), new { changeSetId = markB });
    RequireMarks(await FileCopiesAsync(engine, photo), "fileCopies", (a, false), (b, false), (c, false), "The undo of the mark takes it away.");
    return true;
  }

  /// <summary>Sends an intent command as the Compare sheet does; returns its change set, or null when nothing changed.</summary>
  private static async Task<string?> CommandAsync(EngineImportLibrary engine, string command, string[] targets, object payload)
  {
    using var response = await engine.Http.PostAsJsonAsync($"/api/app/intent/{command}", new { targets, payload, surface = "compare_files" });
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{command} is taken: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!["changeSetId"]?.GetValue<string>();
  }

  private static async Task<JsonObject> FileCopiesAsync(EngineImportLibrary engine, string minnexItemId)
  {
    using var response = await engine.Http.GetAsync($"/api/app/minnex-items/{minnexItemId}/file-copies");
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The file copies answer: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!.AsObject();
  }

  private static async Task<string[]> HistoryAsync(EngineImportLibrary engine, string minnexItemId)
  {
    using var response = await engine.Http.GetAsync($"/api/app/minnex-items/{minnexItemId}/history?limit=100");
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The history answers: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!["entries"]!.AsArray().Select(entry => entry!["text"]!.GetValue<string>()).ToArray();
  }

  private static Dictionary<string, bool> Marks(JsonObject view, string list) =>
      view[list]!.AsArray().ToDictionary(node => node!["fileCopyId"]!.GetValue<string>(), node => node!["markedEdit"]!.GetValue<bool>(), StringComparer.Ordinal);

  private static void RequireMarks(JsonObject view, string list, (string FileCopyId, bool Marked) expected, string message) =>
      RequireMarks(view, list, new[] { expected }, message);

  private static void RequireMarks(JsonObject view, string list, (string FileCopyId, bool Marked) first, (string FileCopyId, bool Marked) second, (string FileCopyId, bool Marked) third, string message) =>
      RequireMarks(view, list, new[] { first, second, third }, message);

  private static void RequireMarks(JsonObject view, string list, (string FileCopyId, bool Marked)[] expected, string message)
  {
    var marks = Marks(view, list);
    Require(
        expected.All(entry => marks.TryGetValue(entry.FileCopyId, out var marked) && marked == entry.Marked),
        $"{message} Got {string.Join(", ", marks.Select(pair => $"{pair.Key}={pair.Value}"))}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
