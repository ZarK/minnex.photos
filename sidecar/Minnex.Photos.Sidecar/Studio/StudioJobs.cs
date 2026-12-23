using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.User.Client;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Studio;

/// <summary>What the app asks Minnex Studio to do with a photo.</summary>
/// <param name="From">The version whose picture is the base; null for the photo itself.</param>
/// <param name="PreviewOf">The preview this job makes again at full quality: set by <see cref="StudioJobs.KeepAsync"/> only.</param>
/// <param name="Seed">The seed of that preview, so that the full quality result is made the same way.</param>
internal sealed record StudioStart(string MinnexItemId, string Tool, JsonElement? Params, string Quality, string? From = null, string? PreviewOf = null, long? Seed = null);

/// <summary>A job that cannot start now: Studio is out of reach, a tool is not ready, or Studio has all it takes.</summary>
internal sealed class StudioUnavailableException(int status, string code, string message, string? hint) : Exception(message)
{
  public int Status { get; } = status;

  public string Code { get; } = code;

  public string? Hint { get; } = hint;
}

/// <summary>
/// The jobs Photos runs on Minnex Studio, in the background of the engine: a job is a row of the library
/// (<see cref="StudioJobStore"/>) and a task that sends the picture, follows the job on Studio, takes the result and
/// keeps it, so a closed page loses nothing. Studio that does not answer for a while (it starts, it restarts, it is busy)
/// is waited for, up to <see cref="Options.Absent"/>; after a restart of the engine the unfinished jobs are followed
/// again. A result that is made at once becomes a version of the photo (kind studio, generated and not checked). A
/// preview waits in a file for the user's word; Keep makes it again at full quality, and that result waits for a second
/// word, beside the preview, because a picture made again at full size can differ from its preview: only "Keep this
/// version" makes it a version. A result that could not be saved stays held, for the user to try saving again.
/// </summary>
internal sealed class StudioJobs : IAsyncDisposable
{
  /// <summary>Times and limits; tests shorten them.</summary>
  internal sealed record Options
  {
    /// <summary>How often a job is asked for; the contract allows two asks a second.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The first wait before a call is made again after Studio did not answer; it doubles up to <see cref="MostWait"/>.</summary>
    public TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between two tries.</summary>
    public TimeSpan MostWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How many times a picture is sent again after Studio said it lost the upload.</summary>
    public int SendAttempts { get; init; } = 3;

    /// <summary>How many times a result is taken again after it arrived damaged or not at all.</summary>
    public int TakeAttempts { get; init; } = 3;

    /// <summary>How many times a result is saved again while the library is busy.</summary>
    public int SaveAttempts { get; init; } = 3;

