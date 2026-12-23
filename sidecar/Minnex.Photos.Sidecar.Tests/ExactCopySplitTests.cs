using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

/// <summary>
/// A file that joined a photo by its bytes was never decoded. The user says either file of such a photo is not this
/// photo, through the command the Compare sheet sends, on the engine with the installed tools and models: the photo
/// and the photo split off from it both get previews and an embedding of the file they show.
/// </summary>
internal static class ExactCopySplitTests
{
  public static Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "realworld");
    TestResources.RequirePacks(Minnex.Node.Runtime.ModelCatalog.SiglipBaseId);
    return GoalFolder.UseAsync("split", root => SplittingEitherFileOfAnExactCopyGivesBothPhotosTheirPictureAsync(repoRoot, root));
  }

  /// <summary>
  /// Two photos of the library each get a copy of their bytes from a later import, which joins them without a decode.
  /// Of the first photo the copy is split off, of the second its own decoded file: once the engine is done, each of
  /// the four photos shows a file with previews and has an embedding read from the file it shows.
  /// </summary>
  private static async Task<bool> SplittingEitherFileOfAnExactCopyGivesBothPhotosTheirPictureAsync(string repoRoot, string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var library = new PlantedFolder(Path.Combine(photos, "Pictures"), repoRoot);
    var first = library.Photo("first", "realworld/photos/coco_2017/val2017/000000000139.jpg", "2020/000000000139.jpg");
    var second = library.Photo("second", "realworld/photos/coco_2017/val2017/000000000785.jpg", "2020/000000000785.jpg");
    var import = new PlantedFolder(Path.Combine(photos, "Backup"), repoRoot);
    var firstCopy = import.Copy(first, PlantedKind.SameBytes, "old/000000000139.jpg");
    var secondCopy = import.Copy(second, PlantedKind.SameBytes, "old/000000000785.jpg");

    await using var engine = await EngineImportLibrary.StartAsync(root);
    await engine.WatchAsync(await engine.ImportAsync(library.Path), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var job = await engine.ImportAsync(import.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    Require(engine.StagesOf(job).Contains("embed_image"), "The import reads embeddings: the image model is installed.");
    var joined = engine.Snapshot(job);
    var firstPhoto = joined.PhotoOf(first)!;
    var secondPhoto = joined.PhotoOf(second)!;
    Require(joined.PhotoOf(firstCopy) == firstPhoto && joined.PhotoOf(secondCopy) == secondPhoto, "Each copy joined the photo of its bytes.");
    string FileOf(PlantedFile file) => joined.FileOfPath[EngineImportLibrary.PathKey(file.Path)];
    Require(
        engine.Scalar("SELECT COUNT(*) FROM thumbnail_artifacts AS t JOIN file_copies AS c ON c.active_revision_id = t.revision_id WHERE c.id IN ($a, $b);", ("$a", FileOf(firstCopy)), ("$b", FileOf(secondCopy))) == 0,
        "The copies were never decoded.");

    var changeSets = new[]
    {
      await SplitAsync(engine, firstPhoto, FileOf(firstCopy)),
      await SplitAsync(engine, secondPhoto, FileOf(second)),
    };
    await AwaitDerivedAsync(engine, changeSets, TimeSpan.FromMinutes(10));

    var final = engine.Snapshot(job);
    var problems = new List<string>();
    foreach (var file in new[] { first, firstCopy, second, secondCopy })
    {
      var name = Path.GetRelativePath(photos, file.Path).Replace('\\', '/');
      if (final.PhotoOf(file) is not { } photo || !final.Photos.TryGetValue(photo, out var held))
      {
        problems.Add($"{name} is in no photo");
        continue;
      }

      if (!held.HasThumbnail)
      {
        problems.Add($"the photo of {name} has no previews of the file it shows");
      }

      if (engine.Scalar("SELECT COUNT(*) FROM image_embeddings AS e JOIN minnex_items AS m ON m.id = e.minnex_item_id WHERE m.id = $id AND e.state = 'read' AND e.source_revision_id = m.shown_revision_id;", ("$id", photo)) != 1)
      {
        problems.Add($"the photo of {name} has no embedding of the file it shows");
      }
    }

    var split = new[] { first, firstCopy, second, secondCopy }.Select(final.PhotoOf).Distinct(StringComparer.Ordinal).Count();
    if (split != 4)
    {
      problems.Add($"the four files are {split} photos, not four");
    }

    Require(problems.Count == 0, $"Splitting either file of an exact copy gives both photos their picture: {string.Join("; ", problems)}.");
    return true;
  }

  /// <summary>Says the file is not this photo, as the Compare sheet does; returns the change set.</summary>
  private static async Task<string> SplitAsync(EngineImportLibrary engine, string minnexItemId, string fileCopyId)
  {
    using var response = await engine.Http.PostAsJsonAsync("/api/app/intent/splitFileCopy", new { targets = new[] { minnexItemId }, payload = new { fileCopyId }, surface = "compare_files" });
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"Not this photo is taken: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!["changeSetId"]!.GetValue<string>();
  }

  /// <summary>Waits until the change sets were brought up to date and no job or request of the engine is left for three seconds.</summary>
  internal static async Task AwaitDerivedAsync(EngineImportLibrary engine, IReadOnlyList<string> changeSets, TimeSpan limit)
  {
    var clock = Stopwatch.StartNew();
    TimeSpan? quietSince = null;
    while (true)
    {
      var done = changeSets.All(id => engine.Text("SELECT state FROM intent_derivation_runs WHERE change_set_id = $id;", ("$id", id)) == "done");
      var busy = engine.Scalar("SELECT COUNT(*) FROM jobs WHERE state IN ('creating', 'pending', 'running', 'paused', 'resuming', 'cancelling');") > 0
          || engine.Scalar("SELECT COUNT(*) FROM engine_requests WHERE job_id IS NULL;") > 0;
      quietSince = done && !busy ? quietSince ?? clock.Elapsed : null;
      if (quietSince is { } quiet && clock.Elapsed - quiet >= TimeSpan.FromSeconds(3))
      {
        return;
      }

      Require(clock.Elapsed < limit, $"The splits are brought up to date within {limit.TotalMinutes:F0} minutes. Engine output:\n{EngineImportLibrary.Tail(engine.Output)}");
      await Task.Delay(250);
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
