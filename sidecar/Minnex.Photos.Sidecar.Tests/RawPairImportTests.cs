using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Imports of a RAW+JPEG pair of the test corpus and of a photo with a copy made smaller, on the engine with the
/// installed tools and no models: the pair is one photo that shows its JPEG in whatever order its files arrive, and
/// shows its RAW only when the user chooses it; showing another file of a photo changes none of its merged values.
/// </summary>
internal static class RawPairImportTests
{
  private const string Raw = "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW";
  private const string StandardPhoto = "standard/photos/coco_2017/val2017/000000540502.jpg";

  /// <summary>The values of a photo that showing another file must leave as they are.</summary>
  private static readonly string[] MergedValues =
  {
    "cameraMake", "cameraModel", "lensModel", "width", "height", "orientation", "aperture", "exposureTime", "iso",
    "focalLength", "flashFired", "title", "description", "keywords", "capturedAt", "latitude", "longitude",
  };

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    TestResources.RequireCorpus(repoRoot, "standard");
    await GoalFolder.UseAsync("raw-pair", root => ARawPairShowsItsJpegAndTheRawOnlyWhenChosenAsync(repoRoot, root));
    await GoalFolder.UseAsync("raw-pair-colliding", root => AnUnrelatedJpegWithCollidingNameAndTimestampNeverPairsWithARawAsync(repoRoot, root));
    await GoalFolder.UseAsync("copy-conflicting-meta", root => VisuallyMatchingCopyWithConflictingMetadataJoinsThroughImportAsync(repoRoot, root));
  }

  public static async Task RunShownFileAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "realworld");
    await GoalFolder.UseAsync("shown-file", root => ShowingASmallerFileChangesNoValueAsync(repoRoot, root));
  }

  /// <summary>
  /// The ARW and the JPEG the camera wrote with it (its preview, with its capture tags), imported together, the ARW first or the JPEG first: each time one
  /// photo that shows the JPEG by its score, with the pixel size of the JPEG, and whose files have their previews made
  /// once at most. "Show this one" on the ARW shows it as the user's choice and keeps the pixel size; undo shows the JPEG.
  /// </summary>
  private static async Task<bool> ARawPairShowsItsJpegAndTheRawOnlyWhenChosenAsync(string repoRoot, string root)
  {
    foreach (var order in new[] { "together", "raw first", "jpeg first" })
    {
      var library = Path.Combine(root, order.Replace(' ', '-'));
      var photos = EngineImportLibrary.PhotosOf(library);
      var first = new PlantedFolder(Path.Combine(photos, "Camera"), repoRoot);
      var second = order == "together" ? first : new PlantedFolder(Path.Combine(photos, "Camera card"), repoRoot);
      var raw = (order == "jpeg first" ? second : first).Photo("pair", Raw, "DSC04126.ARW");
      var jpeg = (order == "jpeg first" ? first : second).Copy(raw, PlantedKind.CameraJpeg, "DSC04126.JPG");

      await using var engine = await StartWithoutModelsAsync(library);
      var jobs = new List<string> { await engine.ImportAsync(first.Path) };
      await engine.WatchAsync(jobs[0], TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
      if (second != first)
      {
        jobs.Add(await engine.ImportAsync(second.Path));
        await engine.WatchAsync(jobs[1], TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
      }

      var snapshot = engine.Snapshot(jobs[^1]);
      var photo = snapshot.PhotoOf(raw);
      Require(photo is not null && snapshot.PhotoOf(jpeg) == photo && engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 1, $"{order}: the ARW and the JPEG are one photo.");
      var rawId = snapshot.FileOfPath[EngineImportLibrary.PathKey(raw.Path)];
      var jpegId = snapshot.FileOfPath[EngineImportLibrary.PathKey(jpeg.Path)];

      var files = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(photo!)}/file-copies");
      Require(Text(files, "canonicalFileCopyId") == jpegId && Text(files, "chosenBy") == "score", $"{order}: the photo shows the JPEG by its score: {files.ToJsonString()}.");
      string? RoleOf(string fileCopyId) => files["fileCopies"]!.AsArray().Select(node => node!.AsObject()).Single(node => Text(node, "fileCopyId") == fileCopyId)["captureRole"]?.GetValue<string>();
      Require(RoleOf(rawId) == "raw_source" && RoleOf(jpegId) == "processed_still", $"{order}: the ARW is the RAW source and the JPEG the processed still: {files.ToJsonString()}.");
      var values = await ValuesAsync(engine, photo!);
      Require(values["width"]?.GetValue<long>() == 1616 && values["height"]?.GetValue<long>() == 1080, $"{order}: the photo has the pixel size of the JPEG: {values.ToJsonString()}.");

      var previews = new List<SnapshotWork>();
      foreach (var job in JobsOf(engine))
      {
        previews.AddRange(engine.Snapshot(job).WorkOf("generate_thumbnails").Where(work => work.DidWork));
      }

      var twice = previews.Where(work => work.FileCopyId is { } id && (id == rawId || id == jpegId)).GroupBy(work => work.FileCopyId).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
      Require(twice.Length == 0, $"{order}: no file of the pair has its previews made twice: {string.Join(", ", twice)}.");

      var shown = await ShowAsync(engine, photo!, rawId);
      files = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(photo!)}/file-copies");
      Require(Text(files, "canonicalFileCopyId") == rawId && Text(files, "chosenBy") == "user", $"{order}: \"Show this one\" on the ARW shows it as the user's choice: {files.ToJsonString()}.");
      var chosen = await ValuesAsync(engine, photo!);
      Require(chosen["width"]?.GetValue<long>() == 1616 && chosen["height"]?.GetValue<long>() == 1080, $"{order}: the pixel size stays the JPEG's while the ARW shows: {chosen.ToJsonString()}.");

      await UndoAsync(engine, shown);
      files = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(photo!)}/file-copies");
      Require(Text(files, "canonicalFileCopyId") == jpegId && Text(files, "chosenBy") == "score", $"{order}: undo shows the JPEG again: {files.ToJsonString()}.");
      Console.WriteLine($"  RAW pair, {order}: one photo, the JPEG shown by its score, the ARW shown when chosen, the JPEG again after undo.");
    }

    return true;
  }

  /// <summary>
  /// An unrelated corpus JPEG renamed to match the RAW's filename and given the RAW's exact camera, timestamp, and
  /// exposure tags never pairs with the RAW: visual verification against the RAW preview keeps them two separate photos.
  /// </summary>
  private static async Task<bool> AnUnrelatedJpegWithCollidingNameAndTimestampNeverPairsWithARawAsync(string repoRoot, string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var camera = new PlantedFolder(Path.Combine(photos, "Camera"), repoRoot);
    var raw = camera.Photo("raw", Raw, "DSC04126.ARW");
    var unrelated = camera.Photo("unrelated", StandardPhoto, "DSC04126.JPG");
    RunExiftool(
        "-overwrite_original", "-q", "-q", "-tagsfromfile", raw.Path,
        "-IFD0:Make", "-IFD0:Model", "-ExifIFD:DateTimeOriginal", "-ExifIFD:ExposureTime", "-ExifIFD:FNumber", "-ExifIFD:ISO", "-ExifIFD:FocalLength",
        unrelated.Path);

    await using var engine = await StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(camera.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    var snapshot = engine.Snapshot(job);
    var rawPhoto = snapshot.PhotoOf(raw);
    var jpegPhoto = snapshot.PhotoOf(unrelated);
    Require(rawPhoto is not null && jpegPhoto is not null && rawPhoto != jpegPhoto, "Unrelated RAW and JPEG with colliding name and timestamp remain separate photos.");
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 2, "The library holds two active minnex items.");
    Require(engine.Scalar("SELECT COUNT(*) FROM file_copies WHERE capture_role IS NOT NULL;") == 0, "Neither file copy receives a RAW+JPEG capture role.");
    Require(engine.Scalar("SELECT COUNT(*) FROM copy_pair_decisions WHERE signal = 'raw_pair';") == 0, "No raw_pair decision is stored.");
    Console.WriteLine("  RAW + unrelated colliding JPEG: kept as two separate photos with no capture roles.");
    return true;
  }

  /// <summary>
  /// A re-encoded copy whose EXIF timestamp, camera exposure, and image counter conflict with its original joins the
  /// original into one minnex item solely on media content.
  /// </summary>
  private static async Task<bool> VisuallyMatchingCopyWithConflictingMetadataJoinsThroughImportAsync(string repoRoot, string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var originals = new PlantedFolder(Path.Combine(photos, "Originals"), repoRoot);
    var original = originals.Photo("coco", StandardPhoto, "000000540502.jpg");
    var exports = new PlantedFolder(Path.Combine(photos, "Exports"), repoRoot);
    var copy = exports.Copy(original, PlantedKind.Resaved, "reexported_copy.jpg");
    RunExiftool(
        "-overwrite_original", "-q", "-q",
        "-ExifIFD:DateTimeOriginal=2019:01:15 08:30:00",
        "-ExifIFD:ISO=1600",
        "-ExifIFD:ExposureTime=1/500",
        "-ExifIFD:FNumber=8.0",
        copy.Path);

    await using var engine = await StartWithoutModelsAsync(root);
    var parent = Path.GetDirectoryName(originals.Path)!;
    var job = await engine.ImportAsync(parent);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    var snapshot = engine.Snapshot(job);
    var photo = snapshot.PhotoOf(original);
    Require(photo is not null && snapshot.PhotoOf(copy) == photo, "The copy with conflicting EXIF timestamp and exposure joins its original.");
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 1, "Both copies form one active minnex item.");
    Require(engine.Scalar("SELECT COUNT(*) FROM copy_pair_decisions WHERE outcome = 'joined' AND signal = 'pixels';") == 1, "The pair is joined by its pixels.");
    Console.WriteLine("  Copy with conflicting metadata: joined into one photo by media content.");
    return true;
  }

  private static void RunExiftool(params string[] arguments)
  {
    var start = new ProcessStartInfo("exiftool") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    Process process;
    try
    {
      process = Process.Start(start)!;
    }
    catch (System.ComponentModel.Win32Exception)
    {
      throw new GroupSkippedException("exiftool on the PATH");
    }

    using (process)
    {
      process.StandardOutput.ReadToEnd();
      var error = process.StandardError.ReadToEnd();
      process.WaitForExit();
      Require(process.ExitCode == 0, $"exiftool failed: {error}");
    }
  }

  /// <summary>
  /// A camera photo with a title, a description, keywords and camera settings, and a copy of it at half size in another
  /// folder, imported together: one photo, and "Show this one" on the smaller file leaves every merged value as it was.
  /// </summary>
  private static async Task<bool> ShowingASmallerFileChangesNoValueAsync(string repoRoot, string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var originals = new PlantedFolder(Path.Combine(photos, "Pictures"), repoRoot);
    var original = originals.Photo("coco", "realworld/photos/coco_2017/val2017/000000001296.jpg", "000000001296.jpg");
    var copies = new PlantedFolder(Path.Combine(photos, "Smaller"), repoRoot);
    var smaller = copies.Copy(original, PlantedKind.Resized, "000000001296_small.jpg");

    await using var engine = await StartWithoutModelsAsync(root);
    var parent = Path.GetDirectoryName(originals.Path)!;
    var job = await engine.ImportAsync(parent);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);
    var photo = snapshot.PhotoOf(original);
    Require(photo is not null && snapshot.PhotoOf(smaller) == photo, "The photo and its smaller copy are one photo.");
    var smallerId = snapshot.FileOfPath[EngineImportLibrary.PathKey(smaller.Path)];

    var before = await ValuesAsync(engine, photo!);
    Require(before["cameraModel"] is not null && before["title"] is not null && before["keywords"] is not null && before["iso"] is not null, $"The photo has a camera, a title, keywords and settings: {before.ToJsonString()}.");
    await ShowAsync(engine, photo!, smallerId);
    var files = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(photo!)}/file-copies");
    Require(Text(files, "canonicalFileCopyId") == smallerId && Text(files, "chosenBy") == "user", $"The smaller file shows the photo: {files.ToJsonString()}.");
    var after = await ValuesAsync(engine, photo!);
    var changed = MergedValues.Where(name => !JsonNode.DeepEquals(before[name], after[name])).Select(name => $"{name}: {before[name]?.ToJsonString()} -> {after[name]?.ToJsonString()}").ToArray();
    Require(changed.Length == 0, $"Showing the smaller file changes no value: {string.Join("; ", changed)}.");
    Console.WriteLine("  A photo and its smaller copy: showing the smaller file changes no value.");
    return true;
  }

  /// <summary>The engine with a models folder of its own that holds no model.</summary>
  private static Task<EngineImportLibrary> StartWithoutModelsAsync(string root)
  {
    var models = Path.Combine(root, GoalFolder.Models);
    Directory.CreateDirectory(models);
    return EngineImportLibrary.StartAsync(root, new Dictionary<string, string> { [PackStoreRoot.EnvironmentName] = models });
  }

  /// <summary>"Show this one", as the compare view sends it, and the wait until the change set is brought up to date; returns the change set.</summary>
  private static async Task<string> ShowAsync(EngineImportLibrary engine, string minnexItemId, string fileCopyId)
  {
    var changeSet = await IntentAsync(engine, "showFileCopy", new { targets = new[] { minnexItemId }, payload = new { fileCopyId }, surface = "compare_files" });
    await ExactCopySplitTests.AwaitDerivedAsync(engine, new[] { changeSet }, TimeSpan.FromMinutes(10));
    return changeSet;
  }

  /// <summary>The undo of the status line, and the wait until it is brought up to date.</summary>
  private static async Task UndoAsync(EngineImportLibrary engine, string changeSetId)
  {
    var undo = await IntentAsync(engine, "undo", new { targets = Array.Empty<string>(), payload = new { changeSetId }, surface = "compare_files" });
    await ExactCopySplitTests.AwaitDerivedAsync(engine, new[] { undo }, TimeSpan.FromMinutes(10));
  }

  private static async Task<string> IntentAsync(EngineImportLibrary engine, string command, object body)
  {
    using var response = await engine.Http.PostAsJsonAsync($"/api/app/intent/{command}", body);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{command} is taken: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!["changeSetId"]!.GetValue<string>();
  }

  private static async Task<JsonObject> ValuesAsync(EngineImportLibrary engine, string minnexItemId) =>
      (await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}?include=values"))["minnexItem"]!["values"]!.AsObject();

  private static IEnumerable<string> JobsOf(EngineImportLibrary engine) =>
      JsonNode.Parse(engine.Text("SELECT json_group_array(id) FROM jobs;")!)!.AsArray().Select(id => id!.GetValue<string>());

  private static async Task<JsonObject> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path} answers: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!.AsObject();
  }

  private static string? Text(JsonObject node, string name) => node[name]?.GetValue<string>();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