    /// <summary>How long Studio may stay out of reach (or keep failing for a moment) before a job that waits or runs is given up.</summary>
    public TimeSpan Absent { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>How many jobs may be unfinished at once.</summary>
    public int Most { get; init; } = 4;

    /// <summary>How many results are taken from Studio at once.</summary>
    public int Takes { get; init; } = 2;

    /// <summary>How long a result waits for the user's word.</summary>
    public TimeSpan HeldFor { get; init; } = DerivativeStore.Grace;

    /// <summary>How long the record of an ended job stays.</summary>
    public TimeSpan Remembered { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Clock used for absence checks and retry/poll delays.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
  }

  /// <summary>How long an ended job still shows beside its photo.</summary>
  public static readonly TimeSpan Recent = TimeSpan.FromHours(24);

  private readonly StudioJobStore store;
  private readonly StudioLink link;
  private readonly StudioStatus status;
  private readonly DerivativeStore derivatives;
  private readonly IntentService intent;
  private readonly Options options;
  private readonly CancellationTokenSource stopping = new();
  /// <summary>One request at a time is checked against the jobs there are and made a job, so a request made twice at once is one job and the limit holds.</summary>
  private readonly SemaphoreSlim starting = new(1, 1);
  private readonly SemaphoreSlim takes;
  private int disposed;
  private readonly ConcurrentDictionary<string, (CancellationTokenSource Cancel, Task Task)> running = new(StringComparer.Ordinal);

  public StudioJobs(StudioJobStore store, StudioLink link, StudioStatus status, DerivativeStore derivatives, IntentService intent, Options? options = null)
  {
    this.store = store;
    this.link = link;
    this.status = status;
    this.derivatives = derivatives;
    this.intent = intent;
    this.options = options ?? new Options();
    takes = new SemaphoreSlim(Math.Max(1, this.options.Takes));
  }

  // ---------- asking ----------
  /// <summary>
  /// Starts a job, or answers the one that is on its way for the same request. The request is checked here, at once: the
  /// tool and its settings, that the photo is shown as it is and can be edited and fits (an expand too, with its margins),
  /// that Studio is connected and the tool ready, and that Restore photo is a preview or the keeping of one. The picture
  /// is made ready and sent in the background.
  /// </summary>
  /// <exception cref="IntentValidationException">The tool, quality or settings are wrong.</exception>
  /// <exception cref="DerivativeException">The photo is not shown, or not as it is, cannot be edited, or does not fit.</exception>
  /// <exception cref="StudioUnavailableException">Studio is out of reach, the tool is not ready, or Studio is busy.</exception>
  public async Task<StudioJobRow> StartAsync(StudioStart start, CancellationToken cancellationToken)
  {
    if (!StudioTools.IsTool(start.Tool))
    {
      throw new IntentValidationException("tool", $"'{start.Tool}' is not a Studio tool.");
    }

    if (start.Quality is not (StudioTools.PreviewQuality or StudioTools.FinalQuality))
    {
      throw new IntentValidationException("quality", "quality is preview or final.");
    }

    var parameters = StudioTools.ParseParams(start.Tool, start.Params);
    if (StudioTools.RequiresPreview(start.Tool) && start.Quality == StudioTools.FinalQuality && start.PreviewOf is null)
    {
      throw new IntentValidationException("quality", "Restore photo shows a preview first. Make a preview, then keep it.");
    }

    var size = derivatives.StudioInputSize(start.MinnexItemId, start.From);
    if (size.Width > StudioTools.MostEdge || size.Height > StudioTools.MostEdge)
    {
      throw new DerivativeException("too_large", $"This picture is {size.Width} by {size.Height} pixels. Minnex Studio takes up to {StudioTools.MostEdge} pixels on a side.");
    }

    StudioTools.CheckExpandFits(start.Tool, parameters, size.Width, size.Height);
    var state = await status.GetAsync(false, cancellationToken).ConfigureAwait(false);
    if (!state.Connected)
    {
      throw new StudioUnavailableException(503, state.State, state.Message ?? "Minnex Studio is not available.", state.Hint);
    }

    if (state.Tool(start.Tool) is not { Ready: true })
    {
      var tool = state.Tool(start.Tool);
      throw new StudioUnavailableException(503, tool?.Reason ?? "not_ready", tool?.Message ?? "This tool is not ready.", tool?.Hint);
    }

    await starting.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (start.PreviewOf is not null)
      {
        var preview = store.Get(start.PreviewOf);
        if (preview is not { State: StudioJobState.Ready, Quality: StudioTools.PreviewQuality } || preview.MinnexItemId != size.ItemId || preview.Tool != start.Tool || preview.Params.ToJsonString() != parameters.ToJsonString() || preview.From != start.From)
        {
          throw new IntentValidationException("job", "That preview is no longer there. Make a new one.");
        }

        if (store.FinalOf(preview.Id) is { } final)
        {
          return final;
        }
      }

      if (store.FindRepeat(size.ItemId, start.Tool, parameters, start.Quality, start.From, start.Seed, start.PreviewOf) is { } repeat)
      {
        return repeat;
      }

      if (store.CountUnfinished() >= options.Most)
      {
        throw new StudioUnavailableException(409, "busy", $"Photos is waiting for Minnex Studio on {options.Most} pictures already.", "Wait for one to finish, or cancel one.");
      }

      var id = $"studiojob_{Guid.CreateVersion7():N}";
      store.Insert(new StudioJobRow(id, size.ItemId, start.Tool, parameters, start.Quality, start.From, start.PreviewOf, StudioJobState.Queued, null, start.Seed, null, null, null, null, null, null, null, null, null, null, null, null, null, string.Empty, string.Empty));
      Launch(id);
      return store.Get(id)!;
    }
    finally
    {
      starting.Release();
    }
  }

  /// <summary>
  /// The user's word on a result that waits. On a preview: the same settings and seed run again at full quality (the
  /// preview stays until that result is kept or let go). On the full quality result of a preview, or on a result that
  /// could not be saved: it is saved as a version.
  /// </summary>
  /// <exception cref="IntentValidationException">There is nothing that waits for a word, or the photo is no longer shown as it is.</exception>
  public async Task<StudioJobRow> KeepAsync(string id, CancellationToken cancellationToken)
  {
    var row = store.Get(id);
    if (row is null || !row.HoldsResult || !derivatives.IsClear(row.MinnexItemId))
    {
      throw new IntentValidationException("job", "There is nothing to keep.");
    }

    if (row.State == StudioJobState.Ready && row.Quality == StudioTools.PreviewQuality)
    {
      return await StartAsync(new StudioStart(row.MinnexItemId, row.Tool, JsonSerializer.SerializeToElement(row.Params), StudioTools.FinalQuality, row.From, row.Id, row.Seed), cancellationToken).ConfigureAwait(false);
    }

    if (store.ToSaving(id))
    {
      Launch(id);
    }

    return store.Get(id)!;
  }

