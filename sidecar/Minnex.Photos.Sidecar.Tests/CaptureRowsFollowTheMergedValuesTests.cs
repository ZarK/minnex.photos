using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Full-engine test that the Camera and Exposure capture rows keep the minnex item's merged values after
/// switching the visual copy to a copy of the same JPEG with all APP1 metadata segments removed.
/// </summary>
internal static class CaptureRowsFollowTheMergedValuesTests
{
  private const string RealworldPhoto = "realworld/photos/coco_2017/val2017/000000001296.jpg";

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "realworld");
    await GoalFolder.UseAsync("capture-rows-merged", root => ShowingAFileWithoutCameraDataKeepsTheCaptureRowsAsync(repoRoot, root));
  }

  private static async Task<bool> ShowingAFileWithoutCameraDataKeepsTheCaptureRowsAsync(string repoRoot, string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var originals = new PlantedFolder(Path.Combine(photos, "Originals"), repoRoot);
    var original = originals.Photo("coco", RealworldPhoto, "000000001296.jpg");

    var strippedFolder = Path.Combine(photos, "Stripped");
    Directory.CreateDirectory(strippedFolder);
    var strippedPath = Path.Combine(strippedFolder, "000000001296.jpg");
    StripJpegApp1Segments(original.Path, strippedPath);

    await using var engine = await StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(photos);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    var snapshot = engine.Snapshot(job);
    var originalItemId = snapshot.PhotoOf(original);
    var strippedKey = EngineImportLibrary.PathKey(strippedPath);
    Require(
        snapshot.FileOfPath.TryGetValue(strippedKey, out var strippedFileCopyId),
        $"The APP1-stripped copy should be imported; keys: {string.Join(", ", snapshot.FileOfPath.Keys)}.");
    var strippedItemId = snapshot.PhotoOfFile.TryGetValue(strippedFileCopyId!, out var mappedItem) ? mappedItem : null;
    Require(
        originalItemId is not null && originalItemId == strippedItemId,
        $"The original and APP1-stripped copy must form one minnex item (original={originalItemId}, stripped={strippedItemId}).");

    var before = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(originalItemId!)}?include=capture,values");
    var beforeItem = before["minnexItem"]!.AsObject();
    var beforeCapture = beforeItem["capture"]!.AsObject();
    var beforeValues = beforeItem["values"]!.AsObject();
    Require(beforeCapture["state"]?.GetValue<string>() == "classified", $"Expected classified capture before switch; got {beforeCapture.ToJsonString()}.");
    Require(beforeCapture["make"] is not null && beforeCapture["model"] is not null && beforeCapture["exposure"] is not null, $"Expected merged camera and exposure before switch; got {beforeCapture.ToJsonString()}.");
    Require(beforeValues["cameraModel"] is not null, $"Expected merged cameraModel before switch; got {beforeValues.ToJsonString()}.");
    Require(beforeValues["sources"]?["camera"]?["rule"]?.GetValue<string>() == "most_specific_camera", $"Expected camera rule most_specific_camera before switch; got {beforeValues["sources"]?.ToJsonString()}.");

    var beforeCameraCounts = (await PostAsync(engine, "/api/app/library/counts", new { query = new { }, counts = new[] { new { dimension = "camera", levels = new[] { "camera:lens" } } } }))["counts"]!["camera"]!["nodes"]!;
    Require(beforeCameraCounts["camera:lens:name:28-300mm"]?.GetValue<int>() == 1, $"Expected Lens node 28-300mm count 1 before switch; got {beforeCameraCounts.ToJsonString()}.");

    using var response = await engine.Http.PostAsJsonAsync(
        "/api/app/intent/showFileCopy",
        new { targets = new[] { originalItemId }, payload = new { fileCopyId = strippedFileCopyId }, surface = "compare_files" });
    var responseText = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"showFileCopy failed with {(int)response.StatusCode}: {responseText}");
    var changeSetId = JsonNode.Parse(responseText)!["changeSetId"]!.GetValue<string>();
    await ExactCopySplitTests.AwaitDerivedAsync(engine, new[] { changeSetId }, TimeSpan.FromMinutes(10));

    var after = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(originalItemId!)}?include=capture,values");
    var afterItem = after["minnexItem"]!.AsObject();
    var afterCapture = afterItem["capture"]!.AsObject();
    var afterValues = afterItem["values"]!.AsObject();

    Require(
        afterItem["canonicalFileCopyId"]?.GetValue<string>() == strippedFileCopyId,
        $"canonicalFileCopyId should be the stripped copy {strippedFileCopyId}; got {afterItem["canonicalFileCopyId"]}.");
    Require(
        afterCapture["cameraData"]?.GetValue<bool>() == false,
        $"Shown profile should have cameraData=false after switching to the APP1-stripped copy; got {afterCapture.ToJsonString()}.");
    Require(
        JsonNode.DeepEquals(beforeCapture["make"], afterCapture["make"])
        && JsonNode.DeepEquals(beforeCapture["model"], afterCapture["model"])
        && JsonNode.DeepEquals(beforeCapture["lensName"], afterCapture["lensName"])
        && JsonNode.DeepEquals(beforeCapture["exposure"], afterCapture["exposure"])
        && JsonNode.DeepEquals(beforeValues["cameraModel"], afterValues["cameraModel"])
        && afterValues["sources"]?["camera"]?["rule"]?.GetValue<string>() == "most_specific_camera",
        $"capture.make/model/lensName/exposure and values.cameraModel must stay unchanged after showing the metadata-free copy.\nBefore capture: {beforeCapture.ToJsonString()}\nAfter capture:  {afterCapture.ToJsonString()}\nBefore values:  {beforeValues.ToJsonString()}\nAfter values:   {afterValues.ToJsonString()}");

    var afterCameraCounts = (await PostAsync(engine, "/api/app/library/counts", new { query = new { }, counts = new[] { new { dimension = "camera", levels = new[] { "camera:lens" } } } }))["counts"]!["camera"]!["nodes"]!;
    Require(afterCameraCounts["camera:lens:name:28-300mm"]?.GetValue<int>() == 1, $"Expected Lens node 28-300mm count 1 after switch; got {afterCameraCounts.ToJsonString()}.");

    Console.WriteLine("  Showing a metadata-free copy keeps capture.make, capture.model, capture.lensName, capture.exposure, values.cameraModel and camera:lens:name:28-300mm.");
    return true;
  }

  /// <summary>
  /// Writes a copy of a JPEG with every APP1 (0xFFE1) segment removed so Exif and XMP disappear while the
  /// compressed image stream stays byte-identical.
  /// </summary>
  private static void StripJpegApp1Segments(string sourcePath, string destinationPath)
  {
    var bytes = File.ReadAllBytes(sourcePath);
    Require(bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8, $"Expected JPEG SOI marker in {sourcePath}.");

    using var output = new MemoryStream(bytes.Length);
    output.Write(bytes, 0, 2);
    var offset = 2;
    var removedApp1 = 0;
    while (offset < bytes.Length)
    {
      if (bytes[offset] != 0xFF)
      {
        throw new InvalidOperationException($"Expected JPEG marker prefix 0xFF at offset {offset} in {sourcePath}.");
      }

      var markerStart = offset;
      while (offset < bytes.Length && bytes[offset] == 0xFF)
      {
        offset++;
      }

      if (offset >= bytes.Length)
      {
        output.Write(bytes, markerStart, bytes.Length - markerStart);
        break;
      }

      var marker = bytes[offset++];
      if (marker == 0xDA || marker == 0xD9)
      {
        output.Write(bytes, markerStart, bytes.Length - markerStart);
        break;
      }

      if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
      {
        output.Write(bytes, markerStart, offset - markerStart);
        continue;
      }

      Require(offset + 2 <= bytes.Length, $"Truncated JPEG segment length for marker 0xFF{marker:X2} in {sourcePath}.");
      var length = (bytes[offset] << 8) | bytes[offset + 1];
      Require(length >= 2 && offset + length <= bytes.Length, $"Invalid JPEG segment length {length} for marker 0xFF{marker:X2} in {sourcePath}.");
      var segmentEnd = offset + length;
      if (marker == 0xE1)
      {
        removedApp1++;
      }
      else
      {
        output.Write(bytes, markerStart, segmentEnd - markerStart);
      }

      offset = segmentEnd;
    }

    Require(removedApp1 > 0, $"Expected at least one APP1 segment to strip from {sourcePath}.");
    File.WriteAllBytes(destinationPath, output.ToArray());
  }

  private static Task<EngineImportLibrary> StartWithoutModelsAsync(string root)
  {
    var models = Path.Combine(root, GoalFolder.Models);
    Directory.CreateDirectory(models);
    return EngineImportLibrary.StartAsync(root, new Dictionary<string, string> { [PackStoreRoot.EnvironmentName] = models });
  }

  private static async Task<JsonObject> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path} failed with {(int)response.StatusCode}: {text}");
    return JsonNode.Parse(text)!.AsObject();
  }

  private static async Task<JsonObject> PostAsync(EngineImportLibrary engine, string path, object body)
  {
    using var response = await engine.Http.PostAsJsonAsync(path, body);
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
