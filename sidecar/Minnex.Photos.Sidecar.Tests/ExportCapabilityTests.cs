using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// The capabilities of exports and of job controls, as a script or an assistant uses them: a preview writes nothing and
/// lists what the start then writes, a dry run starts nothing, a repeated key starts no second job, albums are found by
/// name, a failed write is reported with its files and written by "Try these again", and the engine's refusals keep
/// their codes. Twenty public photos of the realworld corpus, in two folders.
/// </summary>
internal static class ExportCapabilityTests
{
  private const string Coco = "photos/coco_2017/val2017";
  private static readonly string[] EveryState = { "creating", "pending", "running", "paused", "resuming", "cancelling", "completed", "completed_with_errors", "failed", "cancelled" };

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "realworld");
    await GoalFolder.UseAsync("export-capabilities", root => ExportsThroughTheCapabilitiesAsync(repoRoot, root));
  }

  /// <summary>
  /// The engine's answers played to a capability: a 400 and a 409 keep their meaning, and the job controls send their
  /// PATCH, say what a repeat found, and refuse a job in another state.
  /// </summary>
  public static async Task RunRefusalsAsync()
  {
    var folder = Path.Combine(Path.GetTempPath(), "export-target");
    var refusedInput = await ProblemAsync(Played((_, _) => (400, """{"error":{"code":"VALIDATION_ERROR","message":"layout must be source_folders, albums or template.","details":{"field":"layout"}}}""")).Capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder });
    Require(refusedInput is { Code: "invalid_input", Message: "layout must be source_folders, albums or template." }, $"A 400 of the engine is invalid_input with its message: {Describe(refusedInput)}.");
    var refusedNow = await ProblemAsync(Played((_, _) => (409, """{"error":{"code":"export_not_ready","message":"3 photos are still being added. Start the export when they are done."}}""")).Capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder });
    Require(refusedNow is { Code: "conflict", Message: "3 photos are still being added. Start the export when they are done." }, $"A 409 of the engine is conflict with its message: {Describe(refusedNow)}.");

    // The options reach the engine as given; a value that is not a boolean is refused with its field.
    var previewed = Played((_, path) => path.StartsWith("/api/app/exports/preview/", StringComparison.Ordinal)
        ? (200, """{"previewId":"preview_1","page":{"limit":100,"offset":0,"total":0},"rows":[]}""")
        : (200, """{"previewId":"preview_1","items":0,"files":0,"bytes":0}"""));
    foreach (var id in new[] { "photos.exports.preview", "photos.exports.start" })
    {
      var options = new JsonObject
      {
        ["view"] = new JsonObject(),
        ["folder"] = folder,
        ["includeHidden"] = true,
        ["includeBlurred"] = false,
        ["includeSensitive"] = true,
        ["embedMetadataInFiles"] = true,
        ["includeCompanionRaw"] = true,
        ["editedVersions"] = false,
        ["aiValues"] = false,
        ["allRegions"] = true,
      };
      if (id == "photos.exports.start")
      {
        options["dryRun"] = true;
      }

      await RunAsync(previewed.Capabilities, id, options);
      var sent = previewed.Bodies.Last(body => body.Path == "/api/app/exports/preview").Body!;
      Require(sent["includeHidden"]!.GetValue<bool>() && !sent["includeBlurred"]!.GetValue<bool>() && sent["includeSensitive"]!.GetValue<bool>()
          && sent["embedMetadataInFiles"]!.GetValue<bool>() && sent["includeCompanionRaw"]!.GetValue<bool>() && !sent["editedVersions"]!.GetValue<bool>()
          && !sent["aiValues"]!.GetValue<bool>() && sent["allRegions"]!.GetValue<bool>(),
          $"{id} passes the options on: {sent.ToJsonString()}.");
    }

    var plain = Played((_, path) => path.StartsWith("/api/app/exports/preview/", StringComparison.Ordinal)
        ? (200, """{"previewId":"preview_1","page":{"limit":100,"offset":0,"total":0},"rows":[]}""")
        : (200, """{"previewId":"preview_1","items":0,"files":0,"bytes":0,"settings":{"folder":"C:\\export","layout":"source_folders"}}"""));
    await RunAsync(plain.Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder });
    var bare = plain.Bodies.Single(body => body.Path == "/api/app/exports/preview").Body!.AsObject();
    Require(!bare.ContainsKey("target") && !bare.ContainsKey("layout") && !bare.ContainsKey("sidecar")
        && !bare.ContainsKey("includeHidden") && !bare.ContainsKey("includeBlurred") && !bare.ContainsKey("includeSensitive")
        && !bare.ContainsKey("embedMetadataInFiles") && !bare.ContainsKey("includeCompanionRaw") && !bare.ContainsKey("editedVersions")
        && !bare.ContainsKey("aiValues") && !bare.ContainsKey("allRegions"),
        $"Omitted target, layout, sidecar, and options are not sent: {bare.ToJsonString()}.");

    // Target is optional and forwarded when given; layout and sidecar are sent only when given so target defaults apply on the engine.
    await RunAsync(plain.Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["target"] = "apple_photos_osxphotos" });
    var osxSent = plain.Bodies.Last(body => body.Path == "/api/app/exports/preview").Body!.AsObject();
    Require(osxSent["target"]?.GetValue<string>() == "apple_photos_osxphotos" && !osxSent.ContainsKey("layout") && !osxSent.ContainsKey("sidecar"),
        $"apple_photos_osxphotos without layout/sidecar sends target and omits layout and sidecar: {osxSent.ToJsonString()}.");
    await RunAsync(plain.Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["target"] = "apple_photos_osxphotos", ["layout"] = "source_folders", ["sidecar"] = "xmp" });
    var overrideSent = plain.Bodies.Last(body => body.Path == "/api/app/exports/preview").Body!.AsObject();
    Require(overrideSent["target"]?.GetValue<string>() == "apple_photos_osxphotos" && overrideSent["layout"]?.GetValue<string>() == "source_folders" && overrideSent["sidecar"]?.GetValue<string>() == "xmp",
        $"Explicit layout and sidecar are forwarded alongside target: {overrideSent.ToJsonString()}.");
    var badSidecarType = await ProblemAsync(plain.Capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["sidecar"] = 42 });
    Require(badSidecarType is { Code: "invalid_input", Field: "sidecar" }, $"Non-string sidecar is refused with field sidecar: {Describe(badSidecarType)}.");
    var badSidecarValue = await ProblemAsync(Played((_, _) => (400, """{"error":{"code":"VALIDATION_ERROR","message":"sidecar must be xmp.","details":{"field":"sidecar"}}}""")).Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["sidecar"] = "exiftool_json" });
    Require(badSidecarValue is { Code: "invalid_input", Field: "sidecar", Message: "sidecar must be xmp." }, $"Unknown sidecar engine refusal becomes invalid_input on field sidecar: {Describe(badSidecarValue)}.");
    var badTargetType = await ProblemAsync(plain.Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["target"] = 3 });
    Require(badTargetType is { Code: "invalid_input", Field: "target" }, $"Non-string target is refused with field target: {Describe(badTargetType)}.");
    var badTargetValue = await ProblemAsync(Played((_, _) => (400, """{"error":{"code":"VALIDATION_ERROR","message":"target must be one of apple_photos, apple_photos_osxphotos, google_photos, lightroom, generic.","details":{"field":"target"}}}""")).Capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["target"] = "lightroom_classic" });
    Require(badTargetValue is { Code: "invalid_input", Field: "target" }, $"Unknown target engine refusal becomes invalid_input on field target: {Describe(badTargetValue)}.");
    var dryWithSettings = await RunAsync(plain.Capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["dryRun"] = true });
    Require(dryWithSettings["settings"]?["layout"]?.GetValue<string>() == "source_folders", $"dryRun returns preview settings: {dryWithSettings.ToJsonString()}.");
    var reportWithTarget = await RunAsync(Played((_, _) => (200, """{"jobId":"job_1","state":"completed","targetFolder":"C:\\export","settings":{"target":"apple_photos_osxphotos","layout":"albums"},"counts":{"items":1,"files":2,"written":1,"notWritten":0},"failed":[],"notExported":[]}""")).Capabilities, "photos.exports.get", new JsonObject { ["id"] = "job_1" });
    Require(reportWithTarget["target"]?.GetValue<string>() == "apple_photos_osxphotos", $"photos.exports.get returns target from settings: {reportWithTarget.ToJsonString()}.");
    var notBoolean = await ProblemAsync(previewed.Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["includeHidden"] = 1 });
    Require(notBoolean is { Code: "invalid_input", Field: "includeHidden" }, $"includeHidden 1 is refused with its field: {Describe(notBoolean)}.");
    var badEmbed = await ProblemAsync(previewed.Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["embedMetadataInFiles"] = "yes" });
    Require(badEmbed is { Code: "invalid_input", Field: "embedMetadataInFiles" }, $"embedMetadataInFiles non-boolean is refused with its field: {Describe(badEmbed)}.");
    var badRaw = await ProblemAsync(previewed.Capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["includeCompanionRaw"] = 1 });
    Require(badRaw is { Code: "invalid_input", Field: "includeCompanionRaw" }, $"includeCompanionRaw non-boolean is refused with its field: {Describe(badRaw)}.");
    var badEdited = await ProblemAsync(previewed.Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["editedVersions"] = "yes" });
    Require(badEdited is { Code: "invalid_input", Field: "editedVersions" }, $"editedVersions non-boolean is refused with its field: {Describe(badEdited)}.");
    var badAi = await ProblemAsync(previewed.Capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["aiValues"] = "yes" });
    Require(badAi is { Code: "invalid_input", Field: "aiValues" }, $"aiValues non-boolean is refused with its field: {Describe(badAi)}.");
    var badRegions = await ProblemAsync(previewed.Capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["allRegions"] = 1 });
    Require(badRegions is { Code: "invalid_input", Field: "allRegions" }, $"allRegions non-boolean is refused with its field: {Describe(badRegions)}.");
    var withPhotos = await ProblemAsync(Played((_, _) => (400, """{"error":{"code":"VALIDATION_ERROR","message":"includeHidden is for an export of albums or a view. A list of photos is exported as it is given.","details":{"field":"includeHidden"}}}""")).Capabilities, "photos.exports.preview", new JsonObject { ["photos"] = new JsonArray("minnex_item_a"), ["folder"] = folder, ["includeHidden"] = true });
    Require(withPhotos is { Code: "invalid_input", Field: "includeHidden", Message: "includeHidden is for an export of albums or a view. A list of photos is exported as it is given." }, $"The engine's refusal of an option with photos keeps its field: {Describe(withPhotos)}.");

    // Template layout forwards folderTemplate (including empty string) and fileNameTemplate.
    var templated = Played((_, path) => path.StartsWith("/api/app/exports/preview/", StringComparison.Ordinal)
        ? (200, """{"previewId":"preview_1","page":{"limit":100,"offset":0,"total":0},"rows":[]}""")
        : (200, """{"previewId":"preview_1","items":0,"files":0,"bytes":0}"""));
    await RunAsync(templated.Capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = folder, ["layout"] = "template", ["folderTemplate"] = "", ["fileNameTemplate"] = "{file_name}" });
    var sentTemplate = templated.Bodies.Single(body => body.Path == "/api/app/exports/preview").Body!.AsObject();
    Require(sentTemplate["layout"]!.GetValue<string>() == "template" && sentTemplate["folderTemplate"]!.GetValue<string>() == string.Empty && sentTemplate["fileNameTemplate"]!.GetValue<string>() == "{file_name}",
        $"Template fields (including empty folderTemplate) reach the engine: {sentTemplate.ToJsonString()}.");

    var paused = Played((method, _) => method == HttpMethod.Patch ? (200, """{"jobId":"job_1"}""") : (200, Job("running")));
    var done = await RunAsync(paused.Capabilities, "photos.jobs.pause", new JsonObject { ["id"] = "job_1" });
    Require(done["summary"]!.GetValue<string>() == "Job job_1 is paused." && done["changeId"]!.GetValue<string>() == "job_1", $"Pause with a 200 says the job is paused: {done.ToJsonString()}.");
    Require(paused.Sent.SequenceEqual(new[] { "PATCH /api/app/jobs/job_1/pause" }), $"Pause sends one PATCH to the job's pause: {string.Join(", ", paused.Sent)}.");

    foreach (var (control, state, said) in new[] { ("pause", "paused", "Job job_1 is paused already."), ("resume", "running", "Job job_1 runs already."), ("cancel", "cancelled", "Job job_1 is cancelled already.") })
    {
      var engine = Played((method, _) => method == HttpMethod.Patch ? (409, """{"error":{"code":"INVALID_STATE_TRANSITION","message":"The job cannot do this in its state."}}""") : (200, Job(state)));
      var repeat = await RunAsync(engine.Capabilities, $"photos.jobs.{control}", new JsonObject { ["id"] = "job_1" });
      Require(repeat["summary"]!.GetValue<string>() == said, $"{control} with a 409 and a job read as {state} says '{said}': {repeat.ToJsonString()}.");
      Require(engine.Sent.SequenceEqual(new[] { $"PATCH /api/app/jobs/job_1/{control}", "GET /api/app/jobs/job_1" }), $"{control} sends its PATCH, then reads the job: {string.Join(", ", engine.Sent)}.");
    }

    var ended = Played((method, _) => method == HttpMethod.Patch ? (409, """{"error":{"code":"INVALID_STATE_TRANSITION","message":"The job cannot do this in its state."}}""") : (200, Job("completed")));
    var refusedPause = await ProblemAsync(ended.Capabilities, "photos.jobs.pause", new JsonObject { ["id"] = "job_1" });
    Require(refusedPause is { Code: "conflict", Message: "Job job_1 is completed: it cannot be paused." }, $"Pause of a completed job is a conflict: {Describe(refusedPause)}.");

    var dry = Played((_, _) => (200, Job("running")));
    var check = await RunAsync(dry.Capabilities, "photos.jobs.cancel", new JsonObject { ["id"] = "job_1", ["dryRun"] = true });
    Require(check["changeId"] is null && check["summary"]!.GetValue<string>() == "Job job_1 can be cancelled.", $"dryRun of cancel says it can be cancelled: {check.ToJsonString()}.");
    var dryResume = await ProblemAsync(dry.Capabilities, "photos.jobs.resume", new JsonObject { ["id"] = "job_1", ["dryRun"] = true });
    Require(dryResume is { Code: "conflict", Message: "Job job_1 is running: it cannot be resumed." }, $"dryRun of resume on a running job is a conflict: {Describe(dryResume)}.");
    Require(dry.Sent.All(sent => sent.StartsWith("GET ", StringComparison.Ordinal)), $"dryRun sends no PATCH: {string.Join(", ", dry.Sent)}.");
    Console.WriteLine("  Export and job capabilities: a 400 is invalid_input, a 409 conflict; pause, resume and cancel say what a repeat found.");
  }

  private static async Task<bool> ExportsThroughTheCapabilitiesAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var names = Directory.EnumerateFiles(ExportTestSupport.CorpusFile(repoRoot, "realworld", Coco), "*.jpg").Select(Path.GetFileName).Order(StringComparer.Ordinal).Take(20).ToArray();
    for (var index = 0; index < names.Length; index++)
    {
      folder.Photo(Path.GetFileNameWithoutExtension(names[index]!), $"realworld/{Coco}/{names[index]}", $"{(index < 10 ? "2019" : "2020")}/{names[index]}");
    }

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    await engine.WatchAsync(await engine.ImportAsync(folder.Path), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var of2019 = JsonNode.Parse(engine.Text("SELECT json_group_array(minnex_item_id) FROM (SELECT DISTINCT minnex_item_id FROM file_copies WHERE relative_path LIKE '2019/%' ORDER BY minnex_item_id);")!)!.AsArray();
    Require(of2019.Count == 10, $"Ten photos are in 2019: {of2019.ToJsonString()}.");
    var first = await AlbumAsync(engine, "First", of2019);
    var twice = new[] { await AlbumAsync(engine, "Twice", null), await AlbumAsync(engine, "Twice", null) };
    var capabilities = new PhotoCapabilities(engine.Http);

    // The preview writes nothing; the start with the same input writes exactly the files it listed.
    var jobsBefore = engine.Scalar("SELECT COUNT(*) FROM jobs;");
    var target = Path.Combine(root, "exports", "View");
    var input = new JsonObject { ["view"] = new JsonObject(), ["folder"] = target };
    var preview = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["limit"] = 100 });
    var previewed = preview["items"]!.AsArray().Select(item => $"{item!["folder"]!.GetValue<string>()}|{item["name"]!.GetValue<string>()}").Order(StringComparer.Ordinal).ToArray();
    Require(preview["photos"]!.GetValue<int>() == 20 && preview["files"]!.GetValue<int>() == 40 && previewed.Length == 40 && preview["next"] is null && preview["bytes"]!.GetValue<long>() > 0,
        $"The preview lists twenty photos in twenty files and their twenty sidecars on one page: {preview.ToJsonString()}.");
    Require(preview["items"]!.AsArray().Where(item => item!["role"]!.GetValue<string>() == "sidecar").All(item => item!["bytes"] is null && item["name"]!.GetValue<string>().EndsWith(".jpg.xmp", StringComparison.Ordinal)),
        $"Each sidecar is named after its file and has no size yet: {preview.ToJsonString()}.");
    Require(preview["items"]!.AsArray().All(item => item!["suffixed"] is JsonValue suffixed && !suffixed.GetValue<bool>()),
        $"Each file says whether its name has a suffix; twenty names in two folders need none: {preview.ToJsonString()}.");
    Require(!Directory.Exists(target) && engine.Scalar("SELECT COUNT(*) FROM jobs;") == jobsBefore, "The preview makes no file, no folder and no job.");
    var started = await RunAsync(capabilities, "photos.exports.start", input);
    var jobId = started["changeId"]!.GetValue<string>();
    Require(started["summary"]!.GetValue<string>() == $"Exporting 20 photos to {target}: job {jobId}.", $"The start says what it exports: {started.ToJsonString()}.");
    var view = await WaitForEndAsync(capabilities, jobId);
    var written = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
        .Select(file => $"{FolderIn(target, file)}|{Path.GetFileName(file)}").Order(StringComparer.Ordinal).ToArray();
    Require(view["state"]!.GetValue<string>() == "completed" && view["written"]!.GetValue<int>() == 20 && written.SequenceEqual(previewed),
        $"The target folder holds exactly the previewed folders and names: {string.Join(", ", written)} against {string.Join(", ", previewed)}; {view.ToJsonString()}.");

    // A dry run writes nothing and tells the preview's totals and effective settings.
    var dryTarget = Path.Combine(root, "exports", "Dry");
    var dry = await RunAsync(capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = dryTarget, ["dryRun"] = true });
    Require(dry["changeId"] is null && dry["photos"]!.GetValue<int>() == 20 && dry["files"]!.GetValue<int>() == 40 && dry["bytes"]!.GetValue<long>() == preview["bytes"]!.GetValue<long>()
        && dry["summary"]!.GetValue<string>() == $"An export to {dryTarget} would write 20 photos in 40 files ({preview["bytes"]!.GetValue<long>()} bytes)."
        && dry["settings"]?["layout"]?.GetValue<string>() == "source_folders",
        $"dryRun tells the preview's photos, files, bytes and settings: {dry.ToJsonString()}.");
    Require(!Directory.Exists(dryTarget) && engine.Scalar("SELECT COUNT(*) FROM jobs;") == jobsBefore + 1, "dryRun writes nothing and starts no job.");

    // Target preset apple_photos_osxphotos without layout previews and runs with albums + each_album; photos.exports.get exposes target.
    var presetTarget = Path.Combine(root, "exports", "PresetOsxphotos");
    var presetPreview = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = presetTarget, ["target"] = "apple_photos_osxphotos" });
    Require(presetPreview["settings"]?["target"]?.GetValue<string>() == "apple_photos_osxphotos"
        && presetPreview["settings"]?["layout"]?.GetValue<string>() == "albums"
        && presetPreview["settings"]?["albumCopies"]?.GetValue<string>() == "each_album"
        && presetPreview["settings"]?["sidecar"]?.GetValue<string>() == "xmp"
        && presetPreview["items"]!.AsArray().All(item => item!["folder"]!.GetValue<string>() == "First"),
        $"photos.exports.preview with apple_photos_osxphotos fills albums, each_album, and sidecar xmp: {presetPreview.ToJsonString()}.");
    var presetDry = await RunAsync(capabilities, "photos.exports.start", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = presetTarget, ["target"] = "apple_photos_osxphotos", ["dryRun"] = true });
    Require(JsonNode.DeepEquals(presetDry["settings"], presetPreview["settings"]),
        $"dryRun settings match preview settings for apple_photos_osxphotos: {presetDry.ToJsonString()} against {presetPreview.ToJsonString()}.");
    var presetStarted = await RunAsync(capabilities, "photos.exports.start", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = presetTarget, ["target"] = "apple_photos_osxphotos" });
    Require(JsonNode.DeepEquals(presetStarted["settings"], presetPreview["settings"]),
        $"Start settings match preview settings: {presetStarted.ToJsonString()}.");
    var presetDone = await WaitForEndAsync(capabilities, presetStarted["changeId"]!.GetValue<string>());
    Require(presetDone["state"]!.GetValue<string>() == "completed" && presetDone["target"]?.GetValue<string>() == "apple_photos_osxphotos",
        $"photos.exports.get exposes target for completed preset export: {presetDone.ToJsonString()}.");
    var invalidTarget = await ProblemAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = presetTarget, ["target"] = "unknown_app" });
    Require(invalidTarget is { Code: "invalid_input", Field: "target" }, $"Unknown target is refused with field target: {Describe(invalidTarget)}.");
    var invalidSidecar = await ProblemAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = presetTarget, ["sidecar"] = "exiftool_json" });
    Require(invalidSidecar is { Code: "invalid_input", Field: "sidecar", Message: "sidecar must be xmp." }, $"Unknown sidecar is refused with field sidecar: {Describe(invalidSidecar)}.");

    // A repeat with the same key and input starts no second job.
    var onceTarget = Path.Combine(root, "exports", "Once");
    var once = new JsonObject { ["view"] = new JsonObject(), ["folder"] = onceTarget, ["idempotencyKey"] = "export-once" };
    var firstStart = await RunAsync(capabilities, "photos.exports.start", once);
    var secondStart = await RunAsync(capabilities, "photos.exports.start", once);
    Require(firstStart["changeId"]!.GetValue<string>() == secondStart["changeId"]!.GetValue<string>(), $"The same key and input give the first job: {firstStart.ToJsonString()} and {secondStart.ToJsonString()}.");
    await WaitForEndAsync(capabilities, firstStart["changeId"]!.GetValue<string>());
    var listed = (await RunAsync(capabilities, "photos.jobs.list", new JsonObject { ["limit"] = 100 }))["items"]!.AsArray();
    Require(listed.Count(job => job!["folder"]?.GetValue<string>() == onceTarget) == 1, $"photos.jobs.list shows one export job to the folder, with its folder: {listed.ToJsonString()}.");

    // Albums by name or id; two albums of one name are refused with both ids; a name no album has is not found.
    var byName = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = target });
    var byId = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray(first), ["folder"] = target });
    Require(byName["photos"]!.GetValue<int>() == 10 && JsonNode.DeepEquals(byName["items"], byId["items"]), $"An album's name gives the preview of its id: {byName.ToJsonString()} against {byId.ToJsonString()}.");
    var ambiguous = await ProblemAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("Twice"), ["folder"] = target });
    Require(ambiguous is { Code: "invalid_input", Field: "albums", Message: "2 albums are called 'Twice'. Give the id." } && twice.All(id => ambiguous.Hint!.Contains(id, StringComparison.Ordinal)),
        $"Two albums of one name are refused with both ids: {Describe(ambiguous)}.");
    var unknown = await ProblemAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("Nowhere"), ["folder"] = target });
    Require(unknown is { Code: "not_found", Field: "albums", Message: "The library has no album called 'Nowhere'." }, $"A name no album has is not found: {Describe(unknown)}.");

    // The album layout: every file of the album goes into the album's folder; albumCopies is required with it.
    var albumLayout = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = target, ["layout"] = "albums", ["albumCopies"] = "each_album" });
    Require(albumLayout["photos"]!.GetValue<int>() == 10 && albumLayout["items"]!.AsArray().All(item => item!["folder"]!.GetValue<string>() == "First") && albumLayout["albumList"] is null,
        $"The album layout writes the files of First in the folder First: {albumLayout.ToJsonString()}.");
    var listedOnce = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = target, ["layout"] = "albums", ["albumCopies"] = "once" });
    Require(listedOnce["albumList"]?["folder"]?.GetValue<string>() == target && listedOnce["albumList"]?["name"]?.GetValue<string>() == "albums.json",
        $"With once the preview names the album list: {listedOnce.ToJsonString()}.");
    var noCopies = await ProblemAsync(capabilities, "photos.exports.preview", new JsonObject { ["albums"] = new JsonArray("First"), ["folder"] = target, ["layout"] = "albums" });
    Require(noCopies is { Code: "invalid_input", Field: "albumCopies", Message: "albumCopies is required with the layout albums: each_album or once." }, $"The album layout without albumCopies is refused with its field: {Describe(noCopies)}.");

    // The template layout: folders and names come from templates; {city} is refused with invalid_input and field folderTemplate.
    var templatePreview = await RunAsync(capabilities, "photos.exports.preview", new JsonObject
    {
      ["albums"] = new JsonArray("First"),
      ["folder"] = target,
      ["layout"] = "template",
      ["folderTemplate"] = "{source_folder}/{folder}/",
      ["fileNameTemplate"] = "{file_name}_{kind}",
    });
    Require(templatePreview["photos"]!.GetValue<int>() == 10
        && templatePreview["items"]!.AsArray().Where(item => item!["role"]!.GetValue<string>() == "visual")
            .All(item => item!["folder"]!.GetValue<string>() == "Pictures/2019" && item["name"]!.GetValue<string>().EndsWith("_photo.jpg", StringComparison.Ordinal)),
        $"The template layout previews rendered folders and names: {templatePreview.ToJsonString()}.");
    var badCity = await ProblemAsync(capabilities, "photos.exports.preview", new JsonObject
    {
      ["albums"] = new JsonArray("First"),
      ["folder"] = target,
      ["layout"] = "template",
      ["folderTemplate"] = "{city}/",
      ["fileNameTemplate"] = "{file_name}",
    });
    Require(badCity is { Code: "invalid_input", Field: "folderTemplate" } && badCity.Message.Contains("'{city}' is not a template field.", StringComparison.Ordinal),
        $"Unknown field {{city}} is refused via capability with field folderTemplate: {Describe(badCity)}.");

    // The input names its field when it is wrong.
    Require(await ProblemAsync(capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject() }) is { Code: "invalid_input", Field: "folder" }, "No folder is refused with the field folder.");
    Require(await ProblemAsync(capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = Path.Combine("exports", "Relative") }) is { Code: "invalid_input", Field: "folder", Message: "folder must be an absolute path: from the root of a drive or of a network share on Windows, or from / on macOS and Linux." }, "A relative folder is refused with the field folder, and the sentence says what an absolute path starts from.");
    Require(await ProblemAsync(capabilities, "photos.exports.start", new JsonObject { ["albums"] = new JsonArray(first), ["view"] = new JsonObject(), ["folder"] = target }) is { Code: "invalid_input", Field: "view", Message: "Give exactly one of albums, view or photos." }, "albums and view together are refused with the field view.");

    // A page of five, and the page of its next, with no file twice: five files and their five sidecars.
    var pageOne = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["limit"] = 5 });
    var pageTwo = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["limit"] = 5, ["cursor"] = pageOne["next"]!.GetValue<string>() });
    var paged = pageOne["items"]!.AsArray().Concat(pageTwo["items"]!.AsArray()).Select(item => $"{item!["folder"]!.GetValue<string>()}|{item["name"]!.GetValue<string>()}").ToArray();
    Require(pageOne["items"]!.AsArray().Count == 5 && pageTwo["items"]!.AsArray().Count == 5 && paged.Distinct().Count() == 10 && pageTwo["next"] is not null
        && paged.Count(item => item.EndsWith(".xmp", StringComparison.Ordinal)) == 5,
        $"Two pages of five give five files and their sidecars, none twice: {pageOne.ToJsonString()} then {pageTwo.ToJsonString()}.");

    await FailedWritesAreReportedAndWrittenAgainAsync(engine, capabilities, root, preview);

    // The controls on an export that ended: a conflict, also with dryRun; an unknown job is not found.
    foreach (var control in new[] { "pause", "resume", "cancel" })
    {
      foreach (var dryRun in new[] { false, true })
      {
        var refused = await ProblemAsync(capabilities, $"photos.jobs.{control}", new JsonObject { ["id"] = jobId, ["dryRun"] = dryRun });
        Require(refused is { Code: "conflict" } && refused.Message.StartsWith($"Job {jobId} is completed: it cannot be ", StringComparison.Ordinal), $"{control} (dryRun {dryRun}) of the completed export is a conflict: {Describe(refused)}.");
      }

      var missing = await ProblemAsync(capabilities, $"photos.jobs.{control}", new JsonObject { ["id"] = "job_unknown" });
      Require(missing is { Code: "not_found" }, $"{control} of an unknown job is not found: {Describe(missing)}.");
    }

    await AFileTheImportCouldNotReadIsReportedAsync(engine, capabilities, root, folder.Files[^1].Path, jobId);
    await EditedVersionsCapabilityPreviewAsync(engine, capabilities, root);
    Console.WriteLine("  Exports through the capabilities: preview, start, dry run, one job per key, albums by name, failed writes written again, controls refused on an ended job, a damaged file reported and not written, editedVersions toggle.");
    return true;
  }

  /// <summary>photos.exports.preview includes role edited by default and omits it when editedVersions is false.</summary>
  private static async Task EditedVersionsCapabilityPreviewAsync(EngineImportLibrary engine, PhotoCapabilities capabilities, string root)
  {
    var firstItem = engine.Text("SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal LIMIT 1;")!;
    var derivativeId = $"derivative_{Guid.NewGuid():N}";
    using (var turn = PipelineSqlite.TakeWriteTurn(engine.DatabasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(engine.DatabasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT INTO photo_derivatives (id, minnex_item_id, kind, recipe, generated, file_path, width, height, format, bytes, sha256, state, created_at, updated_at)
          VALUES ($id, $item, 'edit', '{"ops":[]}', 0, $file, 100, 100, 'png', 2048, $sha, 'active', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
          """;
      command.Parameters.AddWithValue("$id", derivativeId);
      command.Parameters.AddWithValue("$item", firstItem);
      command.Parameters.AddWithValue("$file", $"{firstItem}/{derivativeId}.png");
      command.Parameters.AddWithValue("$sha", new string('c', 64));
      command.ExecuteNonQuery();
    }
    var target = Path.Combine(root, "exports", "EditedCapabilityPreview");
    var withEdits = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["photos"] = new JsonArray(firstItem), ["folder"] = target, ["limit"] = 25 });
    var withRoles = withEdits["items"]!.AsArray().Select(item => item!["role"]!.GetValue<string>()).ToArray();
    Require(withRoles.Contains("edited"), $"Default photos.exports.preview lists role edited: {withEdits.ToJsonString()}.");

    var withoutEdits = await RunAsync(capabilities, "photos.exports.preview", new JsonObject { ["photos"] = new JsonArray(firstItem), ["folder"] = target, ["editedVersions"] = false, ["limit"] = 25 });
    var withoutRoles = withoutEdits["items"]!.AsArray().Select(item => item!["role"]!.GetValue<string>()).ToArray();
    Require(!withoutRoles.Contains("edited") && withoutRoles.SequenceEqual(new[] { "visual", "sidecar" }),
        $"photos.exports.preview with editedVersions false has no role edited: {withoutEdits.ToJsonString()}.");
  }

  /// <summary>
  /// A photo's file emptied on disk: the import finds it damaged, the export leaves it out and its report lists it with
  /// its path.
  /// </summary>
  private static async Task AFileTheImportCouldNotReadIsReportedAsync(EngineImportLibrary engine, PhotoCapabilities capabilities, string root, string path, string earlierJobId)
  {
    await File.WriteAllBytesAsync(path, Array.Empty<byte>());
    var name = Path.GetFileName(path);
    // The folder is imported again: the import reads the changed file and finds it damaged.
    await engine.WatchAsync(await engine.ImportAsync(Path.GetDirectoryName(Path.GetDirectoryName(path))!), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(1));
    Require(engine.Scalar($"SELECT COUNT(*) FROM file_copies AS c WHERE c.relative_path LIKE '%' || $name AND {ExportPlanner.DamagedCopy};", ("$name", name)) == 1,
        $"The import finds the emptied file damaged: {engine.Text("SELECT json_group_array(json_array(r.seq, r.state, r.problem)) FROM file_copy_revisions AS r JOIN file_copies AS c ON c.id = r.file_copy_id WHERE c.relative_path LIKE '%' || $name;", ("$name", name))}.");

    var target = Path.Combine(root, "exports", "Damaged");
    var started = await RunAsync(capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = target });
    var report = await WaitForEndAsync(capabilities, started["changeId"]!.GetValue<string>());
    var notExported = report["notExported"]!.AsArray();
    Require(report["state"]!.GetValue<string>() == "completed" && report["photos"]!.GetValue<int>() == 20 && report["files"]!.GetValue<int>() == 19 && report["written"]!.GetValue<int>() == 19
        && notExported.Count == 1 && notExported[0]!["path"]!.GetValue<string>() == path && notExported[0]!["photo"]!.GetValue<string>().StartsWith("minnex_item_", StringComparison.Ordinal),
        $"The damaged file is not written and the report lists it with its path: {report.ToJsonString()}.");
    Require(!Directory.EnumerateFiles(target, name, SearchOption.AllDirectories).Any(), $"No file named {name} is written.");
    var earlier = await RunAsync(capabilities, "photos.exports.get", new JsonObject { ["id"] = earlierJobId });
    Require(earlier["notExported"]!.AsArray().Count == 0 && earlier["written"]!.GetValue<int>() == 20, $"An export that wrote the file before the import found it damaged does not list it: {earlier.ToJsonString()}.");
  }

  /// <summary>
  /// A file in the place of a folder the export writes: the photos of that folder fail with their files, the report can
  /// try them again, and once the file is gone the run of the failed photos writes them and the report shows no failure.
  /// </summary>
  private static async Task FailedWritesAreReportedAndWrittenAgainAsync(EngineImportLibrary engine, PhotoCapabilities capabilities, string root, JsonObject preview)
  {
    var segment = preview["items"]!.AsArray().Select(item => item!["folder"]!.GetValue<string>()).First(folder => folder.Length > 0).Split('/')[0];
    var target = Path.Combine(root, "exports", "Blocked");
    Directory.CreateDirectory(target);
    var blocker = Path.Combine(target, segment);
    await File.WriteAllBytesAsync(blocker, Array.Empty<byte>());
    var started = await RunAsync(capabilities, "photos.exports.start", new JsonObject { ["view"] = new JsonObject(), ["folder"] = target });
    var jobId = started["changeId"]!.GetValue<string>();
    var failed = await WaitForEndAsync(capabilities, jobId);
    var failures = failed["failures"]!.AsArray();
    Require(failed["notWritten"]!.GetValue<int>() > 0 && failed["written"]!.GetValue<int>() > 0 && failures.Count > 0
        && failures.All(failure => failure!["message"]!.GetValue<string>().Length > 0 && failure["files"]!.AsArray().Count > 0 && failure["files"]![0]!["folder"]!.GetValue<string>().StartsWith(segment, StringComparison.Ordinal)),
        $"The photos of the blocked folder are reported with their messages and files: {failed.ToJsonString()}.");
    var report = await GetAsync(engine, $"/api/app/exports/{jobId}");
    Require(report["canRetry"]!.GetValue<bool>() && report["counts"]!["notWritten"]!.GetValue<int>() == failed["notWritten"]!.GetValue<int>(), $"The report can try the failed photos again: {report.ToJsonString()}.");

    File.Delete(blocker);
    using var rerun = await engine.Http.PostAsJsonAsync($"/api/app/jobs/{jobId}/rerun", new { scope = "failed" });
    var rerunText = await rerun.Content.ReadAsStringAsync();
    Require(rerun.StatusCode == HttpStatusCode.Created, $"The run of the failed photos starts: {rerunText}.");
    var rerunId = JsonNode.Parse(rerunText)!["jobId"]!.GetValue<string>();
    var again = await WaitForEndAsync(capabilities, rerunId);
    Require(again["state"]!.GetValue<string>() == "completed" && again["notWritten"]!.GetValue<int>() == 0 && again["failures"]!.AsArray().Count == 0 && again["id"]!.GetValue<string>() == jobId,
        $"After the run the export is completed with no failure: {again.ToJsonString()}.");
    var byExport = await RunAsync(capabilities, "photos.exports.get", new JsonObject { ["id"] = jobId });
    Require(JsonNode.DeepEquals(byExport, again), $"The export job's id and the run's id give one answer: {byExport.ToJsonString()} against {again.ToJsonString()}.");
    Require(ExportTestSupport.MediaFiles(target, "*", SearchOption.AllDirectories).Count() == 20, "The target folder holds the twenty files, each with its sidecar.");

    var rows = (await GetAsync(engine, $"/api/app/jobs?state={string.Join(',', EveryState)}&limit=500"))["jobs"]!.AsArray();
    var rerunRow = rows.Single(row => row!["jobId"]!.GetValue<string>() == rerunId)!;
    Require(rerunRow["export"]?["targetFolder"]?.GetValue<string>() == target, $"The run's row in the job list names the export's folder: {rerunRow.ToJsonString()}.");
    var detail = (await GetAsync(engine, $"/api/app/jobs/{rerunId}"))["job"]!;
    Require(detail["export"]?["targetFolder"]?.GetValue<string>() == target, $"The run's own answer names the export's folder: {detail["export"]?.ToJsonString()}.");
    var exports = (await GetAsync(engine, "/api/app/exports"))["exports"]!.AsArray();
    Require(exports.Count(entry => entry!["jobId"]!.GetValue<string>() == jobId) == 1 && exports.All(entry => entry!["jobId"]!.GetValue<string>() != rerunId)
        && exports.Single(entry => entry!["jobId"]!.GetValue<string>() == jobId)!["runJobId"]!.GetValue<string>() == rerunId,
        $"The list of exports lists the export once, with its latest run: {exports.ToJsonString()}.");
  }

  /// <summary>The folder of a written file in the target folder, as an export names it: '/' separators, '' at the root.</summary>
  private static string FolderIn(string target, string file)
  {
    var folder = Path.GetRelativePath(target, Path.GetDirectoryName(file)!);
    return folder == "." ? string.Empty : folder.Replace('\\', '/');
  }

  private static async Task<string> AlbumAsync(EngineImportLibrary engine, string name, JsonArray? minnexItemIds)
  {
    var created = await PostAsync(engine, "/api/app/intent/albums.create", new { surface = "albums", payload = new { name, kind = "fixed" } });
    var albumId = created["created"]!["albumId"]!.GetValue<string>();
    if (minnexItemIds is not null)
    {
      await PostAsync(engine, "/api/app/intent/albums.addItems", new { surface = "library_selection_bar", targets = new[] { albumId }, payload = new { minnexItemIds = minnexItemIds.Select(id => id!.GetValue<string>()).ToArray() } });
    }

    return albumId;
  }

  /// <summary>Reads the export every 250 ms for at most two minutes until its latest run has ended.</summary>
  private static async Task<JsonObject> WaitForEndAsync(PhotoCapabilities capabilities, string jobId)
  {
    var clock = Stopwatch.StartNew();
    while (true)
    {
      var export = await RunAsync(capabilities, "photos.exports.get", new JsonObject { ["id"] = jobId });
      if (export["state"]!.GetValue<string>() is "completed" or "completed_with_errors" or "failed" or "cancelled")
      {
        return export;
      }

      Require(clock.Elapsed < TimeSpan.FromMinutes(2), $"The export {jobId} ends within two minutes: {export.ToJsonString()}.");
      await Task.Delay(250);
    }
  }

  private static PhotoCapability Capability(PhotoCapabilities capabilities, string id) =>
      capabilities.Find(id) ?? throw new InvalidOperationException($"The capability {id} is listed.");

  /// <summary>Runs a capability as a surface does: the input checked, the answer as the JSON text a caller reads.</summary>
  private static async Task<JsonObject> RunAsync(PhotoCapabilities capabilities, string id, JsonObject input)
  {
    var capability = Capability(capabilities, id);
    capability.Check(input);
    return JsonNode.Parse((await capability.Run(input, CancellationToken.None)).ToJsonString())!.AsObject();
  }

  private static async Task<CapabilityProblem> ProblemAsync(PhotoCapabilities capabilities, string id, JsonObject input)
  {
    try
    {
      var answer = await RunAsync(capabilities, id, input);
      throw new InvalidOperationException($"{id} with {input.ToJsonString()} is refused; it answered {answer.ToJsonString()}.");
    }
    catch (CapabilityProblem problem)
    {
      return problem;
    }
  }

  private static string Describe(CapabilityProblem problem) => $"{problem.Code} {problem.Field} '{problem.Message}' hint '{problem.Hint}'";

  private static string Job(string state) => new JsonObject { ["job"] = new JsonObject { ["jobId"] = "job_1", ["state"] = state } }.ToJsonString();

  /// <summary>A capability over an engine that plays the answers given, and the requests it was sent.</summary>
  private static (PhotoCapabilities Capabilities, List<string> Sent, List<(string Path, JsonNode? Body)> Bodies) Played(Func<HttpMethod, string, (int Status, string Body)> answer)
  {
    var engine = new PlayedEngine(answer);
    return (new PhotoCapabilities(new HttpClient(engine) { BaseAddress = new Uri("http://127.0.0.1:9/") }), engine.Sent, engine.Bodies);
  }

  private sealed class PlayedEngine : HttpMessageHandler
  {
    private readonly Func<HttpMethod, string, (int Status, string Body)> answer;

    public PlayedEngine(Func<HttpMethod, string, (int Status, string Body)> answer) => this.answer = answer;

    public List<string> Sent { get; } = new();

    /// <summary>The path and the JSON body of each request that had one.</summary>
    public List<(string Path, JsonNode? Body)> Bodies { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      var path = request.RequestUri!.PathAndQuery;
      Sent.Add($"{request.Method} {path}");
      if (request.Content is not null)
      {
        Bodies.Add((path, JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))));
      }

      var (status, body) = answer(request.Method, path);
      return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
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
    Require(response.StatusCode == HttpStatusCode.OK, $"{path} answers: {(int)response.StatusCode} {text}");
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
