using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Imports on the engine with the installed tools and no models: an XMP file beside a photo that changed while the photo
/// did not is read at the next import of the folder, and what it says reaches the photo.
/// </summary>
internal static class CompanionFilesImportTests
{
  private const string Subject = "<dc:subject><rdf:Bag><rdf:li>harbour</rdf:li></rdf:Bag></dc:subject>";

  public static async Task RunAsync(string repoRoot)
  {
    CompanionCorpus.Require(repoRoot);
    RequireExiftool();
    await GoalFolder.UseAsync("companion", root => AChangedXmpSidecarIsReadAtTheNextImportAsync(repoRoot, root));
    await GoalFolder.UseAsync("apple-hidden", root => ARecordThatSaysHiddenKeepsThePhotoOutOfTheLibraryAsync(repoRoot, root));
  }

  /// <summary>
  /// Three photos: one with no record, one whose osxphotos record says hidden from the start, and one whose record says
  /// not hidden. The first import keeps only the hidden one out of the Library. After the record of the third says hidden,
  /// the next import keeps that photo out too, although the photo itself is unchanged; the setting that shows such photos
  /// brings both back and the setting that hides them takes both out again; and a record that no longer says hidden
  /// brings its photo back at the next import. The records are made up from a public osxphotos test record.
  /// </summary>
  private static async Task<bool> ARecordThatSaysHiddenKeepsThePhotoOutOfTheLibraryAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Export"), repoRoot);
    folder.Photo("plain", "standard/photos/coco_2017/val2017/000000540502.jpg", "plain.jpg");
    folder.Photo("first", "standard/photos/coco_2017/val2017/000000350148.jpg", "first.jpg");
    CompanionCorpus.PlantCameraJpeg(repoRoot, folder.Path, "later.jpg");
    WriteRecord(repoRoot, folder.Path, "first.jpg", "A1111111-0000-4000-8000-000000000001", hidden: true);
    var record = WriteRecord(repoRoot, folder.Path, "later.jpg", "A1111111-0000-4000-8000-000000000002", hidden: false);

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    await ImportAsync(engine, folder.Path);
    string PhotoAt(string name) => engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path LIKE $name;", ("$name", "%" + name))!;
    var (plain, first, later) = (PhotoAt("plain.jpg"), PhotoAt("first.jpg"), PhotoAt("later.jpg"));
    var laterCopy = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%later.jpg';")!;
    var revision = engine.Text("SELECT active_revision_id FROM file_copies WHERE id = $copy;", ("$copy", laterCopy))!;
    Require(HiddenOf(engine, first) == "1" && HiddenOf(engine, later) == "0", "The first import keeps what each record says about hidden.");
    await WaitForShownAsync(engine, new[] { plain, later }, "After the first import the Library shows the photo with no record and the one whose record says not hidden, and not the one whose record says hidden");

    WriteRecord(repoRoot, folder.Path, "later.jpg", "A1111111-0000-4000-8000-000000000002", hidden: true);
    var second = await ImportAsync(engine, folder.Path);
    Require(engine.Text("SELECT outcome FROM discovered_files WHERE job_id = $job AND file_copy_id = $copy;", ("$job", second), ("$copy", laterCopy)) == "unfinished"
        && engine.Text("SELECT active_revision_id FROM file_copies WHERE id = $copy;", ("$copy", laterCopy)) == revision,
        "The second import reads the photo beside the changed record again, with its active revision.");
    Require(HiddenOf(engine, later) == "1", "The record that now says hidden is the record the library keeps for the photo.");
    await WaitForShownAsync(engine, new[] { plain }, "After the record says hidden, the Library shows only the photo with no record");
    var summary = await GetAsync(engine, "/api/app/library/summary");
    Require(summary["itemCount"]!.GetValue<int>() == 1, $"The library summary counts the one photo that shows: {summary.ToJsonString()}.");

    await SetAppleHiddenAsync(engine, "show");
    await WaitForShownAsync(engine, new[] { plain, first, later }, "With photos hidden in Apple Photos shown, the Library shows all three");
    await SetAppleHiddenAsync(engine, "hide");
    await WaitForShownAsync(engine, new[] { plain }, "With them hidden again, the Library shows only the photo with no record");

    WriteRecord(repoRoot, folder.Path, "later.jpg", "A1111111-0000-4000-8000-000000000002", hidden: false);
    await ImportAsync(engine, folder.Path);
    Require(HiddenOf(engine, later) == "0", "The record that no longer says hidden is the record the library keeps for the photo.");
    await WaitForShownAsync(engine, new[] { plain, later }, "After the record no longer says hidden, the Library shows the photo again");

