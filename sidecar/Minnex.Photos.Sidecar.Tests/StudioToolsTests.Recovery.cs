using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Studio;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetVips;
using static ThumbnailTestSupport;

/// <summary>
/// How the Studio tools hold up when things go wrong, against the Studio double that checks every body it is given and
/// answers against the contract's schema: the two words that keep a restored photo, a status Photos cannot read, a
/// record of another process or another computer, a client let go while a call is on it, a result cut off, damaged or
/// gone, a Studio that is not up yet or busy, a Studio version that an undo brings back after a day, a save that fails,
/// what leaves Photos with a picture, the photos that are not sent, and the races of a double click and a cancel.
/// </summary>
internal static partial class StudioToolsTests
{
  private static async Task RunRecoveryAsync()
  {
    TheDoubleHoldsToTheContract();
    await KeepIsTwoWordsAndTheFullSizeResultIsSeenFirstAsync();
    await AFullQualityRunThatFailsKeepsThePreviewAsync();
    await AStatusPhotosCannotReadSaysSoAndIsAskedAgainAsync();
    await ARecordOfAnotherProcessOrComputerIsNotUsedAsync();
    await AClientLetGoFinishesTheCallsOnItAsync();
    await AResultCutOffOrDamagedIsTakenAgainAndAGoneOneIsSaidAsync();
    await AJobWaitsForStudioThatIsNotUpYetAsync();
    await AStudioThatIsBusyOrFailsForAMomentIsAskedAgainAsync();
    await AStudioVersionAnUndoBringsBackAfterADayHasItsFileAsync();
    await ASaveThatFailsKeepsTheResultToTryAgainAsync();
    await OnlyThePicturesPixelsAndProfileLeavePhotosAsync();
    await APhotoThatIsNotShownAsItIsIsNotSentAndAGeneratedVersionIsNotEditedAsync();
    await ARequestMadeTwiceAtOnceIsOneJobAndTheLimitHoldsAsync();
    await ACancelWhileTheJobIsSentReachesStudioAsync();
    await AnExpandThatWouldBeTooLargeIsRefusedAsync();
    ThePathsOfAComputerNeverReachTheWords();
    await AnErrorInPhotosIsSaidAsPhotosOwnAsync();
    await AResultOfAPhotoHiddenMeanwhileIsNotKeptAsync();
    await TheJobsOfAPhotoThatIsGoneGoWithItAsync();
  }

  /// <summary>The checks of the double find what the contract rules out, so a test that passes was checked.</summary>
  private static void TheDoubleHoldsToTheContract()
  {
    var contract = StudioContractSchema.Contract;
    var submit = new JsonObject { ["tool"] = "edit", ["params"] = new JsonObject { ["prompt"] = "x" }, ["imageUploadId"] = "up_1", ["quality"] = "final", ["source"] = new JsonObject { ["app"] = "photos", ["kind"] = "item", ["id"] = "media_1" } };
    Require(contract.Check("submit", submit).Count == 0, "A submit of the contract passes: " + string.Join("; ", contract.Check("submit", submit)));
    var extra = (JsonObject)submit.DeepClone();
    extra["path"] = "C:/photos/x.jpg";
    Require(contract.Check("submit", extra).Any(error => error.Contains("path", StringComparison.Ordinal)), "A submit with a field the contract does not have fails.");
    var badParams = (JsonObject)submit.DeepClone();
    badParams["params"] = new JsonObject { ["prompt"] = "", ["strength"] = 2 };
    Require(contract.Check("submit", badParams).Count >= 2, "A submit whose settings break the tool's rules fails.");
    var job = new JsonObject { ["id"] = "sj_1", ["tool"] = "edit", ["state"] = "done", ["progress"] = null, ["createdAt"] = "2026-10-31T10:00:00Z", ["finishedAt"] = null, ["outputs"] = new JsonArray(), ["recipe"] = null, ["error"] = null };
    Require(contract.Check("jobEnvelope", new JsonObject { ["job"] = job }).Any(error => error.Contains("state", StringComparison.Ordinal)), "A job in a state the contract does not know fails.");
    var withheld = new JsonObject { ["name"] = "image", ["state"] = "withheld", ["reason"] = "sensitivity_check", ["mediaType"] = "image/png", ["url"] = "/api/v1/files/f_1" };
    Require(contract.Check("output", withheld).Count > 0, "A withheld output with an address fails.");
    Require(contract.CheckError(new JsonObject { ["error"] = new JsonObject { ["code"] = "Bad Code", ["message"] = "x" } }).Count > 0, "An error whose code is not snake case fails.");
  }

