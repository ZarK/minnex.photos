using System.Text.Json.Nodes;

/// <summary>
/// Real corpus imports proving visual copy quality scoring and stored score breakdowns through
/// <c>GET /api/app/minnex-items/{id}/file-copies</c>: full/half/quarter JPEG copies and a RAW+JPEG pair.
/// </summary>
internal static class VisualCopyScoreImportTests
{
  private const string RealworldPhoto = "realworld/photos/coco_2017/val2017/000000000285.jpg";
  private const string StandardPhoto = "standard/photos/coco_2017/val2017/000000540502.jpg";
  private const string Raw = "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW";

  public static async Task RunAsync(string repoRoot)
  {
    var photo = File.Exists(Path.Combine(repoRoot, "testdata", "corpora", RealworldPhoto.Replace('/', Path.DirectorySeparatorChar)))
        ? RealworldPhoto
        : StandardPhoto;
    if (photo == StandardPhoto)
    {
      TestResources.RequireCorpus(repoRoot, "standard");
    }

    TestResources.RequireCorpus(repoRoot, "extended-formats");
    await GoalFolder.UseAsync("visual-score-resizes", root => FullHalfAndQuarterCopiesRankByWeightedScoreAsync(repoRoot, root, photo));
    await GoalFolder.UseAsync("visual-score-raw-pair", root => RawPairScoresOnlyTheProcessedStillAsync(repoRoot, root));
  }

  private static async Task<bool> FullHalfAndQuarterCopiesRankByWeightedScoreAsync(string repoRoot, string root, string photo)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var full = folder.Photo("bear", photo, "full/IMG_0285.jpg");
    var mail = folder.Copy(full, PlantedKind.Resized, "mail/IMG_0285.jpg");
    var web = folder.Copy(mail, PlantedKind.Resized, "web/IMG_0285.jpg");

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(folder.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    var snapshot = engine.Snapshot(job);
    var photoId = snapshot.PhotoOf(full);
    Require(
        photoId is not null && snapshot.PhotoOf(mail) == photoId && snapshot.PhotoOf(web) == photoId
            && engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 1,
        "Full, mail, and web copies join into one minnex item.");

    var fullId = snapshot.FileOfPath[EngineImportLibrary.PathKey(full.Path)];
    var mailId = snapshot.FileOfPath[EngineImportLibrary.PathKey(mail.Path)];
    var webId = snapshot.FileOfPath[EngineImportLibrary.PathKey(web.Path)];

    var view = await FileCopiesAsync(engine, photoId!);
    Require(
        Text(view, "canonicalFileCopyId") == fullId && Text(view, "chosenBy") == "score",
        $"The full-resolution copy is chosen by score: {view.ToJsonString()}");

    var byId = view["fileCopies"]!.AsArray()
        .Select(node => node!.AsObject())
        .ToDictionary(node => Text(node, "fileCopyId")!, StringComparer.Ordinal);
    Require(byId.Count == 3, "All three copies appear in fileCopies.");

    var fullScore = byId[fullId]["showScore"]!.GetValue<double>();
    var mailScore = byId[mailId]["showScore"]!.GetValue<double>();
    var webScore = byId[webId]["showScore"]!.GetValue<double>();
    Require(
        fullScore > mailScore && mailScore > webScore,
        $"Expected full ({fullScore}) > mail ({mailScore}) > web ({webScore}): {view.ToJsonString()}");

    foreach (var (id, node) in byId)
    {
      var breakdown = node["scoreBreakdown"]?.AsObject()
          ?? throw new InvalidOperationException($"Copy {id} has no scoreBreakdown.");
      foreach (var factor in new[] { "format", "pixel", "size", "source", "filename", "folder" })
      {
        Require(breakdown[factor]?.AsObject() is { } f && f["weight"] is not null && f["value"] is not null, $"{id}: breakdown contains {factor}.");
      }

      var parts = breakdown["format"]!["parts"]?.AsObject()
          ?? throw new InvalidOperationException($"{id}: format breakdown lacks parts.");
      foreach (var part in new[] { "raw", "bitDepth", "lossless", "colorProfile", "chroma", "alphaHdr", "decode" })
      {
        Require(parts[part] is not null, $"{id}: format parts contains {part}.");
      }

      Require(parts["decode"]!.GetValue<double>() == 1d, $"{id}: decoded JPEG has decode part 1.");
      Require(parts["bitDepth"]!.GetValue<double>() == 1d, $"{id}: 8-bit JPEG has bitDepth part 1 from profile.");
    }

    Console.WriteLine($"  Visual copy score import (full/mail/web): full={fullScore:F2} > mail={mailScore:F2} > web={webScore:F2}.");
    return true;
  }

  private static async Task<bool> RawPairScoresOnlyTheProcessedStillAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Camera"), repoRoot);
    var raw = folder.Photo("pair", Raw, "DSC04126.ARW");
    var jpeg = folder.Copy(raw, PlantedKind.CameraJpeg, "DSC04126.JPG");

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(folder.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    var snapshot = engine.Snapshot(job);
    var photoId = snapshot.PhotoOf(raw);
    Require(
        photoId is not null && snapshot.PhotoOf(jpeg) == photoId
            && engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 1,
        "The RAW and its camera JPEG join into one minnex item.");

    var rawId = snapshot.FileOfPath[EngineImportLibrary.PathKey(raw.Path)];
    var jpegId = snapshot.FileOfPath[EngineImportLibrary.PathKey(jpeg.Path)];

    var view = await FileCopiesAsync(engine, photoId!);
    Require(
        Text(view, "canonicalFileCopyId") == jpegId && Text(view, "chosenBy") == "score",
        $"The camera JPEG is the visual copy by score: {view.ToJsonString()}");

    var byId = view["fileCopies"]!.AsArray()
        .Select(node => node!.AsObject())
        .ToDictionary(node => Text(node, "fileCopyId")!, StringComparer.Ordinal);
    Require(byId[jpegId]["showScore"] is not null && byId[jpegId]["scoreBreakdown"] is not null, "The JPEG has a stored score and breakdown.");
    Require(byId[rawId]["showScore"] is null && byId[rawId]["scoreBreakdown"] is null, "The RAW of the pair has null showScore and null scoreBreakdown.");

    Console.WriteLine($"  Visual copy score import (RAW+JPEG): JPEG scored ({byId[jpegId]["showScore"]}), ARW unscored (null).");
    return true;
  }

  private static async Task<JsonObject> FileCopiesAsync(EngineImportLibrary engine, string minnexItemId)
  {
    using var response = await engine.Http.GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}/file-copies");
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"GET file-copies failed: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!.AsObject();
  }

  private static string? Text(JsonObject node, string property) => node[property]?.GetValue<string>();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
