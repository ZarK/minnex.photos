using System.Text.Json.Nodes;

/// <summary>
/// An import on the engine with the installed tools of a JPEG named .dng and a text named .jpg: the JPEG is a photo with
/// its previews and its original is served as a JPEG; the text is no photo and no failed file of the import.
/// </summary>
internal static class TypeFromContentImportTests
{
  public static Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "import-10k");
    TestResources.RequireCorpus(repoRoot, "negative");
    return GoalFolder.UseAsync("typed", root => AJpegNamedDngIsAPhotoAndATextNamedJpgIsNoneAsync(repoRoot, root));
  }

  private static async Task<bool> AJpegNamedDngIsAPhotoAndATextNamedJpgIsNoneAsync(string repoRoot, string root)
  {
    var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Typed");
    Directory.CreateDirectory(folder);
    File.Copy(Path.Combine(repoRoot, "testdata", "corpora", "import-10k", "photos", "raw_pixls_us", "dng", "raw_pixls_us_dng_3978.dng"), Path.Combine(folder, "IMG_3978.dng"));
    File.Copy(Path.Combine(repoRoot, "testdata", "corpora", "negative", "photos", "minnex_fixtures", "negative", "plain_text.jpg"), Path.Combine(folder, "plain_text.jpg"));

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(folder);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items;") == 1, "The import makes one photo: the text named .jpg is none.");
    var photo = engine.Text("SELECT id FROM minnex_items;")!;
    var profile = engine.Text("SELECT p.format_kind || '|' || p.format FROM capture_profiles AS p JOIN minnex_items AS m ON m.shown_revision_id = p.revision_id WHERE m.id = $id;", ("$id", photo));
    Require(profile == "photo|jpeg", $"The JPEG named .dng is classified as a JPEG photo, not as RAW; got {profile}.");
    Require(engine.Scalar("SELECT COUNT(*) FROM thumbnail_artifacts AS t JOIN minnex_items AS m ON m.shown_revision_id = t.revision_id WHERE m.id = $id;", ("$id", photo)) > 0,
        "The JPEG named .dng gets its previews.");

    using var content = await engine.Http.GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(photo)}/content");
    Require((int)content.StatusCode == 200 && content.Content.Headers.ContentType?.MediaType == "image/jpeg",
        $"The original of the JPEG named .dng is served as image/jpeg; got {(int)content.StatusCode} {content.Content.Headers.ContentType}.");

    using var problemsResponse = await engine.Http.GetAsync($"/api/app/imports/{Uri.EscapeDataString(job)}/problems");
    var problems = JsonNode.Parse(await problemsResponse.Content.ReadAsStringAsync())!;
    Require(problemsResponse.IsSuccessStatusCode && problems["failed"]!["total"]!.GetValue<long>() == 0, $"No file of the import failed: {problems.ToJsonString()}.");
    Require(engine.Scalar("SELECT COUNT(*) FROM not_media_files;") == 1, "The text named .jpg is recorded as no media.");
    Console.WriteLine($"  A JPEG named .dng: {profile}, previews, served as image/jpeg; the text named .jpg is no photo and no failed file.");
    return true;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