  /// <summary>
  /// Lets a result that waits go, or a job that ended without a result: its file is removed and nothing is kept. Letting
  /// the full quality result of a preview go lets its preview go too: the user said no to both.
  /// </summary>
  public Task<StudioJobRow?> DiscardAsync(string id)
  {
    Discard(id);
    return Task.FromResult(store.Get(id));
  }

  private void Discard(string id)
  {
    var letGo = new[] { StudioJobState.Ready, StudioJobState.Unsaved, StudioJobState.Failed, StudioJobState.Withheld, StudioJobState.Cancelled, StudioJobState.Lost };
    if (store.Get(id) is { } row && letGo.Contains(row.State) && store.End(id, letGo, StudioJobState.Discarded, null))
    {
      if (row.ResultFile is not null)
      {
        derivatives.DiscardHeld(row.ResultFile);
      }

      if (row.State == StudioJobState.Ready && row.PreviewOf is { } preview)
      {
        Discard(preview);
      }
    }
  }

  /// <summary>
  /// Cancels a job that has not ended: nothing is kept, and Studio is told as soon as its job is known (a cancel while
  /// the job is being sent reaches Studio once its answer arrives). A job that ended stays as it is.
  /// </summary>
  public async Task<StudioJobRow?> CancelAsync(string id, CancellationToken cancellationToken)
  {
    if (store.Get(id) is not { } row)
    {
      return null;
    }

    if (row.State is StudioJobState.Queued or StudioJobState.Running && store.End(id, new[] { StudioJobState.Queued, StudioJobState.Running }, StudioJobState.Cancelled, null))
    {
      if (running.TryGetValue(id, out var entry))
      {
        entry.Cancel.Cancel();
      }

      // Read again: the answer of the send may have named Studio's job since the row was read.
      if (store.Get(id)?.StudioJobId is { } studioJob)
      {
        await TellStudioToCancelAsync(studioJob, cancellationToken).ConfigureAwait(false);
      }
    }

    return store.Get(id);
  }

  public StudioJobRow? Get(string id) => store.Get(id);

  public IReadOnlyList<StudioJobRow> ListOf(string minnexItemId) => store.ListOf(minnexItemId, Recent);

  /// <summary>The file of a result that waits for a word, when its photo is shown; null otherwise.</summary>
  public string? HeldResultFile(StudioJobRow row) =>
      row.HoldsResult && derivatives.IsShown(row.MinnexItemId) ? derivatives.HeldFile(row.ResultFile!) : null;

  // ---------- running ----------
  /// <summary>Follows the jobs that were not over when the engine stopped.</summary>
  public void Resume()
  {
    foreach (var row in store.Unfinished())
    {
      Launch(row.Id);
    }

    ExpireHeld();
  }

  /// <summary>
  /// Lets go of results that waited too long and of the records of jobs that ended long ago, and of every held result
  /// whose photo is no longer shown as it is: a photo that was hidden, blurred or left out keeps nothing Studio made of it
  /// that is not a version.
  /// </summary>
  public void ExpireHeld()
  {
    foreach (var row in store.HeldForVeiledPhotos())
    {
      if (store.End(row.Id, new[] { StudioJobState.Ready, StudioJobState.Unsaved }, StudioJobState.Discarded, null))
      {
        derivatives.DiscardHeld(row.ResultFile!);
      }
    }

    foreach (var file in store.Expire(options.HeldFor, options.Remembered))
    {
      derivatives.DiscardHeld(file);
    }
  }

  /// <summary>The jobs that are being followed now.</summary>
  public int Active => running.Count;

