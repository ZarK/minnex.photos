using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Studio;
using Minnex.User.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetVips;
using static ThumbnailTestSupport;

/// <summary>
/// The photo tools of Minnex Studio (contracts/studio-photos.md), against a Studio that is a local server with an app
/// record, a token file and the four calls of the contract: what the status says and why a tool is not ready, a job that
/// is sent, followed and kept as a generated version, a preview that waits for the user's word, a cancel, a repeated
/// send after a lost answer, Studio stopping mid-job, the engine restarting, a token that changes, a photo too large for
/// Studio, and that a result follows the privacy of its photo and is never a photo of the library.
/// </summary>
internal static partial class StudioToolsTests
{
  private static readonly StudioJobs.Options Quick = new() { Poll = TimeSpan.FromMilliseconds(15), Retry = TimeSpan.FromMilliseconds(15), MostWait = TimeSpan.FromMilliseconds(60), Absent = TimeSpan.FromMilliseconds(500) };

  /// <summary>How long a Studio that runs has to answer its health check: a loaded machine is slower than the launcher's 2 s.</summary>
  private static readonly TimeSpan Answering = TimeSpan.FromSeconds(30);

  /// <summary>How long a test waits for a state it expects (a loaded machine is slow, a stuck job fails the test after this), and how often it looks.</summary>
  private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan PollStep = TimeSpan.FromMilliseconds(20);

  public static async Task RunAsync()
  {
    TheSettingsOfEachToolAreReadStrictly();
    await TheStatusSaysWhyStudioOrAToolCannotBeUsedAsync();
    await TheStatusIsKeptAFewSecondsAsFlightsAndNeverStartsStudioAsync();
    await AJobIsSentFollowedAndKeptAsAGeneratedVersionAsync();
    await AVersionOrAStudioVersionCanBeTheBaseAsync();
    await ARestoredPhotoShowsAPreviewFirstAndKeepsTheFinalOneAsync();
    await ACancelStopsTheJobAndAnEndedJobStaysAsync();
    await ARepeatedSendAfterALostAnswerIsTheSameJobAsync();
    await StudioStoppingMidJobLosesTheJobAsync();
    await TheEngineRestartingFollowsTheJobsAgainAsync();
    await ATokenThatChangesIsReadAgainOnceAsync();
    await AFailedWithheldOrUnknownJobSaysSoInPlainWordsAsync();
    await APhotoTooLargeForStudioIsRefusedAsync();
    await AResultFollowsThePrivacyOfItsPhotoAndIsNoPhotoOfTheLibraryAsync();
    await AnAnimationIsKeptAsAVideoWithThePhotoAsItsPosterAsync();
    await ThePreviewsThatWaitTooLongGoAsync();
    await TheRoutesStartFollowAndKeepJobsAsync();
    await RunRecoveryAsync();
    Console.WriteLine("Studio tools tests passed.");
  }

  private static void Require(bool condition, string message) => ThumbnailTestSupport.Require(condition, message);

  // ---------- the settings ----------
  private static void TheSettingsOfEachToolAreReadStrictly()
  {
    JsonElement Parse(string text) => JsonDocument.Parse(text).RootElement.Clone();
    var edit = StudioTools.ParseParams(StudioTools.Edit, Parse("""{ "prompt": "  Remove the lamp post " }"""));
    Require(edit["prompt"]!.GetValue<string>() == "Remove the lamp post" && edit["strength"]!.GetValue<double>() == 0.6, "An edit has the prompt trimmed and the strength of the contract by default.");
    Require(StudioTools.ParseParams(StudioTools.FaceRestore, Parse("{}"))["fidelity"]!.GetValue<double>() == 0.7, "Restore photo has the fidelity of the contract by default.");
    var animate = StudioTools.ParseParams(StudioTools.Animate, Parse("{}"));
    Require(animate["seconds"]!.GetValue<double>() == 5 && animate["prompt"]!.GetValue<string>() == string.Empty, "An animation has five seconds and no prompt by default.");
    var expand = StudioTools.ParseParams(StudioTools.Expand, Parse("""{ "margins": { "right": 200 } }"""));
    Require(expand["margins"]!["left"]!.GetValue<int>() == 0 && expand["margins"]!["right"]!.GetValue<int>() == 200, "An expand lists all four margins.");

    foreach (var (tool, text, field) in new[]
    {
      (StudioTools.Edit, """{ }""", "params.prompt"),
      (StudioTools.Edit, """{ "prompt": "x", "maskUploadId": "up_1" }""", "params.maskUploadId"),
      (StudioTools.Edit, """{ "prompt": "x", "strength": 1.5 }""", "params.strength"),
      (StudioTools.Expand, """{ "margins": { "left": 0 } }""", "params.margins"),
      (StudioTools.Expand, """{ "margins": { "left": -1 } }""", "params.margins.left"),
      (StudioTools.Expand, """{ "margins": { "up": 5 } }""", "params.margins.up"),
      (StudioTools.Relight, """{ "prompt": "warm", "direction": "sideways" }""", "params.direction"),
      (StudioTools.FaceRestore, """{ "fidelity": 2 }""", "params.fidelity"),
      (StudioTools.Animate, """{ "seconds": 11 }""", "params.seconds"),
      (StudioTools.Animate, """{ "seconds": 1 }""", "params.seconds"),
    })
    {
      var failure = Throws<IntentValidationException>(() => StudioTools.ParseParams(tool, Parse(text)), text);
      Require(failure.Field == field, $"{text} should fail on {field} but failed on {failure.Field}.");
    }

    Require(StudioTools.RequiresPreview(StudioTools.FaceRestore) && !StudioTools.RequiresPreview(StudioTools.Edit), "Only Restore photo always shows a preview first.");
  }

  // ---------- the status ----------
  private static async Task TheStatusSaysWhyStudioOrAToolCannotBeUsedAsync()
  {
    using var folder = new TempFolder();
    var apps = Path.Combine(folder.Path, "apps");
    Directory.CreateDirectory(apps);

    async Task<StudioState> Ask(StudioLink link) => await new StudioStatus(link).GetAsync(true, default);
    using (var link = new StudioLink(apps))
    {
      var absent = await Ask(link);
      Require(!absent.Connected && absent.State == "not_installed" && absent.Message == "Minnex Studio is not installed." && absent.Tools.Count == 5 && absent.Tools.All(tool => !tool.Ready && tool.Hint is not null), "With no app record Studio is not installed, and every tool is listed with what to do.");
    }

    await using (var studio = new FakeStudio(folder.Path))
    {
      using var link = new StudioLink(apps, Answering);
      studio.WriteRecord(stopped: true);
      var stopped = await Ask(link);
      Require(stopped.State == "not_running" && stopped.Hint!.Contains("Start Minnex Studio", StringComparison.Ordinal), "A record that says stopped is a Studio to start, by the user.");
      studio.WriteRecord(pid: int.MaxValue);
      Require((await Ask(link)).State == "not_running", "A record of a process that is gone is a stale one: Studio is not running.");

      studio.WriteRecord();
      studio.Tools["edit"] = new FakeTool(true);
      studio.Tools["expand"] = new FakeTool(false, "comfyui_unreachable");
      studio.Tools["relight"] = new FakeTool(false, "models_missing", "Relight model", "Light LoRA");
      studio.Tools["face-restore"] = new FakeTool(false, "nodes_missing", "ReActor");
      studio.Tools["animate"] = new FakeTool(false, "gpu_too_small");
      var ready = await Ask(link);
      Require(ready.Connected && ready.State == "ready" && ready.Version == "1.0.0" && ready.IsReady("edit") && !ready.IsReady("expand"), "Studio that answers lists the tools that are ready.");
      Require(ready.Tool("expand")!.Message == "Minnex Studio cannot reach ComfyUI." && ready.Tool("expand")!.Hint == "Start ComfyUI, then check again.", "A ComfyUI Studio cannot reach says so, and what to do.");
      Require(ready.Tool("relight")!.Message!.Contains("Relight model, Light LoRA", StringComparison.Ordinal) && ready.Tool("relight")!.Missing.Count == 2, "A tool whose models are missing names them.");
      Require(ready.Tool("face-restore")!.Message!.Contains("ReActor", StringComparison.Ordinal) && ready.Tool("animate")!.Message == "The graphics card is too small for this tool.", "Missing nodes and a card too small each have their words.");
      Require(!ready.ToJson()["tools"]![2]!["previewFirst"]!.GetValue<bool>() && ready.ToJson()["tools"]![3]!["previewFirst"]!.GetValue<bool>(), "The status says which tool shows a preview first.");

      foreach (var tool in studio.Tools.Keys.ToArray())
      {
        studio.Tools[tool] = new FakeTool(false, "comfyui_not_configured");
      }

      var none = await Ask(link);
      Require(none.Connected && none.State == StudioState.NoToolReady && none.Message == "Minnex Studio has no ComfyUI set up.", "Studio with no tool ready says the reason of the first tool, once, for the whole.");

      studio.RefuseEveryToken = true;
      var refused = await Ask(link);
      Require(refused.State == "refused" && refused.Hint!.Contains("Restart Minnex Studio", StringComparison.Ordinal), "A token Studio refuses twice is said as a Studio that does not accept the request.");
      Require(!refused.ToJson().ToJsonString().Contains(folder.Path, StringComparison.OrdinalIgnoreCase), "No path of the machine is in the status.");
    }

    await using (var gone = new FakeStudio(folder.Path))
    {
      using var link = new StudioLink(apps);
      gone.WriteRecord();
      await gone.StopAsync();
      var unreachable = await Ask(link);
      Require(unreachable.State is "not_running" or "unreachable" && !unreachable.Connected, "A Studio whose port is closed is out of reach: " + unreachable.State);
    }
  }