  private static readonly StudioJobs.Options Patient = Quick with { Absent = TimeSpan.FromSeconds(5), HeldFor = TimeSpan.FromHours(24) };

  // ---------- keep ----------
  private static async Task KeepIsTwoWordsAndTheFullSizeResultIsSeenFirstAsync()
  {
    await using var rig = new Rig();
    var preview = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.6 }"""), StudioTools.PreviewQuality), default)).Id, StudioJobState.Ready);
    var previewFile = rig.Jobs.HeldResultFile(preview)!;
    var final = await rig.UntilAsync((await rig.Jobs.KeepAsync(preview.Id, default)).Id, StudioJobState.Ready);
    var finalFile = rig.Jobs.HeldResultFile(final)!;
    Require(final.ToJson()["previewOf"]!.GetValue<string>() == preview.Id && final.ToJson()["resultUrl"] is not null, "The full quality result names its preview and has its own picture.");
    await rig.Jobs.DiscardAsync(final.Id);
    Require(rig.Jobs.Get(final.Id)!.State == StudioJobState.Discarded && rig.Jobs.Get(preview.Id)!.State == StudioJobState.Discarded, "Discard on the pair lets the result and its preview go.");
    Require(!File.Exists(previewFile) && !File.Exists(finalFile) && rig.Store.ListOf(rig.Photo.Id).Count == 0, "Nothing of either is kept.");

    // An expand's preview is made again at full size, with the same margins.
    var expand = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Expand, Params("""{ "margins": { "right": 16 } }"""), StudioTools.PreviewQuality), default)).Id, StudioJobState.Ready);
    var expanded = await rig.UntilAsync((await rig.Jobs.KeepAsync(expand.Id, default)).Id, StudioJobState.Ready);
    Require(rig.Studio.Submits.Last()["params"]!["margins"]!["right"]!.GetValue<int>() == 16 && (string?)rig.Studio.Submits.Last()["quality"] == "final", "The margins are sent as they were for the preview.");
    Require(rig.Store.ListOf(rig.Photo.Id).Count == 0, "And nothing is a version before the second word.");
    await rig.UntilAsync((await rig.Jobs.KeepAsync(expanded.Id, default)).Id, StudioJobState.Kept);
    Require(rig.Store.ListOf(rig.Photo.Id).Count == 1, "The second word keeps it.");
  }

  private static async Task AFullQualityRunThatFailsKeepsThePreviewAsync()
  {
    await using var rig = new Rig();
    var preview = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.7 }"""), StudioTools.PreviewQuality), default)).Id, StudioJobState.Ready);
    var file = rig.Jobs.HeldResultFile(preview)!;
    rig.Studio.FailFinals = true;
    var failed = await rig.UntilAsync((await rig.Jobs.KeepAsync(preview.Id, default)).Id, StudioJobState.Failed);
    Require(failed.Message == "The full quality run stopped.", "The full quality run that failed says so: " + failed.Message);
    Require(rig.Jobs.Get(preview.Id)!.State == StudioJobState.Ready && File.Exists(file) && rig.Jobs.ListOf(rig.Photo.Id).Any(job => job.Id == preview.Id), "The preview is still there, to keep again or let go.");
    rig.Studio.FailFinals = false;
    var again = await rig.UntilAsync((await rig.Jobs.KeepAsync(preview.Id, default)).Id, StudioJobState.Ready);
    Require(again.Id != failed.Id, "Keeping it again makes it again.");
    await rig.UntilAsync((await rig.Jobs.KeepAsync(again.Id, default)).Id, StudioJobState.Kept);
    Require(rig.Jobs.Get(preview.Id)!.State == StudioJobState.Discarded && !File.Exists(file), "The preview goes when the result is kept.");
  }

  // ---------- the status and the link ----------
  private static async Task AStatusPhotosCannotReadSaysSoAndIsAskedAgainAsync()
  {
    await using var rig = new Rig();
    rig.Studio.MalformedStatus = true;
    var unreadable = await rig.Status.GetAsync(true, default);
    Require(!unreadable.Connected && unreadable.State == "unavailable" && unreadable.Message == "Minnex Studio gave an answer Photos cannot read." && unreadable.Tools.All(tool => !tool.Ready), "A status that is not the contract's says Photos cannot read it: " + unreadable.State);
    var start = await Throws<StudioUnavailableException>(() => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "x" }"""), StudioTools.FinalQuality), default), "A job on a Studio Photos cannot read");
    Require(start.Code == "unavailable", "No job starts on it.");
    rig.Studio.MalformedStatus = false;
    Require((await rig.Status.GetAsync(true, default)).Connected, "The next question is asked again, and Studio that answers well is connected.");
  }

  private static async Task ARecordOfAnotherProcessOrComputerIsNotUsedAsync()
  {
    using var folder = new TempFolder();
    await using var first = new FakeStudio(folder.Path);
    using var link = new StudioLink(first.Apps, Answering);
    var status = new StudioStatus(link, TimeSpan.Zero);
    Require((await status.GetAsync(true, default)).Connected, "Studio answers.");

    first.WriteRecord(url: "http://studio.example.test:5000");
    var outside = await status.GetAsync(true, default);
    Require(!outside.Connected && outside.State == "outside" && outside.Message == "The Studio record points to another computer and was not used.", "A record that names another computer is refused, and said so: " + outside.State + " " + outside.Message);

    first.WriteRecord();
    await status.GetAsync(true, default);
    var upload = Png(4, 4, 1, 2, 3);
    await link.CallAsync(api => api.UploadAsync(upload, "image/png", default), default);
    Require(first.Uploads == 1, "The client to Studio is kept while its record names it.");
    await using var second = new FakeStudio(folder.Path);
    second.WriteRecord(startedAt: DateTime.UtcNow.AddSeconds(10).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
    await link.CallAsync(api => api.UploadAsync(upload, "image/png", default), default);
    Require(second.Uploads == 1 && first.Uploads == 1, "After the record names another process, no upload goes to the old one.");
  }

  private static async Task AClientLetGoFinishesTheCallsOnItAsync()
  {
    await using var rig = new Rig();
    var upload = await rig.Link.CallAsync(api => api.UploadAsync(Png(8, 8, 9, 9, 9), "image/png", default), default);
    rig.Studio.SubmitDelay = TimeSpan.FromMilliseconds(400);
    var body = new JsonObject
    {
      ["tool"] = "edit",
      ["params"] = new JsonObject { ["prompt"] = "x", ["strength"] = 0.6 },
      ["imageUploadId"] = upload,
      ["quality"] = "final",
      ["source"] = new JsonObject { ["app"] = "photos", ["kind"] = "item", ["id"] = rig.Photo.Id },
      ["idempotencyKey"] = "studiojob_lease",
    };
    var slow = rig.Link.CallAsync(api => api.SubmitAsync(body, default), default);
    await rig.UntilAsync(() => rig.Studio.Count("submit") == 1, "The slow call is on its way");
    rig.Studio.NewToken();
    await rig.Link.CallAsync(api => api.StatusAsync(default), default);
    Require(rig.Studio.RefusedCount > 0, "The other call was refused once, and its client let go.");
    var job = await slow;
    Require(job["id"] is not null, "The call that was on the client it let go still finishes.");
    rig.Studio.SubmitDelay = TimeSpan.Zero;
  }

  // ---------- the result ----------
  private static async Task AResultCutOffOrDamagedIsTakenAgainAndAGoneOneIsSaidAsync()
  {
    await using var rig = new Rig();
    rig.Studio.CutTakes = 1;
    var kept = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "cut" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Kept);
    Require(rig.Studio.Takes == 2 && rig.Store.Find(kept.DerivativeId!)!.Sha256 == rig.Studio.OutputSha, "A result cut off half way is taken again, whole.");
    Require(!Directory.EnumerateFiles(rig.Store.Folder, "*.staged", SearchOption.AllDirectories).Any(), "No staged file is left.");

    rig.Studio.Damaged = true;
    var takes = rig.Studio.Takes;
    var damaged = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "damaged" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Failed);
    Require(rig.Studio.Takes - takes == 3 && damaged.Message == "The result arrived damaged. Try again.", "A result that arrives damaged is taken three times, then said: " + damaged.Message);
    rig.Studio.Damaged = false;

    rig.Studio.ResultsExpire = true;
    var gone = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "gone" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Failed);
    Require(gone.Message!.StartsWith("Minnex Studio no longer holds this result", StringComparison.Ordinal), "A result Studio no longer holds is said as such, not as a moment's trouble: " + gone.Message);
    Require(!Directory.EnumerateFiles(rig.Store.Folder, "*.staged", SearchOption.AllDirectories).Any() && rig.Store.ListOf(rig.Photo.Id).Count == 1, "Nothing of them is kept.");
  }

  // ---------- Studio away or busy ----------
  private static async Task AJobWaitsForStudioThatIsNotUpYetAsync()
  {
    var clock = new ManualTimeProvider();
    await using var rig = new Rig(options: Patient with { Clock = clock });
    await rig.Jobs.DisposeAsync();
    // The engine starts again before Studio does: the record names no Studio that answers.
    rig.Studio.WriteRecord(url: "http://127.0.0.1:1");
    rig.JobStore.Insert(new StudioJobRow("studiojob_waits", rig.Photo.Id, StudioTools.Edit, new JsonObject { ["prompt"] = "later", ["strength"] = 0.6 }, StudioTools.FinalQuality, null, null, StudioJobState.Queued, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, string.Empty, string.Empty));
    await using var jobs = rig.NewJobs();
    jobs.Resume();
    await rig.UntilAsync(() => rig.JobStore.Get("studiojob_waits")!.Step == StudioTools.WaitingForStudio, "The job says it waits for Studio");
    await TestWait.UntilAsync(() => clock.WaitingTimers > 0, "The waiting job schedules its retry delay.");
    clock.Advance(Patient.Absent - TimeSpan.FromMilliseconds(100));
    await TestWait.UntilAsync(() => clock.WaitingTimers > 0, "The job stays waiting just under the absence bound.");
    Require(rig.JobStore.Get("studiojob_waits")!.State == StudioJobState.Queued, "A job that waits for Studio is not failed before the absence limit.");
    Require((string?)rig.JobStore.Get("studiojob_waits")!.ToJson()["step"] == "Waiting for Minnex Studio to answer", "The app reads why it waits.");
    rig.Studio.WriteRecord();
    await TestWait.UntilAsync(() =>
    {
      if (rig.JobStore.Get("studiojob_waits")!.State == StudioJobState.Kept)
      {
        return true;
      }

      if (clock.WaitingTimers > 0)
      {
        clock.Advance(Patient.MostWait);
      }

      return false;
    }, "Once Studio answers, advancing the clock completes the job.");
  }

  private static async Task AStudioThatIsBusyOrFailsForAMomentIsAskedAgainAsync()
  {
    await using var rig = new Rig(options: Patient);
    rig.Studio.BusyGets = 2;
    rig.Studio.RetryAfterSeconds = 1;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "busy" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Kept);
    Require(rig.Studio.BusyAnswers == 2 && clock.Elapsed >= TimeSpan.FromSeconds(1.8), $"Studio that is busy is asked again as late as it asks ({clock.Elapsed.TotalSeconds:0.0} s).");

    rig.Studio.FailingGets = 3;
    await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "flaky" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Kept);
    Require(rig.Studio.FailingGets == 0, "Studio that fails for a moment while it runs the job does not fail the job.");

    await using var broken = new Rig();
    broken.Studio.AlwaysFailGets = true;
    var job = await broken.Jobs.StartAsync(new StudioStart(broken.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "never" }"""), StudioTools.FinalQuality), default);
    var lost = await broken.UntilAsync(job.Id, StudioJobState.Lost);
    Require(lost.Message!.Contains("asked it to stop", StringComparison.Ordinal) && broken.Studio.Cancels.Single() == lost.StudioJobId, "Studio that keeps failing is given up after a while, and asked to stop the job: " + lost.Message);
  }

  // ---------- the files ----------
  private static async Task AStudioVersionAnUndoBringsBackAfterADayHasItsFileAsync()
  {
    var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
    await using var rig = new Rig(clock: () => now);
    var version = (await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "keep me" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Kept)).DerivativeId!;
    var path = PictureOf(rig.Store, rig.Store.Find(version)!);
    var removed = rig.Intent.Execute(IntentTestLibrary.Request("derivatives.delete", null, new[] { version }));
    now = now.AddHours(30);
    rig.Store.Sweep();
    Require(File.Exists(path), "The file of a Studio version that was removed stays past the day an edit's file stays: it cannot be made again.");
    rig.Intent.Execute(IntentTestLibrary.Request("undo", new { changeSetId = removed.ChangeSetId }, null));
    var back = rig.Store.Find(version);
    Require(back is not null && rig.Store.PictureFileAsync(back, default).GetAwaiter().GetResult() is { } again && File.Exists(again), "An undo a day later gives the version back with its picture.");
  }

  private static async Task ASaveThatFailsKeepsTheResultToTryAgainAsync()
  {
    await using var rig = new Rig();
    Execute(rig.Database.Path, "CREATE TRIGGER studio_save_fails BEFORE INSERT ON photo_derivatives BEGIN SELECT RAISE(ABORT, 'the disk said no'); END;");
    Execute(rig.Database.Path, "CREATE TRIGGER studio_save_fails_too BEFORE UPDATE ON photo_derivatives BEGIN SELECT RAISE(ABORT, 'the disk said no'); END;");
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "save me" }"""), StudioTools.FinalQuality), default);
    var unsaved = await rig.UntilAsync(job.Id, StudioJobState.Unsaved);
    Require(unsaved.Message == $"Photos could not save the result (reference {job.Id}). The result is still here: try saving again.", "A save that fails says so, with the reference of the log: " + unsaved.Message);
    Require(!unsaved.Message!.Contains("folder", StringComparison.Ordinal), "It does not blame the folder for what the library did.");
    var held = rig.Jobs.HeldResultFile(unsaved);
    Require(held is not null && File.Exists(held) && unsaved.ToJson()["resultUrl"] is not null, "The result is still held, and can be seen.");
    using (var connection = new SqliteConnection($"Data Source={rig.Database.Path}"))
    {
      connection.Open();
      Require(StudioJobStore.HeldFiles(connection).Contains(unsaved.ResultFile!), "The sweep leaves it.");
    }

    Execute(rig.Database.Path, "DROP TRIGGER studio_save_fails; DROP TRIGGER studio_save_fails_too;");
    var saved = await rig.UntilAsync((await rig.Jobs.KeepAsync(job.Id, default)).Id, StudioJobState.Kept);
    Require(rig.Store.Find(saved.DerivativeId!) is not null, "Try saving again keeps it as a version.");
  }

  // ---------- what leaves Photos ----------
  private static async Task OnlyThePicturesPixelsAndProfileLeavePhotosAsync()
  {
    await using var rig = new Rig(photo: TaggedJpeg(40, 30), name: "studio.jpg");
    using (var original = Image.NewFromFile(rig.Photo.Path))
    {
      Require(original.Contains("xmp-data"), "The photo carries a place in its XMP.");
    }

    var kept = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "plain" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Kept);
    var sent = rig.Studio.UploadOf((string)rig.Studio.Submits.Last()["imageUploadId"]!);
    using (var picture = Image.NewFromBuffer(sent.Data))
    {
      Require(sent.MediaType == "image/jpeg" && picture.Width == 40 && picture.Height == 30, "A JPEG is sent as a JPEG of its full size.");
      Require(!picture.Contains("xmp-data") && !picture.Contains("exif-data") && !picture.Contains("iptc-data"), "No XMP, EXIF or IPTC leaves Photos: " + string.Join(", ", picture.GetFields()));
    }

    var source = rig.Store.Find(kept.DerivativeId!)!.Recipe["source"]!;
    Require((string?)source["app"] == "studio" && (string?)source["kind"] == "job" && source["revisionId"] is not null && source["quarterTurns"]!.GetValue<int>() == 0, "The recipe's source names Studio's job and the frame of the picture it was given: " + source.ToJsonString());

    var edited = rig.Intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe = new { ops = new object[] { new { op = "exposure", ev = 0.5 } } } }, new[] { rig.Photo.Id }));
    var editedId = edited.Created["derivativeId"]!.GetValue<string>();
    using (var version = Image.NewFromFile(PictureOf(rig.Store, rig.Store.Find(editedId)!)))
    {
      Require(version.Contains("xmp-data"), "A version Photos made keeps the photo's metadata, as an edit does.");
    }

    await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Relight, Params("""{ "prompt": "dusk" }"""), StudioTools.FinalQuality, From: editedId), default)).Id, StudioJobState.Kept);
    using (var fromVersion = Image.NewFromBuffer(rig.Studio.UploadOf((string)rig.Studio.Submits.Last()["imageUploadId"]!).Data))
    {
      Require(!fromVersion.Contains("xmp-data") && !fromVersion.Contains("exif-data"), "Nor from a version the user starts from.");
    }
  }

  private static async Task APhotoThatIsNotShownAsItIsIsNotSentAndAGeneratedVersionIsNotEditedAsync()
  {
    await using var rig = new Rig();
    var version = (await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "made" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Kept)).DerivativeId!;
    var uploads = rig.Studio.Uploads;
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton(rig.Store);
    await using var app = builder.Build();
    app.MapStudioEndpoints(rig.Status, rig.Jobs);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    foreach (var state in new[] { "blurred", "needs_review" })
    {
      Execute(rig.Database.Path, $"UPDATE item_sensitivity SET state = '{state}', out_of_sight = 0 WHERE minnex_item_id = 'media_studio';");
      Require(rig.Store.IsShown(rig.Photo.Id) && !rig.Store.IsClear(rig.Photo.Id), $"A photo that is {state} is shown, but not as it is.");
      var refused = await Throws<DerivativeException>(() => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "again" }"""), StudioTools.FinalQuality), default), $"A photo that is {state}");
      Require(refused.Code == DerivativeStore.NotSent && refused.Message == DerivativeStore.NotSentMessage, $"A photo that is {state} is not sent to Studio, whatever the app shows.");
      using var answer = await client.PostAsync($"/api/app/photos/{rig.Photo.Id}/studio", new StringContent("""{ "tool": "edit", "params": { "prompt": "again" }, "quality": "final" }""", Encoding.UTF8, "application/json"));
      Require(answer.StatusCode == HttpStatusCode.UnprocessableEntity && (await answer.Content.ReadAsStringAsync()).Contains(DerivativeStore.NotSent, StringComparison.Ordinal), $"The route refuses it too, when the photo is {state}.");
    }

    Require(rig.Studio.Uploads == uploads, "Nothing was sent.");
    Execute(rig.Database.Path, "UPDATE item_sensitivity SET state = 'not_sensitive', out_of_sight = 0 WHERE minnex_item_id = 'media_studio';");
    await app.StopAsync();

    var again = Throws<IntentValidationException>(() => rig.Intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } }, from = version }, new[] { rig.Photo.Id })), "An edit of a Studio version");
    Require(again.Message == DerivativeStore.GeneratedNotEdited && again.Field.EndsWith("from", StringComparison.Ordinal), "A version Studio made is not edited again: " + again.Field);
    var replaced = Throws<IntentValidationException>(() => rig.Intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } }, replaces = version }, new[] { rig.Photo.Id })), "An edit that replaces a Studio version");
    Require(replaced.Message == DerivativeStore.GeneratedNotEdited && rig.Store.Find(version) is not null, "Nor replaced by an edit: it stays.");
  }

  // ---------- races ----------
  private static async Task ARequestMadeTwiceAtOnceIsOneJobAndTheLimitHoldsAsync()
  {
    await using var rig = new Rig();
    rig.Studio.Hold = true;
    var twice = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "twice" }"""), StudioTools.FinalQuality), default)));
    Require(twice[0].Id == twice[1].Id && Count(rig.Database, "studio_jobs") == 1, "A double click is one job.");
    var many = await Task.WhenAll(Enumerable.Range(0, 6).Select(async index =>
    {
      try
      {
        return await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params($$"""{ "prompt": "many {{index}}" }"""), StudioTools.FinalQuality), default);
      }
      catch (StudioUnavailableException ex) when (ex.Code == "busy")
      {
        return null;
      }
    }));
    Require(Count(rig.Database, "studio_jobs") == 4 && many.Count(job => job is not null) == 3, "Requests made at once never pass the limit: " + Count(rig.Database, "studio_jobs"));

    // The same settings from two previews are two jobs: the preview a job keeps is part of the request.
    await using var two = new Rig();
    var first = await two.UntilAsync((await two.Jobs.StartAsync(new StudioStart(two.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.5 }"""), StudioTools.PreviewQuality), default)).Id, StudioJobState.Ready);
    var second = await two.UntilAsync((await two.Jobs.StartAsync(new StudioStart(two.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.5 }"""), StudioTools.PreviewQuality), default)).Id, StudioJobState.Ready);
    two.Studio.Hold = true;
    var keepFirst = await two.Jobs.KeepAsync(first.Id, default);
    var keepSecond = await two.Jobs.KeepAsync(second.Id, default);
    Require(keepFirst.Id != keepSecond.Id && keepFirst.PreviewOf == first.Id && keepSecond.PreviewOf == second.Id, "Keeping two previews of the same settings makes two jobs.");
    two.Studio.Hold = false;
  }

  private static async Task ACancelWhileTheJobIsSentReachesStudioAsync()
  {
    await using var rig = new Rig();
    rig.Studio.SubmitDelay = TimeSpan.FromMilliseconds(400);
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "never mind" }"""), StudioTools.FinalQuality), default);
    await rig.UntilAsync(() => rig.Studio.Count("submit") == 1, "The job is being sent");
    var cancelled = await rig.Jobs.CancelAsync(job.Id, default);
    Require(cancelled!.State == StudioJobState.Cancelled, "The cancel ends the job at once.");
    await rig.UntilAsync(() => rig.Studio.Cancels.Count == 1, "Studio is told once its job is known");
    Require(rig.Studio.Cancels.Single() == rig.Studio.LastJobId && rig.JobStore.Get(job.Id)!.State == StudioJobState.Cancelled, "The job Studio made from the send is cancelled there too.");
    rig.Studio.SubmitDelay = TimeSpan.Zero;
  }

  // ---------- limits and words ----------
  private static async Task AnExpandThatWouldBeTooLargeIsRefusedAsync()
  {
    await using var rig = new Rig();
    var wide = await Throws<IntentValidationException>(() => rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Expand, Params("""{ "margins": { "right": 8160 } }"""), StudioTools.FinalQuality), default), "An expand past 8192 pixels");
    Require(wide.Field == "params.margins" && wide.Message.Contains("8200 by 30", StringComparison.Ordinal), "An expand that would pass Studio's limit is refused before anything is sent: " + wide.Message);
    Require(rig.Studio.Uploads == 0, "Nothing was sent.");
    rig.Studio.RefuseMargins = true;
    var refused = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Expand, Params("""{ "margins": { "right": 16 } }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Failed);
    Require(refused.Message == "The margins make a picture larger than 8192 pixels on a side.", "Studio's own refusal of the margins is said in its words: " + refused.Message);
    rig.Studio.RefuseMargins = false;

    rig.Studio.LoseUploads = 1;
    await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "again" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Kept);
    rig.Studio.RefuseUploadsAsTooLarge = true;
    var large = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "large" }"""), StudioTools.FinalQuality), default)).Id, StudioJobState.Failed);
    Require(large.Message == "The upload is larger than Studio takes.", "An upload Studio refuses as too large says so: " + large.Message);
  }

  private static void ThePathsOfAComputerNeverReachTheWords()
  {
    foreach (var text in new[] { "Cannot open /opt/comfy/models/x.safetensors", "Missing ~/comfy/models", @"Cannot read \\server\share\x.png", @"D:\models\a.bin is gone", "No file at /models/relight/" })
    {
      Require(StudioTools.PlainText(text) is null, "A sentence with a path is not passed on: " + text);
    }

    Require(StudioTools.PlainText("A ratio of 1/2 is too thin.") is not null && StudioTools.PlainText("Generating") == "Generating", "A plain sentence is.");
    Require(StudioTools.PlainNames(new[] { "Relight model", "/opt/models/light.safetensors", "~/x", "Light LoRA (v2)" }).SequenceEqual(new[] { "Relight model", "Light LoRA (v2)" }), "Only plain names of models are shown.");
    var sentence = "Enable and review the Qwen Image 2.1 model for the current mode; Restore uses it to find damage.";
    var sentences = StudioTools.PeopleSentences(new[] { sentence, "Relight model", "Cannot open /opt/comfy/models/x.safetensors", "ok" });
    Require(sentences.Count == 1 && sentences[0] == sentence, "Studio's own sentence for a person is kept; a name, a path and a scrap are not.");
  }

  private static async Task AnErrorInPhotosIsSaidAsPhotosOwnAsync()
  {
    await using var rig = new Rig();
    Execute(rig.Database.Path, "CREATE TRIGGER studio_job_breaks BEFORE UPDATE OF studio_job_id ON studio_jobs WHEN NEW.studio_job_id IS NOT NULL BEGIN SELECT RAISE(ABORT, 'broken'); END;");
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "photos fails" }"""), StudioTools.FinalQuality), default);
    var failed = await rig.UntilAsync(job.Id, StudioJobState.Failed);
    Require(failed.Message == $"Photos could not finish this. The engine log says why (reference {job.Id}).", "What went wrong in Photos is said as Photos' own, with a reference: " + failed.Message);
  }

  // ---------- privacy ----------
  private static async Task AResultOfAPhotoHiddenMeanwhileIsNotKeptAsync()
  {
    await using var rig = new Rig();
    rig.Studio.Hold = true;
    var job = await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.Edit, Params("""{ "prompt": "hidden later" }"""), StudioTools.FinalQuality), default);
    await rig.UntilAsync(job.Id, StudioJobState.Running);
    Execute(rig.Database.Path, "UPDATE item_sensitivity SET state = 'blurred', out_of_sight = 1 WHERE minnex_item_id = 'media_studio';");
    rig.Studio.Hold = false;
    var failed = await rig.UntilAsync(job.Id, StudioJobState.Failed);
    Require(failed.Message == "This photo was hidden while Minnex Studio worked on it. Nothing was kept." && failed.ResultFile is null && rig.Studio.Takes == 0, "A result of a photo hidden while Studio worked is not taken.");
    Execute(rig.Database.Path, "UPDATE item_sensitivity SET state = 'not_sensitive', out_of_sight = 0 WHERE minnex_item_id = 'media_studio';");

    var preview = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.4 }"""), StudioTools.PreviewQuality), default)).Id, StudioJobState.Ready);
    var file = rig.Jobs.HeldResultFile(preview)!;
    Execute(rig.Database.Path, "UPDATE item_sensitivity SET state = 'blurred', out_of_sight = 0 WHERE minnex_item_id = 'media_studio';");
    rig.Jobs.ExpireHeld();
    Require(rig.Jobs.Get(preview.Id)!.State == StudioJobState.Discarded && !File.Exists(file), "A preview of a photo that is blurred since goes with its file.");
    Execute(rig.Database.Path, "UPDATE item_sensitivity SET state = 'not_sensitive', out_of_sight = 0 WHERE minnex_item_id = 'media_studio';");
  }

  private static async Task TheJobsOfAPhotoThatIsGoneGoWithItAsync()
  {
    // The sweep reads the age of the files on disk: the clock starts at the time they are written.
    var now = DateTimeOffset.UtcNow;
    await using var rig = new Rig(clock: () => now);
    var preview = await rig.UntilAsync((await rig.Jobs.StartAsync(new StudioStart(rig.Photo.Id, StudioTools.FaceRestore, Params("""{ "fidelity": 0.4 }"""), StudioTools.PreviewQuality), default)).Id, StudioJobState.Ready);
    var file = rig.Jobs.HeldResultFile(preview)!;
    // The row of a photo that left the library with an undone import, as a library from before kept it.
    Execute(rig.Database.Path, "UPDATE studio_jobs SET minnex_item_id = 'media_gone' WHERE id = $id;", ("$id", preview.Id));
    var cleaned = GoneMinnexItemRows.Clean(rig.Database.Path, new EngineDerivationRequests(rig.Database.Path));
    Require(cleaned.MinnexItems >= 1 && rig.JobStore.Get(preview.Id) is null, "The jobs of a photo that is gone go with it.");
    now = now.AddHours(1);
    rig.Store.Sweep();
    Require(!File.Exists(file), "And the result one held is swept, as no row names it.");
  }

  /// <summary>A JPEG whose XMP holds a place, as a phone's photo does.</summary>
  private static byte[] TaggedJpeg(int width, int height)
  {
    using var image = (Image.Black(width, height, bands: 3) + new double[] { 200, 120, 40 }).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
    var xmp = Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" exif:GPSLatitude=\"59,54.5N\" exif:GPSLongitude=\"10,45.2E\"/></rdf:RDF></x:xmpmeta>");
    using var tagged = image.Mutate(mutable => mutable.Set(GValue.BlobType, "xmp-data", xmp));
    return tagged.JpegsaveBuffer(q: 90, keep: Enums.ForeignKeep.All);
  }
}