  /// <summary>Waits until no job is followed; for tests and for a stop.</summary>
  public async Task IdleAsync(TimeSpan limit)
  {
    var end = DateTime.UtcNow + limit;
    while (!running.IsEmpty && DateTime.UtcNow < end)
    {
      await Task.Delay(10).ConfigureAwait(false);
    }
  }

  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) == 1)
    {
      return;
    }

    // The jobs stay as they are in the library; the next start follows them again.
    await stopping.CancelAsync().ConfigureAwait(false);
    await IdleAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    stopping.Dispose();
  }

  private void Launch(string id)
  {
    if (stopping.IsCancellationRequested)
    {
      return;
    }

    var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
    var gate = new TaskCompletionSource();
    var task = Task.Run(async () =>
    {
      using var background = PipelineSqlite.BeginBackgroundScope();
      await gate.Task.ConfigureAwait(false);
      try
      {
        await RunAsync(id, cancel.Token).ConfigureAwait(false);
      }
      finally
      {
        running.TryRemove(id, out _);
        cancel.Dispose();
      }
    });
    if (running.TryAdd(id, (cancel, task)))
    {
      gate.SetResult();
    }
    else
    {
      // Followed already; this launch did not start.
      gate.SetCanceled();
      cancel.Dispose();
    }
  }

  private async Task RunAsync(string id, CancellationToken cancellationToken)
  {
    try
    {
      var row = store.Get(id);
      if (row is null || !StudioJobState.IsUnfinished(row.State))
      {
        return;
      }

      if (row.State == StudioJobState.Saving)
      {
        await SaveAsync(row, cancellationToken).ConfigureAwait(false);
        return;
      }

      if (row.StudioJobId is null)
      {
        var (studioJob, frame) = await SendAsync(row, cancellationToken).ConfigureAwait(false);
        if (!store.Submitted(id, studioJob, frame?.ToJson()))
        {
          // Cancelled (or gone) while it was sent: Studio stops it too.
          await TellStudioToCancelAsync(studioJob, stopping.Token).ConfigureAwait(false);
          return;
        }

        row = store.Get(id)!;
      }

      await FollowAsync(row, cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      // The job was cancelled, or the engine stops: a job that is not over is followed again at the next start.
    }
    catch (JobEnded ended)
    {
      End(id, ended.State, ended.Message);
    }
    catch (Exception ex)
    {
      // Something went wrong in Photos, not in Studio: the log has it under the job's id.
      Console.Error.WriteLine($"Studio job {id} could not be finished by Photos: {ex}");
      End(id, StudioJobState.Failed, StudioTools.PhotosFailure(id));
    }
  }

  /// <summary>A job that ends here, with the state and the words the person sees.</summary>
  private sealed class JobEnded(string state, string message) : Exception(message)
  {
    public string State { get; } = state;
  }

  private void End(string id, string state, string? message)
  {
    var row = store.Get(id);
    if (row is null)
    {
      return;
    }

    if (store.End(id, StudioJobState.Unfinished, state, message) && row.ResultFile is not null)
    {
      derivatives.DiscardHeld(row.ResultFile);
    }
  }

  /// <summary>
  /// Waits before a call is made again, while Studio may still come back: the time Studio asked for, or a wait that
  /// doubles. False when Studio has been away longer than <see cref="Options.Absent"/> since <paramref name="since"/>.
  /// </summary>
  private async Task<bool> WaitAgainAsync(string id, DateTimeOffset since, TimeSpan wait, CancellationToken cancellationToken)
  {
    if (options.Clock.GetUtcNow() - since > options.Absent)
    {
      return false;
    }

    store.Waiting(id, StudioTools.WaitingForStudio);
    await Task.Delay(wait, options.Clock, cancellationToken).ConfigureAwait(false);
    return true;
  }

  private TimeSpan Next(TimeSpan wait) => TimeSpan.FromTicks(Math.Min(options.MostWait.Ticks, wait.Ticks * 2));

  /// <summary>
  /// Makes the picture ready, sends it and the job; answers Studio's id of the job and the frame of the picture sent.
  /// Studio that does not answer, or fails for a moment, is waited for up to <see cref="Options.Absent"/>; the job id is
  /// the key of the send, so a repeat is the same job. The send itself is not stopped by a cancel: Studio may already
  /// have the job, and is told to cancel it once its id is known.
  /// </summary>
  private async Task<(string StudioJob, EditFrame? Frame)> SendAsync(StudioJobRow row, CancellationToken cancellationToken)
  {
    StudioInput input;
    try
    {
      input = await derivatives.StudioInputAsync(row.MinnexItemId, row.From, cancellationToken).ConfigureAwait(false);
    }
    catch (DerivativeException ex)
    {
      throw new JobEnded(StudioJobState.Failed, ex.Message);
    }

    if (input.Bytes.LongLength > StudioTools.MostBytes || input.Width > StudioTools.MostEdge || input.Height > StudioTools.MostEdge)
    {
      throw new JobEnded(StudioJobState.Failed, $"This picture is too large for Minnex Studio ({input.Width} by {input.Height} pixels, up to {StudioTools.MostEdge} on a side and {StudioTools.MostBytes / (1024 * 1024)} MB).");
    }

    try
    {
      StudioTools.CheckExpandFits(row.Tool, row.Params, input.Width, input.Height);
    }
    catch (IntentValidationException ex)
    {
      throw new JobEnded(StudioJobState.Failed, ex.Message);
    }

    string? upload = null;
    var uploads = 0;
    DateTimeOffset? troubleSince = null;
    var wait = options.Retry;
    while (true)
    {
      try
      {
        if (upload is null)
        {
          upload = await link.CallAsync(api => api.UploadAsync(input.Bytes, input.MediaType, cancellationToken), cancellationToken).ConfigureAwait(false);
          uploads++;
        }

        var body = new JsonObject
        {
          ["tool"] = row.Tool,
          ["params"] = row.Params.DeepClone(),
          ["imageUploadId"] = upload,
          ["quality"] = row.Quality,
          ["source"] = new JsonObject { ["app"] = "photos", ["kind"] = "item", ["id"] = row.MinnexItemId },
          ["idempotencyKey"] = row.Id,
        };
        if (row.Seed is { } seed)
        {
          body["seed"] = seed;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var job = await link.CallAsync(api => api.SubmitAsync(body, stopping.Token), stopping.Token).ConfigureAwait(false);
        return (job["id"] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : throw new JobEnded(StudioJobState.Failed, StudioTools.AbsentWords(StudioAbsence.Unreadable).Message), input.Frame);
      }
      catch (StudioAbsentException ex) when (ex.Absence is not (StudioAbsence.Refused or StudioAbsence.Outside))
      {
        troubleSince ??= options.Clock.GetUtcNow();
        if (!await WaitAgainAsync(row.Id, troubleSince.Value, wait, cancellationToken).ConfigureAwait(false))
        {
          throw new JobEnded(StudioJobState.Failed, $"{ex.Message} Nothing was made.");
        }

        wait = Next(wait);
      }
      catch (StudioAbsentException ex)
      {
        throw new JobEnded(StudioJobState.Failed, $"{ex.Message} Nothing was made.");
      }
      catch (HubApiException ex) when (ex.Field == "imageUploadId" && uploads < options.SendAttempts)
      {
        // Studio lost the upload (it restarted): the picture goes again.
        upload = null;
      }
      catch (HubApiException ex) when (ex.Code == "tool_unavailable")
      {
        status.Forget();
        throw new JobEnded(StudioJobState.Failed, $"{StudioTools.PlainText(ex.Message) ?? "Minnex Studio cannot run this tool now."} Check the tool in Minnex Studio.");
      }
      catch (HubApiException ex) when (StudioTools.IsTransient(ex))
      {
        troubleSince ??= options.Clock.GetUtcNow();
        if (!await WaitAgainAsync(row.Id, troubleSince.Value, StudioApi.RetryAfter(ex) ?? wait, cancellationToken).ConfigureAwait(false))
        {
          throw new JobEnded(StudioJobState.Failed, $"{StudioTools.Plain(ex)} Nothing was made.");
        }

        wait = Next(wait);
      }
      catch (HubApiException ex)
      {
        throw new JobEnded(StudioJobState.Failed, StudioTools.Plain(ex));
      }
    }
  }

  /// <summary>
  /// Asks Studio about the job until it ends, and takes what it made. Studio that does not answer, or fails for a moment,
  /// is asked again, as late as it asks, up to <see cref="Options.Absent"/>; then the job is lost, and Studio is asked to
  /// stop it in case it still runs.
  /// </summary>
  private async Task FollowAsync(StudioJobRow row, CancellationToken cancellationToken)
  {
    DateTimeOffset? troubleSince = null;
    var wait = options.Retry;
    while (true)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var now = store.Get(row.Id);
      if (now is null)
      {
        // The photo left the library with the job: Studio need not go on.
        await TellStudioToCancelAsync(row.StudioJobId!, stopping.Token).ConfigureAwait(false);
        return;
      }

      if (now.State != StudioJobState.Running)
      {
        return;
      }

      JsonObject? job;
      try
      {
        job = await link.CallAsync(api => api.GetAsync(row.StudioJobId!, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (troubleSince is not null)
        {
          troubleSince = null;
          wait = options.Retry;
          store.Waiting(row.Id, null);
        }
      }
      catch (StudioAbsentException)
      {
        troubleSince ??= options.Clock.GetUtcNow();
        if (!await WaitAgainAsync(row.Id, troubleSince.Value, wait, cancellationToken).ConfigureAwait(false))
        {
          await TellStudioToCancelAsync(row.StudioJobId!, stopping.Token).ConfigureAwait(false);
          throw new JobEnded(StudioJobState.Lost, "Minnex Studio stopped answering before the picture was ready. Nothing was made.");
        }

        wait = Next(wait);
        continue;
      }
      catch (HubApiException ex) when (StudioTools.IsTransient(ex))
      {
        troubleSince ??= options.Clock.GetUtcNow();
        if (!await WaitAgainAsync(row.Id, troubleSince.Value, StudioApi.RetryAfter(ex) ?? wait, cancellationToken).ConfigureAwait(false))
        {
          await TellStudioToCancelAsync(row.StudioJobId!, stopping.Token).ConfigureAwait(false);
          throw new JobEnded(StudioJobState.Lost, "Minnex Studio kept failing to say how the picture is going, so Photos asked it to stop. Nothing was made.");
        }

        wait = Next(wait);
        continue;
      }
      catch (HubApiException ex)
      {
        throw new JobEnded(StudioJobState.Failed, StudioTools.Plain(ex));
      }

      if (job is null)
      {
        throw new JobEnded(StudioJobState.Lost, "Minnex Studio no longer has this job. It may have restarted. Nothing was made.");
      }

      switch (Text(job["state"]))
      {
        case "succeeded":
          await FinishAsync(now, job, cancellationToken).ConfigureAwait(false);
          return;
        case "failed":
          throw new JobEnded(StudioJobState.Failed, StudioTools.PlainText(Text(job["error"]?["error"]?["message"])) ?? StudioTools.StudioFailure);
        case "cancelled":
          throw new JobEnded(StudioJobState.Cancelled, string.Empty);
        case "queued" or "running":
          var progress = job["progress"] as JsonObject;
          store.Progress(row.Id, progress?["percent"] is JsonValue percent && percent.TryGetValue<double>(out var value) && double.IsFinite(value) ? (int)Math.Clamp(Math.Round(value), 0, 100) : null, StudioTools.PlainText(Text(progress?["step"])));
          await Task.Delay(options.Poll, options.Clock, cancellationToken).ConfigureAwait(false);
          break;
        default:
          Console.Error.WriteLine($"Minnex Studio answered a job in a state Photos does not know: {job.ToJsonString()}");
          await TellStudioToCancelAsync(row.StudioJobId!, stopping.Token).ConfigureAwait(false);
          throw new JobEnded(StudioJobState.Failed, StudioTools.AbsentWords(StudioAbsence.Unreadable).Message);
      }
    }
  }

  private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

  /// <summary>
  /// Takes the result of a job that succeeded: Studio's check may have held it back; the photo may have been hidden while
  /// Studio worked (then nothing is taken); otherwise the file is taken, checked against its hash and held. A preview, and
  /// the full quality result of a preview, wait for the user's word; any other result is kept as a version at once.
  /// </summary>
  private async Task FinishAsync(StudioJobRow row, JsonObject job, CancellationToken cancellationToken)
  {
    var output = (job["outputs"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()
        ?? throw new JobEnded(StudioJobState.Failed, "Minnex Studio finished without a result.");
    if (Text(output["state"]) == "withheld")
    {
      throw new JobEnded(StudioJobState.Withheld, StudioTools.WithheldWords(Text(output["reason"])));
    }

    var format = FormatOf(Text(output["mediaType"])) ?? throw new JobEnded(StudioJobState.Failed, "Minnex Studio made a kind of file Photos cannot show.");
    var url = Text(output["url"]) ?? throw new JobEnded(StudioJobState.Failed, "Minnex Studio finished without a result.");
    if (!derivatives.IsClear(row.MinnexItemId))
    {
      throw new JobEnded(StudioJobState.Failed, "This photo was hidden while Minnex Studio worked on it. Nothing was kept.");
    }

    var held = await TakeAsync(row, output, format, url, cancellationToken).ConfigureAwait(false);
    var waits = row.Quality == StudioTools.PreviewQuality || row.PreviewOf is not null;
    var studioRecipe = job["recipe"] as JsonObject;
    var seed = studioRecipe?["seed"] is JsonValue seedValue && seedValue.TryGetValue<long>(out var number) ? number : row.Seed;
    if (!store.Held(row.Id, waits ? StudioJobState.Ready : StudioJobState.Saving, held, RecipeOf(row, Text(job["id"]), studioRecipe), seed))
    {
      // Cancelled while the result was taken.
      derivatives.DiscardHeld(held.File);
      return;
    }

    if (!waits)
    {
      await SaveAsync(store.Get(row.Id)!, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Takes a result from Studio into a staged file as it arrives, checks it against Studio's hash and holds it. A take
  /// that is cut off, arrives damaged or cannot be written is made again (Studio holds the result an hour), at most
  /// <see cref="Options.TakeAttempts"/> times, from the start: the contract offers no ranges. A result Studio no longer
  /// holds is said as such. At most <see cref="Options.Takes"/> results are taken at once.
  /// </summary>
  private async Task<HeldPicture> TakeAsync(StudioJobRow row, JsonObject output, string format, string url, CancellationToken cancellationToken)
  {
    await takes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      var wait = options.Retry;
      for (var attempt = 1; ; attempt++)
      {
        StagedResult staged;
        try
        {
          staged = derivatives.StageStudioResult(row.MinnexItemId, format);
        }
        catch (DerivativeException ex)
        {
          throw new JobEnded(StudioJobState.Failed, ex.Message);
        }

        string why;
        try
        {
          var (bytes, sha256) = await link.CallAsync(api => api.DownloadToAsync(url, staged.Staged, StudioTools.MostResultBytes, cancellationToken), cancellationToken).ConfigureAwait(false);
          if (Text(output["sha256"]) is { } expected && !string.Equals(expected, sha256, StringComparison.OrdinalIgnoreCase))
          {
            why = "The result arrived damaged.";
            Console.Error.WriteLine($"A result of Studio job {row.Id} arrived damaged (try {attempt}).");
          }
          else
          {
            byte[]? poster = null;
            if (DerivativeStore.IsVideo(format))
            {
              poster = (await derivatives.StudioInputAsync(row.MinnexItemId, row.From, cancellationToken).ConfigureAwait(false)).Bytes;
            }

            var width = output["width"] is JsonValue w && w.TryGetValue<int>(out var wide) ? wide : 1;
            var height = output["height"] is JsonValue h && h.TryGetValue<int>(out var tall) ? tall : 1;
            return derivatives.HoldStudioResult(staged, bytes, sha256, width, height, poster);
          }
        }
        catch (HubApiException ex) when (ex.Status == 404)
        {
          throw new JobEnded(StudioJobState.Failed, "Minnex Studio no longer holds this result (it keeps one for an hour after the job ends). Make it again.");
        }
        catch (HubApiException ex) when (ex.Status == 413)
        {
          throw new JobEnded(StudioJobState.Failed, "The result is larger than Photos takes.");
        }
        catch (HubApiException ex) when (StudioTools.IsTransient(ex))
        {
          why = StudioTools.Plain(ex);
          wait = StudioApi.RetryAfter(ex) ?? wait;
        }
        catch (HubApiException ex)
        {
          throw new JobEnded(StudioJobState.Failed, StudioTools.Plain(ex));
        }
        catch (StudioAbsentException ex) when (ex.Absence is not (StudioAbsence.Refused or StudioAbsence.Outside))
        {
          why = $"{ex.Message} The result could not be taken.";
        }
        catch (StudioAbsentException ex)
        {
          throw new JobEnded(StudioJobState.Failed, $"{ex.Message} The result could not be taken.");
        }
        catch (DerivativeException ex) when (ex.Code == "unwritable_derivatives")
        {
          why = ex.Message;
        }
        catch (DerivativeException ex)
        {
          throw new JobEnded(StudioJobState.Failed, ex.Message);
        }
        catch (IOException ex)
        {
          // The connection was cut while the bytes came, or the staged file could not be written.
          Console.Error.WriteLine($"A result of Studio job {row.Id} could not be taken (try {attempt}): {ex.Message}");
          why = "The result could not be taken from Minnex Studio.";
        }
        catch (UnauthorizedAccessException ex)
        {
          Console.Error.WriteLine($"A result of Studio job {row.Id} could not be written: {ex.Message}");
          why = DerivativeStore.UnwritableMessage;
        }
        finally
        {
          DerivativeStore.DiscardStaged(staged);
        }

        if (attempt >= options.TakeAttempts)
        {
          throw new JobEnded(StudioJobState.Failed, $"{why} Try again.");
        }

        await Task.Delay(wait, options.Clock, cancellationToken).ConfigureAwait(false);
        wait = Next(wait);
      }
    }
    finally
    {
      takes.Release();
    }
  }

  /// <summary>
  /// The recipe a version of Studio keeps: what Photos asked (tool, settings, quality, base, the preview it was made
  /// again from), what Studio recorded (seed, workflow, models, version), and where it came from: <c>source</c> names
  /// the job of Studio and the frame of the picture Studio was given (its file, orientation and quarter turns), as the
  /// source of a version Photos made names its frame.
  /// </summary>
  private static JsonObject RecipeOf(StudioJobRow row, string? studioJob, JsonObject? studio)
  {
    var source = new JsonObject { ["app"] = "studio", ["kind"] = "job", ["id"] = studioJob };
    foreach (var (name, value) in row.Frame ?? new JsonObject())
    {
      source[name] = value?.DeepClone();
    }

    var recipe = new JsonObject
    {
      ["tool"] = row.Tool,
      ["params"] = row.Params.DeepClone(),
      ["quality"] = row.Quality,
      ["studioJob"] = studioJob,
      ["source"] = source,
      ["base"] = row.From,
      ["previewOf"] = row.PreviewOf,
    };
    foreach (var name in new[] { "seed", "workflow", "models", "studio", "input", "output", "enlarged" })
    {
      if (studio?[name] is { } value)
      {
        recipe[name] = value.DeepClone();
      }
    }

    return recipe;
  }

  /// <summary>
  /// Records the held result as a version, with the command that keeps a version; a restart finds a version that was
  /// recorded and does not record it twice. A library that is busy is tried again; a result that still cannot be saved
  /// stays held (<see cref="StudioJobState.Unsaved"/>) with the words of why, for the user to try saving again. Once it
  /// is a version, the preview it was made again from goes.
  /// </summary>
  private async Task SaveAsync(StudioJobRow row, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (row.ResultFile is null)
    {
      throw new JobEnded(StudioJobState.Failed, StudioTools.PhotosFailure(row.Id));
    }

    if (store.DerivativeOfFile(row.ResultFile) is { } recorded)
    {
      Kept(row, recorded, null);
      return;
    }

    for (var attempt = 1; ; attempt++)
    {
      try
      {
        var result = await Task.Run(() => intent.Execute(new IntentCommandRequest("derivatives.keepStudio", new[] { row.MinnexItemId }, JsonSerializer.SerializeToElement(new { job = row.Id }), "photo_view")), cancellationToken).ConfigureAwait(false);
        Kept(row, result.Created["derivativeId"]!.GetValue<string>(), result.ChangeSetId);
        return;
      }
      catch (IntentValidationException ex)
      {
        throw new JobEnded(StudioJobState.Failed, ex.Message);
      }
      catch (Exception ex) when (Busy(ex) && attempt < options.SaveAttempts)
      {
        await Task.Delay(options.Retry * attempt, options.Clock, cancellationToken).ConfigureAwait(false);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        Console.Error.WriteLine($"The result of Studio job {row.Id} could not be saved as a version: {ex}");
        store.Unsaved(row.Id, UnsavedWords(ex, row.Id));
        return;
      }
    }
  }

  private void Kept(StudioJobRow row, string derivativeId, string? changeSetId)
  {
    if (store.Kept(row.Id, derivativeId, changeSetId) && row.PreviewOf is { } preview)
    {
      Discard(preview);
    }
  }

  /// <summary>Whether a save failed because another writer held the library.</summary>
  private static bool Busy(Exception ex)
  {
    for (var inner = ex; inner is not null; inner = inner.InnerException)
    {
      if (inner is SqliteException { SqliteErrorCode: 5 or 6 })
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>Why a result is not saved, in plain words: the library was busy, the disk is full, the folder may not be written, or the log says.</summary>
  private static string UnsavedWords(Exception ex, string reference)
  {
    for (var inner = ex; inner is not null; inner = inner.InnerException)
    {
      switch (inner)
      {
        case SqliteException { SqliteErrorCode: 5 or 6 }:
          return "The library was busy, so the result is not saved yet. Try saving again.";
        case SqliteException { SqliteErrorCode: 13 }:
        case IOException io when (io.HResult & 0xFFFF) is 39 or 112:
          return "The disk of the library is full, so the result is not saved yet. Make room, then try saving again.";
        case UnauthorizedAccessException:
        case SqliteException { SqliteErrorCode: 8 }:
          return "Photos may not write to the library now, so the result is not saved yet. Try saving again.";
      }
    }

    return $"Photos could not save the result (reference {reference}). The result is still here: try saving again.";
  }

  private async Task TellStudioToCancelAsync(string studioJob, CancellationToken cancellationToken)
  {
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromSeconds(10));
    try
    {
      await link.CallAsync(api => api.CancelAsync(studioJob, deadline.Token), deadline.Token).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is StudioAbsentException or HubApiException or OperationCanceledException or ObjectDisposedException)
    {
      // The job is cancelled here all the same; Studio removes what it holds an hour after the job ends.
      Console.Error.WriteLine($"Minnex Studio could not be told to cancel a job: {ex.Message}");
    }
  }

  private static string? FormatOf(string? mediaType) => mediaType?.ToLowerInvariant() switch
  {
    "image/png" => "png",
    "image/jpeg" => "jpeg",
    "video/mp4" => "mp4",
    "video/webm" => "webm",
    _ => null,
  };
}