  private static async Task TheStatusIsKeptAFewSecondsAsFlightsAndNeverStartsStudioAsync()
  {
    using var folder = new TempFolder();
    await using var studio = new FakeStudio(folder.Path);
    // If Photos ever started Studio from its record, this program would leave its mark.
    var mark = Path.Combine(folder.Path, "started.txt");
    var program = Path.Combine(folder.Path, OperatingSystem.IsWindows() ? "studio-start.cmd" : "studio-start.sh");
    File.WriteAllText(program, OperatingSystem.IsWindows() ? $"@echo started> \"{mark}\"\r\n" : $"#!/bin/sh\necho started > '{mark}'\n");
    studio.Executable = program;
    studio.WriteRecord(stopped: true);
    var clock = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
    using var link = new StudioLink(studio.Apps, Answering);
    var status = new StudioStatus(link, utcNow: () => clock);

    Require((await status.GetAsync(false, default)).State == "not_running", "Studio that is stopped is not running.");
    studio.WriteRecord();
    Require((await status.GetAsync(false, default)).State == "not_running", "The answer is kept for a few seconds, whatever changes.");
    clock = clock.AddSeconds(6);
    var fresh = await status.GetAsync(false, default);
    Require(fresh.Connected && studio.Count("studio.photos.status") == 1, "After the time it is asked again.");
    await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => status.GetAsync(true, default)));
    Require(studio.Count("studio.photos.status") <= 3, "Callers that ask at once share one question: " + studio.Count("studio.photos.status"));
    var before = studio.Count("studio.photos.status");
    await status.GetAsync(false, default);
    await status.GetAsync(false, default);
    Require(studio.Count("studio.photos.status") == before, "Within the time no question is asked.");
    Require(!File.Exists(mark), "Photos never starts Studio.");
  }

  // ---------- a job ----------
  private static async Task AJobIsSentFollowedAndKeptAsAGeneratedVersionAsync()
  {
    await using var rig = new Rig();
    var libraryItems = Count(rig.Database, "minnex_items");
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "Remove the lamp post" }"""), StudioTools.FinalQuality), default);
    Require(job.State == StudioJobState.Queued && job.MinnexItemId == rig.Photo.Id, "A job is answered at once, in the engine.");
    var kept = await rig.UntilAsync(job.Id, StudioJobState.Kept);
    Require(kept.DerivativeId is not null && kept.ChangeSetId is not null, "A final result becomes a version, with the change an undo can take back.");

    var submit = rig.Studio.Submits.Single();
    Require((string?)submit["tool"] == "edit" && (string?)submit["quality"] == "final" && (string?)submit["params"]!["prompt"] == "Remove the lamp post" && submit["params"]!["strength"]!.GetValue<double>() == 0.6, "Studio is given the tool, its settings with defaults and the quality.");
    Require((string?)submit["source"]!["app"] == "photos" && (string?)submit["source"]!["kind"] == "item" && (string?)submit["source"]!["id"] == rig.Photo.Id, "The source names the photo, as the contract asks.");
    Require((string?)submit["idempotencyKey"] == job.Id, "The job's own id is the key of the send.");
    var sent = rig.Studio.UploadOf((string)submit["imageUploadId"]!);
    using (var picture = Image.NewFromBuffer(sent.Data))
    {
      Require(sent.MediaType == "image/png" && picture.Width == 40 && picture.Height == 30, "Studio is given the photo as a PNG of its full size.");
    }

    Require(rig.Studio.TokensSeen.Distinct().Single() == rig.Studio.Token, "Every call carries the token of Studio's token file.");
    Require(rig.Studio.Count("get") >= 2 && rig.Studio.PollTimes.Zip(rig.Studio.PollTimes.Skip(1), (a, b) => b - a).All(gap => gap >= TimeSpan.FromMilliseconds(10)), "The job is asked for until it ends.");

    var version = rig.Store.ListOf(rig.Photo.Id).Single();
    var json = version.ToJson();
    Require(version.Kind == DerivativeStore.StudioKind && version.Generated && version.Id == kept.DerivativeId, "The version is of kind studio and generated.");
    Require((string?)json["check"] == "not_checked" && (string?)json["label"] == StudioTools.NotCheckedLabel && json["generated"]!.GetValue<bool>(), "The API says it is generated and not checked.");
    Require((string?)version.Recipe["tool"] == "edit" && (string?)version.Recipe["quality"] == "final" && (string?)version.Recipe["studioJob"] == rig.Studio.LastJobId && (string?)version.Recipe["source"]!["app"] == "studio" && (string?)version.Recipe["workflow"]!["id"] == "photo-edit" && version.Recipe["seed"]!.GetValue<long>() == 184467, "The recipe keeps the tool, settings, quality, Studio's job and recording, and where it came from.");
    Require(version.Width == 60 && version.Height == 40 && version.Format == "png", "The version has the size of what Studio made.");
    var path = PictureOf(rig.Store, version);
    Require(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) == version.Sha256 && version.Sha256 == rig.Studio.OutputSha, "The file is what Studio made, byte for byte.");
    Require(rig.Store.ExistingFile(version, thumbnail: true) is not null, "The version has a preview.");
    Require(Count(rig.Database, "minnex_items") == libraryItems, "A generated version is no photo of the library.");
    Require(rig.Store.Sweep() == 0 && File.Exists(path), "The sweep leaves a version's file.");

    // The save is one change, which an undo takes back with the version.
    rig.Intent.Execute(IntentTestLibrary.Request("undo", new { changeSetId = kept.ChangeSetId }, null));
    Require(rig.Store.ListOf(rig.Photo.Id).Count == 0, "An undo takes the version away.");
    Require(rig.Jobs.ListOf(rig.Photo.Id).All(entry => entry.Id != job.Id), "A job whose result is a version is no job to show beside the photo any more.");

    // The same request while it runs is the same job.
    rig.Studio.Hold = true;
    var first = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Relight, Params("""{ "prompt": "warm light", "direction": "left" }"""), StudioTools.PreviewQuality), default);
    var again = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Relight, Params("""{ "direction": "left", "prompt": "warm light" }"""), StudioTools.PreviewQuality), default);
    Require(first.Id == again.Id, "A request that is on its way is answered with its job, not started twice.");
    await rig.Jobs.CancelAsync(first.Id, default);
  }

  private static async Task AVersionOrAStudioVersionCanBeTheBaseAsync()
  {
    await using var rig = new Rig();
    var edited = rig.Intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } } }, new[] { rig.Photo.Id }));
    var editedId = edited.Created["derivativeId"]!.GetValue<string>();
    var editedBytes = File.ReadAllBytes(PictureOf(rig.Store, rig.Store.Find(editedId)!));

    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Relight, Params("""{ "prompt": "evening" }"""), StudioTools.FinalQuality, From: editedId), default);
    var kept = await rig.UntilAsync(job.Id, StudioJobState.Kept);
    var sent = rig.Studio.UploadOf((string)rig.Studio.Submits.Last()["imageUploadId"]!);
    Require(SamePixels(sent.Data, editedBytes), "A version Photos made is sent as its picture: the one the user chose to work on.");
    Require((string?)rig.Store.Find(kept.DerivativeId!)!.Recipe["base"] == editedId, "The recipe keeps the version it started from.");

    var second = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "More sky" }"""), StudioTools.FinalQuality, From: kept.DerivativeId), default);
    await rig.UntilAsync(second.Id, StudioJobState.Kept);
    var generatedBytes = File.ReadAllBytes(PictureOf(rig.Store, rig.Store.Find(kept.DerivativeId!)!));
    Require(SamePixels(rig.Studio.UploadOf((string)rig.Studio.Submits.Last()["imageUploadId"]!).Data, generatedBytes), "What Studio made can be the base of the next tool.");
    var other = await Throws<DerivativeException>(() => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "x" }"""), StudioTools.FinalQuality, From: "derivative_nobody"), default), "A version that is none of the photo's");
    Require(other.Code == DerivativeStore.VersionNotFound, "A base that is not a version of the photo is refused.");
  }

  private static async Task ARestoredPhotoShowsAPreviewFirstAndKeepsTheFinalOneAsync()
  {
    await using var rig = new Rig();
    var restore = Params("""{ "fidelity": 0.8 }""");
    var direct = await Throws<IntentValidationException>(() => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, restore, StudioTools.FinalQuality), default), "Restore photo at full quality");
    Require(direct.Field == "quality" && direct.Message.Contains("preview first", StringComparison.Ordinal), "Restore photo is not made at full quality before a preview was seen.");

    var preview = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, restore, StudioTools.PreviewQuality), default);
    var ready = await rig.UntilAsync(preview.Id, StudioJobState.Ready);
    Require((string?)rig.Studio.Submits.Single()["quality"] == "preview", "The preview is asked of Studio as a preview.");
    Require(rig.Store.ListOf(rig.Photo.Id).Count == 0 && ready.DerivativeId is null, "A preview is no version until it is kept.");
    var file = rig.Jobs.HeldResultFile(ready);
    Require(file is not null && File.Exists(file) && ready.ToJson()["resultUrl"] is not null && (string?)ready.ToJson()["label"] == StudioTools.NotCheckedLabel, "The preview waits as a picture of its own, generated and not checked.");
    Require(rig.Store.Sweep() == 0 && File.Exists(file), "The sweep leaves a preview that waits.");
    Require(rig.Jobs.ListOf(rig.Photo.Id).Any(entry => entry.Id == preview.Id), "A preview that waits is listed beside its photo.");

    var final = await rig.Jobs.KeepAsync(preview.Id, default);
    Require(final.Quality == "final" && final.PreviewOf == preview.Id && final.Seed == 184467, "Keeping a preview runs the same settings at full quality with the seed of the preview.");
    Require((await rig.Jobs.KeepAsync(preview.Id, default)).Id == final.Id, "A second Keep while it runs is the same job.");
    var waiting = await rig.UntilAsync(final.Id, StudioJobState.Ready);
    Require((string?)rig.Studio.Submits.Last()["quality"] == "final" && rig.Studio.Submits.Last()["seed"]!.GetValue<long>() == 184467 && rig.Studio.Submits.Count == 2, "Studio is asked again, at full quality, with that seed.");
    Require(rig.Store.ListOf(rig.Photo.Id).Count == 0 && waiting.DerivativeId is null && rig.Jobs.HeldResultFile(waiting) is { } finalFile && File.Exists(finalFile), "The full quality result waits for a second word: it is no version yet.");
    Require(rig.Jobs.Get(preview.Id)!.State == StudioJobState.Ready && File.Exists(file), "The preview stays beside it until the result is kept or let go.");
    Require((await rig.Jobs.KeepAsync(preview.Id, default)).Id == final.Id, "Keep on the preview again answers the result that waits.");
    var kept = await rig.UntilAsync((await rig.Jobs.KeepAsync(final.Id, default)).Id, StudioJobState.Kept);
    Require(rig.Store.ListOf(rig.Photo.Id).Single().Id == kept.DerivativeId && rig.Store.Find(kept.DerivativeId!)!.Generated, "Keep this version makes the full quality result the version.");
    Require(rig.Jobs.Get(preview.Id)!.State == StudioJobState.Discarded && !File.Exists(file), "The preview goes once the version is kept.");
    Require((string?)rig.Store.Find(kept.DerivativeId!)!.Recipe["previewOf"] == preview.Id, "The recipe names the preview it was made again from.");
    await Throws<IntentValidationException>(() => rig.Jobs.KeepAsync(preview.Id, default), "Keeping a preview twice");

    // A preview that is not kept is let go.
    var second = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.3 }"""), StudioTools.PreviewQuality), default);
    var unkept = await rig.UntilAsync(second.Id, StudioJobState.Ready);
    var held = rig.Jobs.HeldResultFile(unkept)!;
    await rig.Jobs.DiscardAsync(second.Id);
    Require(!File.Exists(held) && rig.Jobs.Get(second.Id)!.State == StudioJobState.Discarded && rig.Store.ListOf(rig.Photo.Id).Count == 1, "A preview the user does not keep is gone and keeps nothing.");
  }

  private static async Task ACancelStopsTheJobAndAnEndedJobStaysAsync()
  {
    await using var rig = new Rig();
    rig.Studio.Hold = true;
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Expand, Params("""{ "margins": { "right": 64 }, "prompt": "More wall" }"""), StudioTools.FinalQuality), default);
    var running = await rig.UntilAsync(job.Id, StudioJobState.Running);
    await rig.UntilAsync(() => rig.Studio.Count("get") > 1, "Studio is followed");
    var cancelled = await rig.Jobs.CancelAsync(job.Id, default);
    Require(cancelled!.State == StudioJobState.Cancelled, "A cancel ends the job at once.");
    Require(rig.Studio.Cancels.Single() == running.StudioJobId, "Studio is told to cancel its job.");
    rig.Studio.Hold = false;
    await rig.Jobs.IdleAsync(TimeSpan.FromSeconds(5));
    Require(rig.Jobs.Get(job.Id)!.State == StudioJobState.Cancelled && rig.Store.ListOf(rig.Photo.Id).Count == 0, "Nothing is kept of a cancelled job, whatever Studio does after.");

    var done = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "x" }"""), StudioTools.FinalQuality), default);
    await rig.UntilAsync(done.Id, StudioJobState.Kept);
    Require((await rig.Jobs.CancelAsync(done.Id, default))!.State == StudioJobState.Kept && rig.Studio.Cancels.Count == 1, "A job that ended stays as it is.");
    Require(await rig.Jobs.CancelAsync("studiojob_nobody", default) is null, "A job nobody knows is none.");
  }

  private static async Task ARepeatedSendAfterALostAnswerIsTheSameJobAsync()
  {
    await using var rig = new Rig();
    rig.Studio.DropSubmitAnswers = 1;
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "Warmer" }"""), StudioTools.FinalQuality), default);
    await rig.UntilAsync(job.Id, StudioJobState.Kept);
    Require(rig.Studio.Submits.Count == 2 && rig.Studio.Submits.Select(body => (string?)body["idempotencyKey"]).Distinct().Single() == job.Id, "The send is made again after an answer was lost, with the same key.");
    Require(rig.Studio.JobCount == 1 && rig.Store.ListOf(rig.Photo.Id).Count == 1, "Studio made one job and Photos kept one version.");

    await using var late = new Rig();
    late.Studio.StopAnsweringSubmits = true;
    var lost = await late.Jobs.StartAsync(new StudioStart(late.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "x" }"""), StudioTools.FinalQuality), default);
    var ended = await late.UntilAsync(lost.Id, StudioJobState.Failed);
    Require(ended.Message!.StartsWith("Minnex Studio does not answer.", StringComparison.Ordinal) && ended.Message.Contains("Nothing was made", StringComparison.Ordinal) && late.Studio.Submits.Count >= 3, "Studio that never answers is tried again while it may come back, then said: " + late.Studio.Submits.Count);
  }

  private static async Task StudioStoppingMidJobLosesTheJobAsync()
  {
    await using var rig = new Rig();
    rig.Studio.Hold = true;
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Relight, Params("""{ "prompt": "dusk" }"""), StudioTools.FinalQuality), default);
    await rig.UntilAsync(job.Id, StudioJobState.Running);
    await rig.UntilAsync(() => rig.Studio.Count("get") > 1, "Studio is followed");
    await rig.Studio.StopAsync();
    var lost = await rig.UntilAsync(job.Id, StudioJobState.Lost);
    Require(lost.Message == "Minnex Studio stopped answering before the picture was ready. Nothing was made." && rig.Store.ListOf(rig.Photo.Id).Count == 0, "Studio that stops mid-job loses the job, in plain words, and nothing is kept.");
    Require(!(lost.Message ?? string.Empty).Contains(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase), "No path is in the words.");

    await using var forgotten = new Rig();
    forgotten.Studio.Hold = true;
    var other = await forgotten.Jobs.StartAsync(new StudioStart(forgotten.Photo.Id, StudioTools.Relight, Params("""{ "prompt": "dusk" }"""), StudioTools.FinalQuality), default);
    await forgotten.UntilAsync(other.Id, StudioJobState.Running);
    forgotten.Studio.ForgetJobs();
    var gone = await forgotten.UntilAsync(other.Id, StudioJobState.Lost);
    Require(gone.Message!.Contains("no longer has this job", StringComparison.Ordinal), "A Studio that restarted and no longer has the job loses it at once.");
  }

  private static async Task TheEngineRestartingFollowsTheJobsAgainAsync()
  {
    await using var rig = new Rig();
    rig.Studio.Hold = true;
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "Brighter" }"""), StudioTools.FinalQuality), default);
    var running = await rig.UntilAsync(job.Id, StudioJobState.Running);
    await rig.Jobs.DisposeAsync();
    Require(rig.JobStore.Get(job.Id)!.State == StudioJobState.Running && rig.Studio.JobCount == 1, "The engine stopping leaves the job as it is, in the library.");

    rig.Studio.Hold = false;
    await using var again = rig.NewJobs();
    again.Resume();
    var kept = await rig.UntilAsync(job.Id, StudioJobState.Kept);
    Require(kept.StudioJobId == running.StudioJobId && rig.Studio.Submits.Count == 1 && rig.Store.ListOf(rig.Photo.Id).Count == 1, "After a start the job is followed on Studio, not sent again, and kept once.");

    // A result that was taken but not recorded when the engine stopped is recorded once, and one that was recorded is not recorded twice.
    await using var saving = new Rig();
    var preview = await saving.Jobs.StartAsync(new StudioStart(saving.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.5 }"""), StudioTools.PreviewQuality), default);
    var ready = await saving.UntilAsync(preview.Id, StudioJobState.Ready);
    await saving.Jobs.DisposeAsync();
    Execute(saving.Database.Path, "UPDATE studio_jobs SET state = 'saving', quality = 'final' WHERE id = $id;", ("$id", ready.Id));
    await using var resumed = saving.NewJobs();
    resumed.Resume();
    var recorded = await saving.UntilAsync(ready.Id, StudioJobState.Kept);
    Require(saving.Store.ListOf(saving.Photo.Id).Single().Id == recorded.DerivativeId, "A result that was being kept is kept when the engine starts.");
    await resumed.DisposeAsync();
    Execute(saving.Database.Path, "UPDATE studio_jobs SET state = 'saving', derivative_id = NULL WHERE id = $id;", ("$id", ready.Id));
    await using var third = saving.NewJobs();
    third.Resume();
    await saving.UntilAsync(ready.Id, StudioJobState.Kept);
    Require(saving.Store.ListOf(saving.Photo.Id).Count == 1, "A result that a version names already is not kept twice.");

    // A job Studio does not answer for after a start is lost, not left running.
    await using var away = new Rig();
    away.Studio.Hold = true;
    var stuck = await away.Jobs.StartAsync(new StudioStart(away.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "x" }"""), StudioTools.FinalQuality), default);
    await away.UntilAsync(stuck.Id, StudioJobState.Running);
    await away.Jobs.DisposeAsync();
    await away.Studio.StopAsync();
    await using var after = away.NewJobs();
    after.Resume();
    await away.UntilAsync(stuck.Id, StudioJobState.Lost);
  }

  private static async Task ATokenThatChangesIsReadAgainOnceAsync()
  {
    await using var rig = new Rig();
    rig.Studio.Hold = true;
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "x" }"""), StudioTools.FinalQuality), default);
    await rig.UntilAsync(job.Id, StudioJobState.Running);
    await rig.UntilAsync(() => rig.Studio.Count("get") > 1, "Studio is followed");
    rig.Studio.NewToken();
    await rig.UntilAsync(() => rig.Studio.RefusedCount > 0, "The old token is refused");
    rig.Studio.Hold = false;
    await rig.UntilAsync(job.Id, StudioJobState.Kept);
    Require(rig.Studio.TokensSeen.Last() == rig.Studio.Token, "After a refusal the record is read again, and the job goes on with the new token.");

    rig.Studio.RefuseEveryToken = true;
    var refused = await Throws<StudioUnavailableException>(async () => await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "y" }"""), StudioTools.FinalQuality), default), "Studio that refuses every token");
    Require(refused.Status == 503, "A Studio that refuses every token cannot start a job.");
  }

  private static async Task AFailedWithheldOrUnknownJobSaysSoInPlainWordsAsync()
  {
    await using var rig = new Rig();
    rig.Studio.FailWith = "The worker stopped.";
    var failed = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "a" }"""), StudioTools.FinalQuality), default);
    Require((await rig.UntilAsync(failed.Id, StudioJobState.Failed)).Message == "The worker stopped.", "A job Studio failed says what Studio said.");
    Require(rig.Jobs.ListOf(rig.Photo.Id).Any(entry => entry.Id == failed.Id), "A job that failed is listed beside its photo for a day.");
    await rig.Jobs.DiscardAsync(failed.Id);
    Require(rig.Jobs.Get(failed.Id)!.State == StudioJobState.Discarded && rig.Jobs.ListOf(rig.Photo.Id).All(entry => entry.Id != failed.Id), "Dismissing a job that did not end well takes it off the list.");
    rig.Studio.FailWith = "Cannot open " + (OperatingSystem.IsWindows() ? @"C:\Users\someone\comfy\input\x.png" : "/home/someone/comfy/input/x.png");
    var path = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "b" }"""), StudioTools.FinalQuality), default);
    var message = (await rig.UntilAsync(path.Id, StudioJobState.Failed)).Message;
    Require(message == StudioTools.StudioFailure, "A sentence of Studio that holds a path is not passed on: " + message);

    rig.Studio.FailWith = null;
    rig.Studio.Withhold = "sensitivity_check";
    var withheld = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "c" }"""), StudioTools.FinalQuality), default);
    var ended = await rig.UntilAsync(withheld.Id, StudioJobState.Withheld);
    Require(ended.Message == "Minnex Studio held the result back: its own check stopped it." && rig.Store.ListOf(rig.Photo.Id).Count == 0, "A result Studio withheld says so and why, and keeps nothing.");

    rig.Studio.Withhold = null;
    rig.Studio.Damaged = true;
    var damaged = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "d" }"""), StudioTools.FinalQuality), default);
    Require((await rig.UntilAsync(damaged.Id, StudioJobState.Failed)).Message!.Contains("damaged", StringComparison.Ordinal), "A result whose hash is not the one Studio gave is not kept.");
    rig.Studio.Damaged = false;

    rig.Studio.Tools["edit"] = new FakeTool(false, "models_missing", "Inpaint model");
    var refused = await Throws<StudioUnavailableException>(async () => await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "e" }"""), StudioTools.FinalQuality), default), "A tool that is not ready");
    rig.Studio.Tools["edit"] = new FakeTool(true);
    Require(refused.Code == "models_missing" && refused.Hint!.Contains("Install them", StringComparison.Ordinal) && rig.Studio.Submits.Count == 4, "A tool that is not ready is refused before any picture is sent, with the models and what to do: " + refused.Message);

    // Studio that stopped being ready between the status and the send says so, and the status is asked again.
    rig.Studio.RefuseSubmitsAsUnavailable = true;
    await rig.Status.GetAsync(true, default);
    var late = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Relight, Params("""{ "prompt": "f" }"""), StudioTools.FinalQuality), default);
    var unavailable = await rig.UntilAsync(late.Id, StudioJobState.Failed);
    Require(unavailable.Message!.Contains("Check the tool in Minnex Studio", StringComparison.Ordinal), "A tool Studio refuses at the send is said in words, not as a Studio that is out of reach: " + unavailable.Message);
  }

  private static async Task APhotoTooLargeForStudioIsRefusedAsync()
  {
    await using var rig = new Rig(width: StudioTools.MostEdge + 8, height: 8);
    var refused = await Throws<DerivativeException>(() => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "x" }"""), StudioTools.FinalQuality), default), "A photo wider than Studio takes");
    Require(refused.Code == "too_large" && refused.Message.Contains("8192", StringComparison.Ordinal), "A photo larger than Studio takes is refused at once, with the size: " + refused.Message);
    Require(Count(rig.Database, "studio_jobs") == 0 && rig.Studio.Submits.Count == 0 && rig.Studio.Uploads == 0, "Nothing is made and nothing is sent.");
  }

  // ---------- privacy ----------
  private static async Task AResultFollowsThePrivacyOfItsPhotoAndIsNoPhotoOfTheLibraryAsync()
  {
    await using var rig = new Rig();
    var preview = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.7 }"""), StudioTools.PreviewQuality), default);
    var ready = await rig.UntilAsync(preview.Id, StudioJobState.Ready);
    var kept = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "Sky" }"""), StudioTools.FinalQuality), default);
    var version = (await rig.UntilAsync(kept.Id, StudioJobState.Kept)).DerivativeId!;
    Require(rig.Store.Find(version) is not null && rig.Jobs.HeldResultFile(ready) is not null && rig.Jobs.ListOf(rig.Photo.Id).Count == 1, "A shown photo shows its generated version and its waiting preview.");

    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton(rig.Store);
    await using var app = builder.Build();
    app.MapDerivativeEndpoints();
    app.MapStudioEndpoints(rig.Status, rig.Jobs);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    async Task<JsonElement> Read(string path) => JsonDocument.Parse(await client.GetStringAsync(path)).RootElement.Clone();

    var listed = (await Read($"/api/app/photos/{rig.Photo.Id}/derivatives")).GetProperty("derivatives")[0];
    Require(listed.GetProperty("kind").GetString() == "studio" && listed.GetProperty("generated").GetBoolean() && listed.GetProperty("check").GetString() == "not_checked" && listed.GetProperty("label").GetString() == StudioTools.NotCheckedLabel, "The versions of a photo say a generated one is generated and not checked.");
    var jobs = (await Read($"/api/app/photos/{rig.Photo.Id}/studio/jobs")).GetProperty("jobs");
    Require(jobs.GetArrayLength() == 1 && jobs[0].GetProperty("generated").GetBoolean() && jobs[0].GetProperty("check").GetString() == "not_checked", "A job says the same.");

    foreach (var (how, veil, lift) in new (string, Action, Action)[]
    {
      ("hidden by its sensitivity", () => Execute(rig.Database.Path, "UPDATE item_sensitivity SET state = 'blurred', out_of_sight = 1 WHERE minnex_item_id = 'media_studio';"), () => Execute(rig.Database.Path, "UPDATE item_sensitivity SET state = 'not_sensitive', out_of_sight = 0 WHERE minnex_item_id = 'media_studio';")),
      ("left out", () => Execute(rig.Database.Path, "INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ('media_studio', 'photo', '2026-10-31');"), () => Execute(rig.Database.Path, "DELETE FROM left_out_photos;")),
    })
    {
      veil();
      Require(rig.Store.ListOf(rig.Photo.Id).Count == 0 && rig.Store.Find(version) is null, $"A photo that is {how} has no generated version to see.");
      Require(rig.Jobs.HeldResultFile(rig.Jobs.Get(ready.Id)!) is null, $"Nor a preview.");
      Require((await Read($"/api/app/photos/{rig.Photo.Id}/studio/jobs")).GetProperty("jobs").GetArrayLength() == 0, $"Nor a job in the list, when the photo is {how}.");
      Require((await client.GetAsync($"/api/app/studio/jobs/{ready.Id}")).StatusCode == HttpStatusCode.NotFound && (await client.GetAsync($"/api/app/studio/jobs/{ready.Id}/result")).StatusCode == HttpStatusCode.NotFound && (await client.GetAsync($"/api/app/derivatives/{version}/file")).StatusCode == HttpStatusCode.NotFound, $"The routes answer as if there were none, when the photo is {how}.");
      Require((await client.PostAsync($"/api/app/studio/jobs/{ready.Id}/keep", null)).StatusCode == HttpStatusCode.NotFound, "A hidden photo's preview is not kept.");
      var start = await Throws<DerivativeException>(() => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "again" }"""), StudioTools.FinalQuality), default), "A hidden photo");
      Require(start.Code == "minnex_item_not_found", $"No job starts on a photo that is {how}.");
      lift();
      Require(rig.Store.ListOf(rig.Photo.Id).Count == 1 && rig.Jobs.HeldResultFile(rig.Jobs.Get(ready.Id)!) is not null, $"They are back when the photo is no longer {how}.");
    }

    Require(Count(rig.Database, "photo_derivatives") == 1 && Scalar<long>(rig.Database.Path, "SELECT generated FROM photo_derivatives;") == 1, "The generated flag is kept on the row.");
    await app.StopAsync();
  }

  private static async Task AnAnimationIsKeptAsAVideoWithThePhotoAsItsPosterAsync()
  {
    await using var rig = new Rig();
    rig.Studio.OutputMedia = "video/mp4";
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Animate, Params("""{ "prompt": "Wind in the trees", "seconds": 4 }"""), StudioTools.FinalQuality), default);
    var kept = await rig.UntilAsync(job.Id, StudioJobState.Kept);
    var version = rig.Store.Find(kept.DerivativeId!)!;
    Require(version.Format == "mp4" && version.Generated && version.Recipe["params"]!["seconds"]!.GetValue<double>() == 4, "An animation is a video version, generated, with its settings.");
    Require(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PictureOf(rig.Store, version)))) == rig.Studio.OutputSha, "Its file is what Studio made.");
    Require(rig.Store.ExistingFile(version, thumbnail: true) is not null, "Its preview is the photo it was made from.");

    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton(rig.Store);
    await using var app = builder.Build();
    app.MapDerivativeEndpoints();
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    using var file = await client.GetAsync($"/api/app/derivatives/{version.Id}/file");
    Require(file.Content.Headers.ContentType?.MediaType == "video/mp4", "The video is served as a video.");
    var asBase = await Throws<DerivativeException>(() => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "x" }"""), StudioTools.FinalQuality, From: version.Id), default), "A video as the base");
    Require(asBase.Code == DerivativeEditor.NotEditable, "A video is no picture to start a tool from.");
    await app.StopAsync();
  }

  private static async Task ThePreviewsThatWaitTooLongGoAsync()
  {
    var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
    await using var rig = new Rig(clock: () => now);
    var preview = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.7 }"""), StudioTools.PreviewQuality), default);
    var ready = await rig.UntilAsync(preview.Id, StudioJobState.Ready);
    var file = rig.Jobs.HeldResultFile(ready)!;
    now = now.AddHours(23);
    rig.Jobs.ExpireHeld();
    Require(File.Exists(file) && rig.Jobs.Get(preview.Id)!.State == StudioJobState.Ready, "A preview waits a day for the word.");
    now = now.AddHours(2);
    rig.Jobs.ExpireHeld();
    Require(!File.Exists(file) && rig.Jobs.Get(preview.Id)!.State == StudioJobState.Discarded, "A preview that waited longer goes.");
    now = now.AddDays(8);
    rig.Jobs.ExpireHeld();
    Require(rig.Jobs.Get(preview.Id) is null, "The record of an ended job goes after a week.");
  }

  // ---------- the routes ----------
  private static async Task TheRoutesStartFollowAndKeepJobsAsync()
  {
    await using var rig = new Rig();
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton(rig.Store);
    await using var app = builder.Build();
    // The routes keep the status a few seconds; the jobs ask Studio every time.
    app.MapStudioEndpoints(new StudioStatus(rig.Link), rig.Jobs);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

    async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod method, string path, object? body = null)
    {
      using var request = new HttpRequestMessage(method, path);
      if (body is not null)
      {
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
      }

      using var response = await client.SendAsync(request);
      return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    var (statusCode, status) = await Send(HttpMethod.Get, "/api/app/studio/status");
    Require(statusCode == HttpStatusCode.OK && status.GetProperty("connected").GetBoolean() && status.GetProperty("tools").GetArrayLength() == 5, "The status route lists the five tools.");
    var asked = rig.Studio.Count("studio.photos.status");
    await Send(HttpMethod.Get, "/api/app/studio/status");
    Require(rig.Studio.Count("studio.photos.status") == asked, "A second ask within the time reads the kept answer.");
    await Send(HttpMethod.Get, "/api/app/studio/status?fresh=1");
    Require(rig.Studio.Count("studio.photos.status") == asked + 1, "Check again asks Studio.");

    var (wrong, wrongBody) = await Send(HttpMethod.Post, $"/api/app/photos/{rig.Photo.Id}/studio", new { tool = "edit", @params = new { prompt = "" }, quality = "final" });
    Require(wrong == HttpStatusCode.BadRequest && wrongBody.GetProperty("error").GetProperty("details").GetProperty("field").GetString() == "params.prompt", "A wrong setting is a 400 with the field.");
    var (unknown, _) = await Send(HttpMethod.Post, $"/api/app/photos/media_nobody/studio", new { tool = "edit", @params = new { prompt = "x" }, quality = "final" });
    Require(unknown == HttpStatusCode.NotFound, "A photo that does not exist is a 404.");

    var (started, startBody) = await Send(HttpMethod.Post, $"/api/app/photos/{rig.Photo.Id}/studio", new { tool = "relight", @params = new { prompt = "warm", direction = "left" }, quality = "preview" });
    Require(started == HttpStatusCode.Accepted, "A job starts with a 202.");
    var id = startBody.GetProperty("job").GetProperty("id").GetString()!;
    await rig.UntilAsync(id, StudioJobState.Ready);
    var (_, job) = await Send(HttpMethod.Get, $"/api/app/studio/jobs/{id}");
    Require(job.GetProperty("job").GetProperty("state").GetString() == "ready" && job.GetProperty("job").GetProperty("resultUrl").GetString() == $"/api/app/studio/jobs/{id}/result", "The job says where its preview is.");
    using (var result = await client.GetAsync($"/api/app/studio/jobs/{id}/result"))
    {
      Require(result.Content.Headers.ContentType?.MediaType == "image/png" && (await result.Content.ReadAsByteArrayAsync()).Length > 100, "The preview is a picture.");
    }

    var (keptStatus, keptBody) = await Send(HttpMethod.Post, $"/api/app/studio/jobs/{id}/keep");
    Require(keptStatus == HttpStatusCode.Accepted && keptBody.GetProperty("job").GetProperty("quality").GetString() == "final" && keptBody.GetProperty("job").GetProperty("previewOf").GetString() == id, "Keep runs the full-quality job of the preview.");
    var finalId = keptBody.GetProperty("job").GetProperty("id").GetString()!;
    await rig.UntilAsync(finalId, StudioJobState.Ready);
    var (_, finalBody) = await Send(HttpMethod.Get, $"/api/app/studio/jobs/{finalId}");
    Require(finalBody.GetProperty("job").GetProperty("resultUrl").GetString() == $"/api/app/studio/jobs/{finalId}/result", "The full quality result waits with its own picture.");
    var (secondStatus, _) = await Send(HttpMethod.Post, $"/api/app/studio/jobs/{finalId}/keep");
    Require(secondStatus == HttpStatusCode.Accepted, "The second word keeps it.");
    await rig.UntilAsync(finalId, StudioJobState.Kept);

    rig.Studio.Hold = true;
    var (_, long1) = await Send(HttpMethod.Post, $"/api/app/photos/{rig.Photo.Id}/studio", new { tool = "edit", @params = new { prompt = "x" }, quality = "final" });
    var (cancelStatus, cancelBody) = await Send(HttpMethod.Post, $"/api/app/studio/jobs/{long1.GetProperty("job").GetProperty("id").GetString()}/cancel");
    Require(cancelStatus == HttpStatusCode.OK && cancelBody.GetProperty("job").GetProperty("state").GetString() == "cancelled", "The cancel route ends the job.");

    rig.Studio.Tools["edit"] = new FakeTool(false, "models_missing", "Inpaint model");
    await Send(HttpMethod.Get, "/api/app/studio/status?fresh=1");
    var (busy, busyBody) = await Send(HttpMethod.Post, $"/api/app/photos/{rig.Photo.Id}/studio", new { tool = "edit", @params = new { prompt = "y" }, quality = "final" });
    var details = busyBody.GetProperty("error").GetProperty("details");
    Require(busy == HttpStatusCode.ServiceUnavailable && details.GetProperty("state").GetString() == "models_missing" && details.GetProperty("hint").GetString()!.Contains("Install", StringComparison.Ordinal), "A tool that is not ready is a 503 with the reason and what to do.");

    rig.Studio.WriteRecord(stopped: true);
    await rig.Studio.StopAsync();
    await Send(HttpMethod.Get, "/api/app/studio/status?fresh=1");
    var (offline, offlineBody) = await Send(HttpMethod.Post, $"/api/app/photos/{rig.Photo.Id}/studio", new { tool = "relight", @params = new { prompt = "y" }, quality = "final" });
    Require(offline == HttpStatusCode.ServiceUnavailable && offlineBody.GetProperty("error").GetProperty("message").GetString() == "Minnex Studio is not running.", "Studio that is not running is a 503 that says so.");
    await app.StopAsync();
  }

  // ---------- support ----------
  private static JsonElement Params(string text) => JsonDocument.Parse(text).RootElement.Clone();

  private static T Throws<T>(Action action, string what) where T : Exception
  {
    try
    {
      action();
    }
    catch (T exception)
    {
      return exception;
    }

    throw new InvalidOperationException($"{what} should have failed with {typeof(T).Name}.");
  }

  private static async Task<T> Throws<T>(Func<Task> action, string what) where T : Exception
  {
    try
    {
      await action();
    }
    catch (T exception)
    {
      return exception;
    }

    throw new InvalidOperationException($"{what} should have failed with {typeof(T).Name}.");
  }

  private static long Count(TestDatabase database, string table) => Scalar<long>(database.Path, $"SELECT COUNT(*) FROM {table};");

  /// <summary>Whether two pictures hold the same pixels: the same size, and no band differs by more than a step of rounding.</summary>
  private static bool SamePixels(byte[] a, byte[] b)
  {
    using var one = Image.NewFromBuffer(a);
    using var two = Image.NewFromBuffer(b);
    if (one.Width != two.Width || one.Height != two.Height || one.Bands != two.Bands)
    {
      return false;
    }

    using var difference = (one - two).Abs();
    return difference.Max() <= 2;
  }

  private static string PictureOf(DerivativeStore store, DerivativeRow row) => store.PictureFileAsync(row, CancellationToken.None).GetAwaiter().GetResult()!;

  private static IMediaDecodeAdapter Decoder() => new MediaDecodeFixtureAdapter(request => MediaDecodeResult.Succeeded(
      FingerprintDecodePath.LibvipsStill,
      PerceptualInputArtifactClass.SourceDecode,
      request.SourcePath,
      readDimensions: () =>
      {
        using var header = Image.NewFromFile(request.SourcePath, access: Enums.Access.Sequential);
        return (header.Width, header.Height);
      }));

  private static byte[] Png(int width, int height, params double[] colour)
  {
    using var image = (Image.Black(width, height, bands: 3) + colour).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
    return image.PngsaveBuffer();
  }

  /// <summary>A library with a photo that is shown, Studio as a local server, and the jobs of Photos on it.</summary>
  private sealed class Rig : IAsyncDisposable
  {
    private readonly TempFolder folder = new();
    private readonly Func<DateTimeOffset>? clock;
    private readonly StudioJobs.Options? options;
    private readonly List<StudioJobs> made = new();

    public Rig(int width = 40, int height = 30, Func<DateTimeOffset>? clock = null, byte[]? photo = null, string name = "studio.png", StudioJobs.Options? options = null)
    {
      this.clock = clock;
      this.options = options;
      Database = CreateDatabase();
      var path = System.IO.Path.Combine(Database.Root, "photos", name);
      Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
      File.WriteAllBytes(path, photo ?? Png(width, height, 200, 120, 40));
      SeedLibraryItem(Database.Path, "media_studio", path, width, height);
      Execute(
          Database.Path,
          """
          INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
          VALUES ('media_studio', 1, NULL, 'policy', 'no_faces', 'read', 'not_sensitive', 0, '2026-10-31T10:00:00.000Z');
          """);
      Photo = new PhotoRef("media_studio", path);
      Store = clock is null ? new DerivativeStore(Database.Path, new DerivativeEditor(Database.Path, Decoder())) : new DerivativeStore(Database.Path, new DerivativeEditor(Database.Path, Decoder()), clock);
      JobStore = new StudioJobStore(Database.Path, clock);
      Intent = LibraryIdentityIntent.Create(Database.Path, "host_test", clock, renderer: Store, studio: JobStore).Intent;
      Studio = new FakeStudio(folder.Path);
      Link = new StudioLink(Studio.Apps);
      Status = new StudioStatus(Link, TimeSpan.Zero);
      Jobs = NewJobs();
    }

    public TestDatabase Database { get; }

    public PhotoRef Photo { get; }

    public DerivativeStore Store { get; }

    public StudioJobStore JobStore { get; }

    public IntentService Intent { get; }

    public FakeStudio Studio { get; }

    public StudioLink Link { get; }

    public StudioStatus Status { get; }

    public StudioJobs Jobs { get; private set; }

    public StudioJobs NewJobs()
    {
      var jobs = new StudioJobs(JobStore, Link, Status, Store, Intent, options ?? Quick with { HeldFor = TimeSpan.FromHours(24) });
      made.Add(jobs);
      Jobs = jobs;
      return jobs;
    }

    /// <summary>Waits until the job is in the state; a job that ends in another state fails the test with its words.</summary>
    public async Task<StudioJobRow> UntilAsync(string id, string state)
    {
      var end = Environment.TickCount64 + (long)LongestWait.TotalMilliseconds;
      while (Environment.TickCount64 < end)
      {
        var row = JobStore.Get(id) ?? throw new InvalidOperationException($"No job {id}.");
        if (row.State == state)
        {
          return row;
        }

        if (!StudioJobState.IsUnfinished(row.State) && row.State != StudioJobState.Ready)
        {
          throw new InvalidOperationException($"The job ended as {row.State} ({row.Message}), not {state}.");
        }

        await Task.Delay(PollStep);
      }

      throw new InvalidOperationException($"The job did not reach {state}: {JobStore.Get(id)?.State} {JobStore.Get(id)?.Message}.");
    }

    public async Task UntilAsync(Func<bool> condition, string what)
    {
      var end = Environment.TickCount64 + (long)LongestWait.TotalMilliseconds;
      while (!condition() && Environment.TickCount64 < end)
      {
        await Task.Delay(PollStep);
      }

      Require(condition(), $"{what} in time.");
    }

    public async ValueTask DisposeAsync()
    {
      foreach (var jobs in made)
      {
        await jobs.DisposeAsync();
      }

      Link.Dispose();
      await Studio.DisposeAsync();
      Require(Studio.Violations.Count == 0, "The Studio double was given or answered what the contract does not allow: " + string.Join(" | ", Studio.Violations));
      Database.Dispose();
      folder.Dispose();
    }
  }

  private sealed record PhotoRef(string Id, string Path);

  private sealed record FakeTool(bool Ready, string? Reason = null, params string[] Missing);

  private sealed class TempFolder : IDisposable
  {
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex-studio-" + Guid.NewGuid().ToString("N"));

    public TempFolder() => Directory.CreateDirectory(Path);

    public void Dispose() => Directory.Delete(Path, recursive: true);
  }

  /// <summary>
  /// Minnex Studio as a local server: its app record and token file, <c>/health</c>, the uploads, the four calls of
  /// <c>studio.photos.*</c> and the output files. A job runs for <see cref="StepsToFinish"/> asks, or until
  /// <see cref="Hold"/> is let go; the knobs make it fail, withhold, answer late, lose answers or change its token.
  /// </summary>
  private sealed class FakeStudio : IAsyncDisposable
  {
    private readonly HttpListener listener = new();
    private readonly Task serving;
    private readonly int port;
    private readonly string tokenFile;
    private readonly object gate = new();
    private readonly Dictionary<string, FakeJob> jobs = new();
    private readonly Dictionary<string, (byte[] Data, string MediaType)> uploads = new();
    private readonly Dictionary<string, byte[]> files = new();
    private readonly List<string> calls = new();
    private int dropped;
    private int fileNumber;

    public FakeStudio(string root)
    {
      Apps = System.IO.Path.Combine(root, "apps");
      Directory.CreateDirectory(Apps);
      port = Port();
      listener.Prefixes.Add($"http://127.0.0.1:{port}/");
      listener.Start();
      tokenFile = System.IO.Path.Combine(Apps, "studio.token");
      File.WriteAllText(tokenFile, Token);
      foreach (var tool in StudioTools.All)
      {
        Tools[tool] = new FakeTool(true);
      }

      WriteRecord();
      serving = Task.Run(ServeAsync);
    }

    private sealed class FakeJob(string id, string tool, JsonNode submit, long seed)
    {
      public string Id { get; } = id;
      public string Tool { get; } = tool;
      public JsonNode Submit { get; } = submit;
      public long Seed { get; } = seed;
      public int Asks { get; set; }
      public bool Cancelled { get; set; }
    }

    public string Apps { get; }

    public string Token { get; private set; } = "token-of-the-fake-studio";

    public string Executable { get; set; } = "minnex-studio";

    public Dictionary<string, FakeTool> Tools { get; } = new();

    public int StepsToFinish { get; set; } = 2;

    public bool Hold { get; set; }

    public string? FailWith { get; set; }

    public string? Withhold { get; set; }

    public bool Damaged { get; set; }

    public string OutputMedia { get; set; } = "image/png";

    public bool RefuseEveryToken { get; set; }

    public bool RefuseSubmitsAsUnavailable { get; set; }

    public bool StopAnsweringSubmits { get; set; }

    public int DropSubmitAnswers { get; set; }

    /// <summary>How many uploads Studio says it lost at the next submits (400 on <c>imageUploadId</c>).</summary>
    public int LoseUploads { get; set; }

    /// <summary>Submits refused for their margins (400 on <c>params.margins</c>).</summary>
    public bool RefuseMargins { get; set; }

    /// <summary>Uploads refused as too large (413).</summary>
    public bool RefuseUploadsAsTooLarge { get; set; }

    /// <summary>How many gets are answered 429 with <see cref="RetryAfterSeconds"/>.</summary>
    public int BusyGets { get; set; }

    public int RetryAfterSeconds { get; set; } = 1;

    /// <summary>How many gets are answered 500.</summary>
    public int FailingGets { get; set; }

    /// <summary>Gets that are answered 500 for ever.</summary>
    public bool AlwaysFailGets { get; set; }

    /// <summary>The status is answered with a body that is not the contract's.</summary>
    public bool MalformedStatus { get; set; }

    /// <summary>A result is no longer held when Photos asks for it (404).</summary>
    public bool ResultsExpire { get; set; }

    /// <summary>How many takes of a result are cut off half way.</summary>
    public int CutTakes { get; set; }

    /// <summary>Jobs of full quality fail; previews do not.</summary>
    public bool FailFinals { get; set; }

    /// <summary>How long a submit is held before it is answered.</summary>
    public TimeSpan SubmitDelay { get; set; }

    /// <summary>What the double was given or answered that the contract does not allow (minnex.core schemas/studio/photos.json).</summary>
    public List<string> Violations { get; } = new();

    public int RefusedCount { get; private set; }

    public List<JsonNode> Submits { get; } = new();

    public List<string> TokensSeen { get; } = new();

    public List<string> Cancels { get; } = new();

    public List<TimeSpan> PollTimes { get; } = new();

    public string? LastJobId { get; private set; }

    public string OutputSha { get; private set; } = string.Empty;

    /// <summary>How many times a result file was asked for and served.</summary>
    public int Takes { get; private set; }

    /// <summary>How many gets were answered 429.</summary>
    public int BusyAnswers { get; private set; }

    public int Uploads => uploads.Count;

    public int JobCount
    {
      get
      {
        lock (gate)
        {
          return jobs.Count;
        }
      }
    }

    public string RecordPath => System.IO.Path.Combine(Apps, "studio.json");

    public int Count(string capability)
    {
      lock (gate)
      {
        return calls.Count(call => call == capability.Replace("studio.photos.", string.Empty, StringComparison.Ordinal));
      }
    }

    public (byte[] Data, string MediaType) UploadOf(string id)
    {
      lock (gate)
      {
        return uploads[id];
      }
    }

    public void ForgetJobs()
    {
      lock (gate)
      {
        jobs.Clear();
      }
    }

    public void NewToken()
    {
      Token = "another-token-of-the-fake-studio";
      File.WriteAllText(tokenFile, Token);
    }

    public void WriteRecord(bool stopped = false, int? pid = null, string? startedAt = null, string? url = null)
    {
      JsonNode running = stopped ? null! : new JsonObject
      {
        ["pid"] = pid ?? Environment.ProcessId,
        ["startedAt"] = startedAt ?? DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        ["url"] = url ?? $"http://127.0.0.1:{port}",
        ["tokenFile"] = tokenFile,
      };
      File.WriteAllText(RecordPath, new JsonObject
      {
        ["format"] = "minnex.app/1",
        ["app"] = "studio",
        ["name"] = "Minnex Studio",
        ["kind"] = "app",
        ["version"] = "1.0.0",
        ["executable"] = Executable,
        ["running"] = running,
      }.ToJsonString());
    }

    public async Task StopAsync()
    {
      if (listener.IsListening)
      {
        listener.Stop();
        listener.Close();
      }

      await serving.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private static int Port()
    {
      var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
      probe.Start();
      var port = ((IPEndPoint)probe.LocalEndpoint).Port;
      probe.Stop();
      return port;
    }

    private async Task ServeAsync()
    {
      while (listener.IsListening)
      {
        HttpListenerContext context;
        try
        {
          context = await listener.GetContextAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
          // The listener was stopped and closed between the check and the call (a closed one has an invalid handle).
          return;
        }

        _ = Task.Run(async () =>
        {
          try
          {
            await AnswerAsync(context).ConfigureAwait(false);
          }
          catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
          {
            // The caller left.
          }
          finally
          {
            try
            {
              context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
            }
          }
        });
      }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
      var path = context.Request.Url!.AbsolutePath;
      if (path == "/health")
      {
        await Json(context, 200, new JsonObject { ["status"] = "ok", ["app"] = "studio", ["version"] = "1.0.0" });
        return;
      }

      var bearer = context.Request.Headers["Authorization"]?.Replace("Bearer ", string.Empty, StringComparison.Ordinal) ?? string.Empty;
      lock (gate)
      {
        TokensSeen.Add(bearer);
      }

      if (RefuseEveryToken || bearer != Token)
      {
        lock (gate)
        {
          RefusedCount++;
        }

        await Json(context, 401, Error("unauthorized", "The token is wrong."));
        return;
      }

      if (path == "/api/v1/uploads")
      {
        using var memory = new MemoryStream();
        await context.Request.InputStream.CopyToAsync(memory);
        if (RefuseUploadsAsTooLarge)
        {
          await Json(context, 413, Error("too_large", "The upload is larger than Studio takes."));
          return;
        }

        var id = $"up_{Guid.NewGuid():N}"[..11];
        lock (gate)
        {
          uploads[id] = (memory.ToArray(), context.Request.ContentType ?? string.Empty);
        }

        await Json(context, 200, new JsonObject { ["upload"] = new JsonObject { ["id"] = id, ["bytes"] = memory.Length, ["mediaType"] = context.Request.ContentType } });
        return;
      }

      if (path.StartsWith("/api/v1/files/", StringComparison.Ordinal))
      {
        byte[]? file;
        lock (gate)
        {
          files.TryGetValue(path["/api/v1/files/".Length..], out file);
        }

        if (file is null || ResultsExpire)
        {
          await Json(context, 404, Error("not_found", "There is no such file."));
          return;
        }

        lock (gate)
        {
          Takes++;
        }

        context.Response.ContentType = OutputMedia;
        context.Response.ContentLength64 = file.Length;
        bool cut;
        lock (gate)
        {
          cut = CutTakes > 0;
          if (cut)
          {
            CutTakes--;
          }
        }

        if (cut)
        {
          // Half of the file, then the connection goes.
          await context.Response.OutputStream.WriteAsync(file.AsMemory(0, file.Length / 2));
          await context.Response.OutputStream.FlushAsync();
          context.Response.Abort();
          return;
        }

        await context.Response.OutputStream.WriteAsync(file);
        return;
      }

      const string Prefix = "/api/v1/studio.photos.";
      if (!path.StartsWith(Prefix, StringComparison.Ordinal))
      {
        await Json(context, 404, Error("not_found", "There is no such route."));
        return;
      }

      var capability = path[Prefix.Length..];
      JsonNode? body = null;
      using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
      {
        var text = await reader.ReadToEndAsync();
        body = text.Length == 0 ? null : JsonNode.Parse(text);
      }

      lock (gate)
      {
        calls.Add(capability);
        if (capability == "get")
        {
          PollTimes.Add(TimeSpan.FromTicks(Environment.TickCount64 * TimeSpan.TicksPerMillisecond));
        }
      }

      switch (capability)
      {
        case "status":
          if (MalformedStatus)
          {
            await Write(context, 200, new JsonObject { ["ready"] = "yes", ["tools"] = "all of them" });
            return;
          }

          var statusBody = StatusBody();
          Check("status", "status", statusBody);
          await Json(context, 200, statusBody);
          return;
        case "submit":
          await SubmitAsync(context, body!.AsObject());
          return;
        case "get":
          await GetAsync(context, (string)body!["job"]!);
          return;
        case "cancel":
          await CancelAsync(context, (string)body!["job"]!);
          return;
        default:
          await Json(context, 404, Error("unknown_capability", "There is no such capability."));
          return;
      }
    }

    private JsonObject StatusBody()
    {
      var tools = new JsonArray();
      foreach (var (name, tool) in Tools)
      {
        var entry = new JsonObject { ["tool"] = name, ["ready"] = tool.Ready };
        if (!tool.Ready)
        {
          entry["reason"] = tool.Reason;
          if (tool.Missing.Length > 0)
          {
            entry["missing"] = new JsonArray(tool.Missing.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray());
          }
        }

        tools.Add(entry);
      }

      return new JsonObject { ["ready"] = Tools.Values.Any(tool => tool.Ready), ["version"] = "1.0.0", ["tools"] = tools };
    }

    private async Task SubmitAsync(HttpListenerContext context, JsonObject body)
    {
      Check("submit", "submit", body);
      if (SubmitDelay > TimeSpan.Zero)
      {
        await Task.Delay(SubmitDelay);
      }

      bool drop;
      bool lose;
      lock (gate)
      {
        Submits.Add(body.DeepClone());
        lose = LoseUploads > 0 || !uploads.ContainsKey((string?)body["imageUploadId"] ?? string.Empty);
        if (LoseUploads > 0)
        {
          LoseUploads--;
        }
        drop = dropped < DropSubmitAnswers;
        if (drop)
        {
          dropped++;
        }
      }

      if (StopAnsweringSubmits)
      {
        context.Response.Abort();
        return;
      }

      if (lose)
      {
        await Json(context, 400, new JsonObject { ["error"] = new JsonObject { ["code"] = "invalid_input", ["message"] = "There is no such upload.", ["field"] = "imageUploadId" } });
        return;
      }

      if (RefuseMargins)
      {
        await Json(context, 400, new JsonObject { ["error"] = new JsonObject { ["code"] = "invalid_input", ["message"] = "The margins make a picture larger than 8192 pixels on a side.", ["field"] = "params.margins" } });
        return;
      }

      if (RefuseSubmitsAsUnavailable)
      {
        await Json(context, 503, new JsonObject { ["error"] = new JsonObject { ["code"] = "tool_unavailable", ["message"] = "The tool models_missing: Inpaint model.", ["hint"] = "Inpaint model" } });
        return;
      }

      FakeJob job;
      lock (gate)
      {
        var key = (string?)body["idempotencyKey"];
        job = jobs.Values.FirstOrDefault(entry => key is not null && (string?)entry.Submit["idempotencyKey"] == key)
            ?? Create(body);
        LastJobId = job.Id;
      }

      if (drop)
      {
        // The job is made, and the answer never arrives.
        context.Response.Abort();
        return;
      }

      await Json(context, 200, new JsonObject { ["job"] = Checked(JobBody(job)), ["changeId"] = job.Id, ["summary"] = "Started." });
    }

    /// <summary>A job as the double answers it, checked against the contract's job.</summary>
    private JsonObject Checked(JsonObject job)
    {
      Check("job", "jobEnvelope", new JsonObject { ["job"] = job.DeepClone() });
      return job;
    }

    private FakeJob Create(JsonObject body)
    {
      var job = new FakeJob($"sj_{Guid.NewGuid():N}"[..11], (string)body["tool"]!, body.DeepClone(), body["seed"] is { } seed ? (long)seed : 184467);
      jobs[job.Id] = job;
      return job;
    }

    private async Task GetAsync(HttpListenerContext context, string id)
    {
      FakeJob? job;
      lock (gate)
      {
        jobs.TryGetValue(id, out job);
        if (job is not null)
        {
          job.Asks++;
        }
      }

      if (job is null)
      {
        await Json(context, 404, Error("not_found", $"There is no job {id}."));
        return;
      }

      bool busy, failing;
      lock (gate)
      {
        busy = BusyGets > 0;
        failing = !busy && (AlwaysFailGets || FailingGets > 0);
        if (busy)
        {
          BusyGets--;
          BusyAnswers++;
        }
        else if (failing && !AlwaysFailGets)
        {
          FailingGets--;
        }
      }

      if (busy)
      {
        context.Response.Headers["Retry-After"] = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await Json(context, 429, Error("rate_limited", "Studio is busy."));
        return;
      }

      if (failing)
      {
        await Json(context, 500, Error("internal", "Studio failed for a moment."));
        return;
      }

      await Json(context, 200, new JsonObject { ["job"] = Checked(JobBody(job)) });
    }

    private async Task CancelAsync(HttpListenerContext context, string id)
    {
      FakeJob? job;
      lock (gate)
      {
        jobs.TryGetValue(id, out job);
        if (job is not null)
        {
          job.Cancelled = true;
          Cancels.Add(id);
        }
      }

      if (job is null)
      {
        await Json(context, 404, Error("not_found", $"There is no job {id}."));
        return;
      }

      await Json(context, 200, new JsonObject { ["job"] = Checked(JobBody(job)), ["changeId"] = id, ["summary"] = "Cancelled." });
    }

    private JsonObject JobBody(FakeJob job)
    {
      var recipeBase = new JsonObject
      {
        ["tool"] = job.Tool,
        ["params"] = job.Submit["params"]!.DeepClone(),
        ["seed"] = job.Seed,
        ["quality"] = (string?)job.Submit["quality"],
        ["workflow"] = new JsonObject { ["id"] = "photo-edit", ["version"] = "3" },
        ["models"] = new JsonArray(new JsonObject { ["name"] = "Example model" }),
        ["studio"] = "1.0.0",
        ["source"] = job.Submit["source"]!.DeepClone(),
        ["input"] = new JsonObject { ["sha256"] = new string('a', 64), ["width"] = 40, ["height"] = 30 },
        ["output"] = new JsonObject { ["width"] = 60, ["height"] = 40 },
        ["enlarged"] = false,
      };
      if (job.Cancelled)
      {
        return Job(job, "cancelled", null);
      }

      if (Hold || job.Asks < StepsToFinish)
      {
        return Job(job, job.Asks == 0 ? "queued" : "running", null, percent: 40);
      }

      if (FailWith is not null || (FailFinals && (string?)job.Submit["quality"] == "final"))
      {
        var words = FailWith ?? "The full quality run stopped.";
        return Job(job, "failed", null, error: new JsonObject { ["error"] = new JsonObject { ["code"] = "internal", ["message"] = words } });
      }

      if (Withhold is not null)
      {
        return Job(job, "succeeded", recipeBase, output: new JsonObject { ["name"] = "image", ["state"] = "withheld", ["reason"] = Withhold, ["mediaType"] = "image/png" });
      }

      var bytes = OutputMedia.StartsWith("video/", StringComparison.Ordinal) ? Encoding.ASCII.GetBytes("not-really-a-video-but-bytes") : Png(60, 40, 10, 90, 200);
      var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
      var fileId = $"f_{Interlocked.Increment(ref fileNumber)}";
      files[fileId] = bytes;
      OutputSha = sha;
      var output = new JsonObject
      {
        ["name"] = OutputMedia.StartsWith("video/", StringComparison.Ordinal) ? "video" : "image",
        ["state"] = "ready",
        ["url"] = $"/api/v1/files/{fileId}",
        ["mediaType"] = OutputMedia,
        ["bytes"] = bytes.Length,
        ["sha256"] = Damaged ? new string('0', 64) : sha,
        ["width"] = 60,
        ["height"] = 40,
      };
      return Job(job, "succeeded", recipeBase, output: output);
    }

    private static JsonObject Job(FakeJob job, string state, JsonObject? recipe, int percent = 100, JsonObject? error = null, JsonObject? output = null) => new()
    {
      ["id"] = job.Id,
      ["tool"] = job.Tool,
      ["state"] = state,
      ["progress"] = new JsonObject { ["percent"] = percent, ["step"] = state == "succeeded" ? "Saving" : "Generating" },
      ["createdAt"] = "2026-10-31T10:00:00Z",
      ["finishedAt"] = state is "succeeded" or "failed" or "cancelled" ? "2026-10-31T10:00:41Z" : null,
      ["outputs"] = output is null ? new JsonArray() : new JsonArray(output),
      ["recipe"] = recipe,
      ["error"] = error,
    };

    private static JsonObject Error(string code, string message) => new() { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    /// <summary>Notes what the contract does not allow in a body the double was given or answers.</summary>
    private void Check(string what, string definition, JsonNode? body)
    {
      var errors = definition == "error" ? StudioContractSchema.Contract.CheckError(body) : StudioContractSchema.Contract.Check(definition, body);
      if (errors.Count > 0)
      {
        lock (gate)
        {
          Violations.Add($"{what}: {string.Join("; ", errors)} in {body?.ToJsonString()}");
        }
      }
    }

    private async Task Json(HttpListenerContext context, int status, JsonObject body)
    {
      if (status != 200)
      {
        Check($"error {status}", "error", body);
      }

      await Write(context, status, body);
    }

    private static async Task Write(HttpListenerContext context, int status, JsonObject body)
    {
      var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
      context.Response.StatusCode = status;
      context.Response.ContentType = "application/json";
      context.Response.ContentLength64 = bytes.Length;
      await context.Response.OutputStream.WriteAsync(bytes);
    }
  }
}