    WriteRecord(repoRoot, folder.Path, "later.jpg", "A1111111-0000-4000-8000-000000000002", hidden: true);
    await ImportAsync(engine, folder.Path);
    await WaitForShownAsync(engine, new[] { plain }, "After the record says hidden once more, the Library shows only the photo with no record");
    File.Delete(record);
    await ImportAsync(engine, folder.Path);
    Require(HiddenOf(engine, later) is null, "A photo whose record is gone has no record.");
    await WaitForShownAsync(engine, new[] { plain, later }, "A photo whose record that said hidden is gone shows again");
    Console.WriteLine("  A record that says hidden keeps its photo out of the Library at the first import and at a later one; the setting, a changed record and a removed record bring it back.");
    return true;
  }

  /// <summary>
  /// Writes a made-up osxphotos record beside a photo: the public record of the osxphotos project's wedding photo with
  /// another id, the photo's name and the hidden state wanted. Its time is later at each writing. Returns its path.
  /// </summary>
  private static string WriteRecord(string repoRoot, string folder, string photo, string uuid, bool hidden)
  {
    var record = JsonNode.Parse(File.ReadAllText(CompanionCorpus.OsxphotosRecord(repoRoot)))!.AsObject();
    record["uuid"] = uuid;
    record["original_filename"] = photo;
    record["hidden"] = hidden;
    record["visible"] = !hidden;
    var path = Path.Combine(folder, photo + ".osxphotos.json");
    var time = File.Exists(path) ? File.GetLastWriteTimeUtc(path).AddMinutes(1) : new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    File.WriteAllText(path, record.ToJsonString());
    File.SetLastWriteTimeUtc(path, time);
    return path;
  }

  /// <summary>What the record of the photo's file copy says about hidden, as the library keeps it; null without a record.</summary>
  private static string? HiddenOf(EngineImportLibrary engine, string minnexItemId) =>
      engine.Text("SELECT CAST(hidden AS TEXT) FROM item_apple_records WHERE minnex_item_id = $id;", ("$id", minnexItemId));

  private static async Task SetAppleHiddenAsync(EngineImportLibrary engine, string value)
  {
    using var response = await engine.Http.PostAsJsonAsync("/api/app/intent/settings.set", new { surface = "settings", payload = new { key = "apple.hidden", value } });
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The setting is stored: {(int)response.StatusCode} {body}");
  }

  /// <summary>Reads the Library every 500 ms for at most 30 s until the photos it shows are the photos wanted.</summary>
  private static async Task WaitForShownAsync(EngineImportLibrary engine, string[] wanted, string what)
  {
    var deadline = DateTime.UtcNow.AddSeconds(30);
    string[] shown;
    while (true)
    {
      using var response = await engine.Http.PostAsync("/api/app/query", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
      var body = await response.Content.ReadAsStringAsync();
      Require(response.IsSuccessStatusCode, $"The Library answers: {(int)response.StatusCode} {body}");
      var members = JsonNode.Parse(body)!["columns"]?["members"]?.AsArray().Select(value => value!.GetValue<long>()).ToArray() ?? Array.Empty<long>();
      shown = members.Select(ordinal => engine.Text("SELECT id FROM minnex_items WHERE ordinal = $ordinal;", ("$ordinal", ordinal)) ?? $"ordinal:{ordinal}").ToArray();
      if (shown.Order(StringComparer.Ordinal).SequenceEqual(wanted.Order(StringComparer.Ordinal)) || DateTime.UtcNow >= deadline)
      {
        break;
      }

      await Task.Delay(500);
    }

    Require(shown.Order(StringComparer.Ordinal).SequenceEqual(wanted.Order(StringComparer.Ordinal)), $"{what}; it shows {string.Join(", ", shown)} and not {string.Join(", ", wanted)}.");
  }

  private static async Task<JsonNode> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!;
  }

  /// <summary>
  /// A photo with an XMP file beside it and a photo without: after the XMP file gains a keyword, the next import of the
  /// folder reads the photo again, its keyword reaches the photo while its title stays, the scan keeps the stamp of the
  /// changed file, and the photo without an XMP file is unchanged. A third import leaves the keyword as it is.
  /// </summary>
  /// <remarks>
  /// Without models every photo has steps left blocked, so every import runs every photo again (the rule an unfinished
  /// photo runs again by): this test proves what the changed file does to the photo; the Library identity tests prove
  /// that a photo runs again only for a changed file beside it.
  /// </remarks>
  private static async Task<bool> AChangedXmpSidecarIsReadAtTheNextImportAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    CompanionCorpus.PlantCameraJpeg(repoRoot, folder.Path, "dive.jpg");
    folder.Photo("plain", "standard/photos/coco_2017/val2017/000000540502.jpg", "plain.jpg");
    var xmp = Path.Combine(folder.Path, "dive.xmp");
    File.Copy(CompanionCorpus.Xmp(repoRoot), xmp);

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var first = await ImportAsync(engine, folder.Path);
    var dive = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path LIKE '%dive.jpg';")!;
    var diveCopy = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%dive.jpg';")!;
    var plain = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path LIKE '%plain.jpg';")!;
    Require(engine.Text("SELECT title FROM minnex_items WHERE id = $id;", ("$id", dive)) == "Test Image", $"The first import takes the title of the XMP file; job {first}.");
    Require(Keywords(engine, dive)?.Contains("harbour", StringComparison.Ordinal) != true, "The photo has no keyword harbour before the XMP file says it.");
    var plainBefore = Row(engine, plain);

    var text = File.ReadAllText(xmp);
    Require(text.Contains("</dc:title>", StringComparison.Ordinal), "The XMP file has a title element.");
    File.WriteAllText(xmp, text.Replace("</dc:title>", "</dc:title>" + Subject, StringComparison.Ordinal));
    var second = await ImportAsync(engine, folder.Path);

    Require(engine.Text("SELECT outcome FROM discovered_files WHERE job_id = $job AND file_copy_id = $copy;", ("$job", second), ("$copy", diveCopy)) == "unfinished",
        "The second import reads the photo beside the changed XMP file again, with its active revision.");
    Require(engine.Text("SELECT stamp FROM companion_file_stamps WHERE file_copy_id = $copy;", ("$copy", diveCopy)) == ListedStamp(xmp),
        "The scan keeps the stamp of the changed XMP file.");
    var evidence = engine.Text("""
        SELECT json(e.doc) FROM file_evidence AS e
        JOIN file_copies AS c ON c.active_revision_id = e.revision_id
        WHERE c.minnex_item_id = $id;
        """, ("$id", dive));
    Require(evidence?.Contains("harbour", StringComparison.Ordinal) == true, "The evidence of the photo holds the keyword of the XMP file.");
    var keywords = Keywords(engine, dive);
    Require(keywords?.Contains("harbour", StringComparison.Ordinal) == true, $"The photo has the keyword of the XMP file; got {keywords}.");
    Require(engine.Text("SELECT title FROM minnex_items WHERE id = $id;", ("$id", dive)) == "Test Image", "The photo keeps the title of the XMP file.");
    var shown = await DetailKeywordsAsync(engine, dive);
    Require(shown is JsonArray list && list.Select(word => word?.GetValue<string>()).Contains("harbour"),
        $"The photo's detail gives its keywords as a list, as its Keywords row reads them; got {shown?.ToJsonString()}.");
    Require(Row(engine, plain) == plainBefore, $"The photo without an XMP file is unchanged; before {plainBefore}, after {Row(engine, plain)}.");

    await ImportAsync(engine, folder.Path);
    Require(Keywords(engine, dive) == keywords && engine.Text("SELECT title FROM minnex_items WHERE id = $id;", ("$id", dive)) == "Test Image", "A third import leaves the keyword and the title as they are.");
    Console.WriteLine($"  A changed XMP file beside an unchanged photo is read at the next import: keywords {keywords}, title Test Image.");
    return true;
  }

  private static string? Keywords(EngineImportLibrary engine, string minnexItemId) =>
      engine.Text("SELECT keywords FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));

  /// <summary>The keywords of a photo as its detail gives them to the photo panel.</summary>
  private static async Task<JsonNode?> DetailKeywordsAsync(EngineImportLibrary engine, string minnexItemId)
  {
    using var response = await engine.Http.GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}?include=values");
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The photo's detail answers: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!["minnexItem"]!["values"]!["keywords"];
  }

  /// <summary>The stamp of an XMP file beside a photo of the same stem, as a listing of its folder sees it.</summary>
  private static string ListedStamp(string xmp)
  {
    var entry = Minnex.Photos.Sidecar.FileSystemListing.List(Path.GetDirectoryName(xmp)!).Entries.Single(entry => entry.Name == Path.GetFileName(xmp));
    return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"xmp_stem={entry.Size}:{entry.ModifiedTicks}");
  }

  private static async Task<string> ImportAsync(EngineImportLibrary engine, string folder)
  {
    var jobId = await engine.ImportAsync(folder);
    await engine.WatchAsync(jobId, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    return jobId;
  }

  /// <summary>
  /// Every value of a photo's row, as JSON, without the time it was last written: without models every photo runs again
  /// at every import, which writes its row again with the same values.
  /// </summary>
  private static string Row(EngineImportLibrary engine, string minnexItemId)
  {
    var columns = engine.Text("SELECT group_concat(name, ', ') FROM pragma_table_info('minnex_items') WHERE name <> 'updated_at';")!;
    return engine.Text($"SELECT json_array({columns}) FROM minnex_items WHERE id = $id;", ("$id", minnexItemId))!;
  }

  private static void RequireExiftool()
  {
    try
    {
      using var tool = Process.Start(new ProcessStartInfo("exiftool", "-ver") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
      tool.StandardOutput.ReadToEnd();
      tool.WaitForExit();
    }
    catch (System.ComponentModel.Win32Exception)
    {
      throw new GroupSkippedException("exiftool on the PATH");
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
