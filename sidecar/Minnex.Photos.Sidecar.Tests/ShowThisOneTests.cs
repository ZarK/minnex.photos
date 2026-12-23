using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Full-engine tests of "Show this one" without models: switching the visual copy of a photo (to a smaller copy or to
/// the RAW of a RAW+JPEG pair) queues visual_copy with no merge, time, place or weather derivations, runs no
/// fuse_metadata subtask, updates canonicalFileCopyId, and leaves every merged and effective value unchanged.
/// </summary>
internal static class ShowThisOneTests
{
  private const string RealworldPhoto = "realworld/photos/coco_2017/val2017/000000001296.jpg";
  private const string RawPhoto = "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW";

  private static readonly string[] DisallowedDerivations =
  {
    "canonical_copy", "merged_values", "effective_time", "effective_location", "inferred_place", "weather",
  };

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "realworld");
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    await GoalFolder.UseAsync("show-this-one-smaller", root => ShowingASmallerFileRunsNoFusionAsync(repoRoot, root));
    await GoalFolder.UseAsync("show-this-one-raw", root => ShowingTheRawOfAPairRunsNoFusionAsync(repoRoot, root));
  }

  private static async Task<bool> ShowingASmallerFileRunsNoFusionAsync(string repoRoot, string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var originals = new PlantedFolder(Path.Combine(photos, "Pictures"), repoRoot);
    var original = originals.Photo("coco", RealworldPhoto, "000000001296.jpg");
    var copies = new PlantedFolder(Path.Combine(photos, "Smaller"), repoRoot);
    var smaller = copies.Copy(original, PlantedKind.Resized, "000000001296_small.jpg");

    await using var engine = await StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(Path.GetDirectoryName(originals.Path)!);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);
    var photo = snapshot.PhotoOf(original);
    Require(photo is not null && snapshot.PhotoOf(smaller) == photo, "The photo and its resized copy form one photo.");
    var smallerId = snapshot.FileOfPath[EngineImportLibrary.PathKey(smaller.Path)];

    await AssertShowRunsNoFusionAsync(engine, photo!, smallerId, "resized copy");
    Console.WriteLine("  Show this one on a smaller copy: visual_copy ran with no fuse_metadata and unchanged values.");
    return true;
  }

  private static async Task<bool> ShowingTheRawOfAPairRunsNoFusionAsync(string repoRoot, string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var camera = new PlantedFolder(Path.Combine(photos, "Camera"), repoRoot);
    var raw = camera.Photo("pair", RawPhoto, "DSC04126.ARW");
    var jpeg = camera.Copy(raw, PlantedKind.CameraJpeg, "DSC04126.JPG");

    await using var engine = await StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(camera.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);
    var photo = snapshot.PhotoOf(raw);
    Require(photo is not null && snapshot.PhotoOf(jpeg) == photo, "The RAW and JPEG pair forms one photo.");
    var rawId = snapshot.FileOfPath[EngineImportLibrary.PathKey(raw.Path)];

    await AssertShowRunsNoFusionAsync(engine, photo!, rawId, "RAW of a pair");
    Console.WriteLine("  Show this one on the RAW of a pair: visual_copy ran with no fuse_metadata and unchanged values.");
    return true;
  }

  private static async Task AssertShowRunsNoFusionAsync(EngineImportLibrary engine, string minnexItemId, string targetFileCopyId, string label)
  {
    var beforeValues = await ValuesAsync(engine, minnexItemId);
    var fuseCountBefore = engine.Scalar("SELECT COUNT(*) FROM job_subtasks WHERE stage_id = 'fuse_metadata';");

    using var response = await engine.Http.PostAsJsonAsync(
        "/api/app/intent/showFileCopy",
        new { targets = new[] { minnexItemId }, payload = new { fileCopyId = targetFileCopyId }, surface = "compare_files" });
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{label}: showFileCopy failed with {(int)response.StatusCode}: {text}");
    var body = JsonNode.Parse(text)!.AsObject();
    var derivations = body["derivations"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
    Require(derivations.Contains("visual_copy"), $"{label}: derivations should include visual_copy; got {string.Join(", ", derivations)}.");
    var forbidden = DisallowedDerivations.Where(derivations.Contains).ToArray();
    Require(forbidden.Length == 0, $"{label}: derivations must not include merge/time/place/weather derivations ({string.Join(", ", forbidden)}); got {string.Join(", ", derivations)}.");

    var changeSetId = body["changeSetId"]!.GetValue<string>();
    await ExactCopySplitTests.AwaitDerivedAsync(engine, new[] { changeSetId }, TimeSpan.FromMinutes(10));

    var detail = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}?include=values");
    var item = detail["minnexItem"]!.AsObject();
    Require(item["canonicalFileCopyId"]!.GetValue<string>() == targetFileCopyId, $"{label}: canonicalFileCopyId should be {targetFileCopyId}; got {item["canonicalFileCopyId"]}.");

    var afterValues = item["values"]!.AsObject();
    var normalizedBefore = WithoutVisualOnlyFields(beforeValues);
    var normalizedAfter = WithoutVisualOnlyFields(afterValues);
    Require(
        JsonNode.DeepEquals(normalizedBefore, normalizedAfter),
        $"{label}: merged and effective values must stay unchanged.\nBefore: {normalizedBefore.ToJsonString()}\nAfter:  {normalizedAfter.ToJsonString()}");

    var fuseCountAfter = engine.Scalar("SELECT COUNT(*) FROM job_subtasks WHERE stage_id = 'fuse_metadata';");
    Require(fuseCountAfter == fuseCountBefore, $"{label}: fuse_metadata subtask count must not increase ({fuseCountBefore} -> {fuseCountAfter}).");
  }

  /// <summary>
  /// Removes fields that describe the shown picture itself (mimeType, aspectRatio, sources.canonical) so the
  /// remaining values object asserts complete equality of all merged and effective metadata.
  /// </summary>
  private static JsonObject WithoutVisualOnlyFields(JsonObject values)
  {
    var copy = values.DeepClone().AsObject();
    copy.Remove("mimeType");
    copy.Remove("aspectRatio");
    if (copy["sources"] is JsonObject sources)
    {
      sources.Remove("canonical");
    }

    return copy;
  }

  private static Task<EngineImportLibrary> StartWithoutModelsAsync(string root)
  {
    var models = Path.Combine(root, GoalFolder.Models);
    Directory.CreateDirectory(models);
    return EngineImportLibrary.StartAsync(root, new Dictionary<string, string> { [PackStoreRoot.EnvironmentName] = models });
  }

  private static async Task<JsonObject> ValuesAsync(EngineImportLibrary engine, string minnexItemId) =>
      (await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}?include=values"))["minnexItem"]!["values"]!.AsObject();

  private static async Task<JsonObject> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path} failed with {(int)response.StatusCode}: {text}");
    return JsonNode.Parse(text)!.AsObject();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
