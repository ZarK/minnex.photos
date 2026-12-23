using System.Collections.Concurrent;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;
using NetVips;

namespace Minnex.Photos.Sidecar;

public enum DisplayRenditionPriority
{
  /// <summary>The viewer shows the item now.</summary>
  View,

  /// <summary>The viewer expects to show the item next.</summary>
  Prefetch,
}

public enum DisplayRenditionStatus
{
  Ready,

  /// <summary>The viewer shows this format from the original; no rendition is made.</summary>
  NativeFormat,
  NotFound,
  SourceMissing,
  Failed,
}

/// <param name="Rendered">True when this request made the rendition; false when it was already cached.</param>
public sealed record DisplayRendition(
        DisplayRenditionStatus Status,
        string? FilePath = null,
        string? ContentSha256 = null,
        bool Rendered = false,
        string? Message = null);

/// <summary>
/// Makes and caches the display rendition of a revision on first view: one decode through the
/// thumbnail decode cascade, the tiers' orientation and sRGB rules, at most
/// <see cref="ThumbnailTiers.DisplayMaxDimension"/> pixels on the long edge and never upscaled.
/// The file sits next to the tiers and has a thumbnail_artifacts row in the display tier.
/// Requests for one item share one render; the render is cancelled when every request for it left,
/// and a new render of the item starts only after a cancelled one stopped. A render that fails to
/// decode for good (an unsupported or unreadable file) is remembered until the item's tiers are
/// generated again or the sidecar restarts; a timeout or a lack of resources is not.
/// </summary>
public sealed class DisplayRenditionService
{
  public const string SourceChangedMessage = "Source changed during decode.";
  public const string RememberedFailureMessage = "An earlier render of this revision failed.";

  /// <summary>The most failed renders remembered; the memory is cleared when it is full.</summary>
  private const int RememberedFailureLimit = 4_096;

  private readonly ThumbnailRepository repository;
  private readonly string databasePath;
  private readonly string? explicitCacheRoot;
  private readonly IMediaDecodeAdapter decoder;
  private readonly ThumbnailArtifactFiles encoder = new();
  private readonly InteractiveRenderGate gate;
  private readonly Dictionary<string, RenderFlight> flights = new(StringComparer.Ordinal);

  // Revision id -> the tier version whose render failed to decode.
  private readonly ConcurrentDictionary<string, string> failedRenders = new(StringComparer.Ordinal);

  private string ActiveCacheRoot => explicitCacheRoot ?? ThumbnailCacheRoot.Resolve(databasePath);

  /// <summary>Clears remembered failed renders (used after a library reset or thumbnail cache wipe).</summary>
  public void ClearRememberedFailures() => failedRenders.Clear();

  /// <param name="decoder">
  /// The decoder for display renders. It must not take the import tool gate: a render holds an
  /// <see cref="InteractiveRenderGate"/> slot for its whole decode instead.
  /// </param>
  public DisplayRenditionService(
          string databasePath,
          string? cacheRoot,
          IMediaDecodeAdapter decoder,
          InteractiveRenderGate? gate = null,
          Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(decoder);
    this.databasePath = databasePath;
    explicitCacheRoot = string.IsNullOrWhiteSpace(cacheRoot) ? null : cacheRoot;
    this.decoder = decoder;
    this.gate = gate ?? new InteractiveRenderGate();
    repository = new ThumbnailRepository(databasePath, utcNow, cacheRoot: explicitCacheRoot, dynamicCacheRoot: explicitCacheRoot is null);
  }

  /// <summary>
  /// The cached rendition of <paramref name="revisionId"/>, rendered first when there is none.
  /// Cancelling <paramref name="cancellationToken"/> leaves the shared render; the render stops
  /// when no request waits for it any more.
  /// </summary>
  public async Task<DisplayRendition> GetAsync(
          string revisionId,
          DisplayRenditionPriority priority,
          CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    while (true)
    {
      if (FindKnown(revisionId) is { } known)
      {
        return known;
      }

      RenderFlight? flight = null;
      Task? stopping = null;
      lock (flights)
      {
        if (!flights.TryGetValue(revisionId, out var running))
        {
          var started = new RenderFlight(priority == DisplayRenditionPriority.View);
          flights[revisionId] = started;

          // The render always runs, even when it is cancelled at once, so that it removes its flight.
          started.Task = Task.Factory.StartNew(
                  () =>
                  {
                    using var _ = PipelineSqlite.BeginBackgroundScope();
                    return RenderFlightOf(revisionId, started);
                  },
                  CancellationToken.None,
                  TaskCreationOptions.LongRunning,
                  TaskScheduler.Default);
          flight = started;
        }
        else if (running.Cancellation.IsCancellationRequested)
        {
          stopping = running.Task;
        }
        else
        {
          flight = running;
          flight.Waiters++;
          if (priority == DisplayRenditionPriority.View && !flight.IsView)
          {
            flight.PromoteToView();
            gate.Wake();
          }
        }
      }

      if (flight is null)
      {
        // A cancelled render can still write the rendition, so a new render starts only after it
        // stopped and the cache was read again.
        await stopping!
                .ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        continue;
      }

      try
      {
        return await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        lock (flights)
        {
          if (--flight.Waiters == 0)
          {
            flight.Cancellation.Cancel();
          }
        }

        throw;
      }
    }
  }

  /// <summary>The cached rendition of the item, or null when it has none. Nothing is rendered.</summary>
  public DisplayRendition? FindCached(string revisionId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    return FindKnown(revisionId) is { Status: DisplayRenditionStatus.Ready } cached ? cached : null;
  }

  /// <summary>The cached rendition, a remembered failure for the item's current tiers, or null.</summary>
  private DisplayRendition? FindKnown(string revisionId)
  {
    var state = repository.FindDisplayArtifact(revisionId);
    if (state is null)
    {
      return new DisplayRendition(DisplayRenditionStatus.NotFound);
    }

    if (state.FilePath is { } filePath && File.Exists(filePath))
    {
      return new DisplayRendition(DisplayRenditionStatus.Ready, filePath, state.ContentSha256);
    }

    return failedRenders.TryGetValue(revisionId, out var failedTierVersion) && failedTierVersion == TierVersionKey(state.TierVersion)
            ? new DisplayRendition(DisplayRenditionStatus.Failed, Message: RememberedFailureMessage)
            : null;
  }

  private DisplayRendition RenderFlightOf(string revisionId, RenderFlight flight)
  {
    try
    {
      ToolProcessPriority.Current = flight.ToolPriority;
      using var slot = gate.Acquire(() => flight.IsView, flight.Cancellation.Token);
      if (FindKnown(revisionId) is { } known)
      {
        return known;
      }

      // A render that new tiers superseded is made once more from the new source context.
      return Render(revisionId, flight.Cancellation.Token)
              ?? Render(revisionId, flight.Cancellation.Token)
              ?? Failed(revisionId, "The tiers were generated again during the render.");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      return Failed(revisionId, ex.Message);
    }
    finally
    {
      lock (flights)
      {
        if (flights.TryGetValue(revisionId, out var current) && ReferenceEquals(current, flight))
        {
          flights.Remove(revisionId);
        }
      }
    }
  }

  /// <summary>Renders the item once; null when its tiers were generated again meanwhile.</summary>
  private DisplayRendition? Render(string revisionId, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var source = repository.FindSourceContext(revisionId);
    if (source is null || string.IsNullOrWhiteSpace(source.SourcePath))
    {
      return new DisplayRendition(DisplayRenditionStatus.NotFound);
    }

    // A native video gets a keyframe rendition when the viewer asks for one; a native image never does.
    var format = source.FileFormat ?? Path.GetExtension(source.SourcePath);
    if (ViewerNativeFormats.IsNative(format) && !ViewerNativeFormats.IsVideo(format))
    {
      return new DisplayRendition(DisplayRenditionStatus.NativeFormat);
    }

    string finalPath;
    try
    {
      finalPath = ThumbnailPaths.AbsoluteFile(ActiveCacheRoot, revisionId, ThumbnailTiers.Display, ThumbnailTiers.JpegFormat);
    }
    catch (PipelineSchedulerException ex)
    {
      return Failed(revisionId, ex.Message);
    }

    SourceFileLease lease;
    try
    {
      lease = SourceFileLease.Acquire(source.SourcePath);
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
    {
      return new DisplayRendition(DisplayRenditionStatus.SourceMissing);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
    {
      // Another program holds the file; a later view tries again.
      return Failed(revisionId, $"The source file cannot be read: {ex.Message}");
    }

    var stagedPath = $"{finalPath}.{Guid.NewGuid():N}.staged";
    using (lease)
    {
      try
      {
        EncodedDisplay encoded;
        try
        {
          encoded = decoder.Decode(
                  new MediaDecodeRequest(
                          source.SourcePath,
                          format,
                          new MediaDecodeSettings(RawPreviewMinimumLongEdge: ThumbnailTiers.DisplayMaxDimension),
                          revisionId,
                          source.Width,
                          source.Height),
                  decoded => Encode(decoded, source, stagedPath, cancellationToken),
                  cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          // A libvips operation stopped by cancellation surfaces as a decode error.
          cancellationToken.ThrowIfCancellationRequested();
          return Failed(revisionId, ex.Message, rememberFor: IsLastingFailure(FailureTypeOf(ex), ex.Message) ? source : null);
        }

        if (encoded.File is not { } file)
        {
          var message = encoded.FailureMessage ?? "The decoder produced no still.";
          return Failed(revisionId, message, rememberFor: IsLastingFailure(encoded.FailureType, message) ? source : null);
        }

        if (!lease.SourceMetadataStillMatches())
        {
          return Failed(revisionId, SourceChangedMessage);
        }

        try
        {
          File.Move(stagedPath, finalPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
          return Failed(revisionId, $"Could not move the display rendition into the cache: {ex.Message}");
        }

        var artifact = new ThumbnailArtifactWrite(
                ThumbnailTiers.Display,
                finalPath,
                encoded.Width,
                encoded.Height,
                file.FileSizeBytes,
                ThumbnailTiers.JpegFormat,
                ThumbnailTiers.DerivedThumbnailClass,
                encoded.DecodePath,
                ThumbnailTiers.JpegEncodePath,
                ThumbnailTiers.DisplayQuality,
                encoded.SettingsJson,
                new ThumbnailSourceLineage(revisionId, source.RelativePath, source.SourceSize ?? lease.SourceLength, Sha256: null),
                file.ContentSha256);
        DisplayArtifactWrite written;
        try
        {
          written = repository.UpsertDisplayArtifact(revisionId, artifact, source.TierVersion);
        }
        catch (Exception ex) when (ex is SqliteException or PipelineSchedulerException or InvalidOperationException)
        {
          // No row names the file, so it must not stay in the cache.
          DeleteQuietly(finalPath);
          return Failed(revisionId, $"Could not record the display rendition: {ex.Message}");
        }

        if (written != DisplayArtifactWrite.Stored)
        {
          DeleteQuietly(finalPath);
          return written == DisplayArtifactWrite.TiersChanged ? null : new DisplayRendition(DisplayRenditionStatus.NotFound);
        }

        return new DisplayRendition(DisplayRenditionStatus.Ready, finalPath, file.ContentSha256, Rendered: true);
      }
      finally
      {
        DeleteQuietly(stagedPath);
      }
    }
  }

  private EncodedDisplay Encode(
          MediaDecodeResult decoded,
          ThumbnailSourceContext source,
          string stagedPath,
          CancellationToken cancellationToken)
  {
    if (!decoded.Success)
    {
      return new EncodedDisplay(null, 0, 0, string.Empty, string.Empty, decoded.Message ?? $"Decode failed: {source.FileFormat ?? "unknown"}", decoded.WarningType);
    }

    var decodedWidth = decoded.Width ?? source.Width;
    var decodedHeight = decoded.Height ?? source.Height;
    if (decodedWidth is null or <= 0 || decodedHeight is null or <= 0)
    {
      // As for the tiers, a still without usable dimensions is decoded again through its fallback.
      throw new PerceptualDecodeException($"Decode failed: {source.FileFormat ?? "unknown"} produced no usable dimensions.");
    }

    // The tiers' rules: the resolved orientation, unless the decoder already turned the still upright.
    var orientation = decoded.OrientationApplied ? null : source.Orientation;
    var (uprightWidth, uprightHeight) = ThumbnailGeometry.CorrectDimensions(decodedWidth.Value, decodedHeight.Value, orientation);
    var (width, height) = ThumbnailGeometry.Fit(uprightWidth, uprightHeight, ThumbnailTiers.DisplayMaxDimension);
    cancellationToken.ThrowIfCancellationRequested();
    var file = encoder.EncodeDisplay(
            new ThumbnailEncodeRequest(
                    stagedPath,
                    ThumbnailTiers.Display,
                    width,
                    height,
                    ThumbnailTiers.DisplayQuality,
                    ThumbnailTiers.JpegFormat,
                    decoded.StillImagePath ?? source.SourcePath!,
                    orientation),
            cancellationToken);

    // A bounded proxy or an embedded preview can be smaller than the display size while the source
    // is larger. The rendition then keeps the still's size, never an upscale, and says so.
    var decodedLongEdge = Math.Max(uprightWidth, uprightHeight);
    var sourceLongEdge = Math.Max(source.Width ?? 0, source.Height ?? 0);
    var limitedByDecode = decodedLongEdge < ThumbnailTiers.DisplayMaxDimension && sourceLongEdge > decodedLongEdge;
    return new EncodedDisplay(
            file,
            width,
            height,
            ThumbnailDecodePaths.Format(decoded.DecodePath),
            SettingsJson(uprightWidth, uprightHeight, limitedByDecode, decoded.DurationMilliseconds),
            null,
            null);
  }

  private static string SettingsJson(int decodedWidth, int decodedHeight, bool limitedByDecode, long? decodeDurationMs)
  {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream))
    {
      writer.WriteStartObject();
      writer.WriteNumber("max_dimension", ThumbnailTiers.DisplayMaxDimension);
      writer.WriteNumber("quality", ThumbnailTiers.DisplayQuality);
      writer.WriteString("format", ThumbnailTiers.JpegFormat);
      writer.WriteNumber("decoded_width", decodedWidth);
      writer.WriteNumber("decoded_height", decodedHeight);
      writer.WriteBoolean("limited_by_decode", limitedByDecode);
      if (decodeDurationMs is not null)
      {
        writer.WriteNumber("decode_duration_ms", decodeDurationMs.Value);
      }

      writer.WriteEndObject();
    }

    return System.Text.Encoding.UTF8.GetString(stream.ToArray());
  }

  /// <param name="rememberFor">
  /// The source context of a decode failure. The failure is remembered for the tiers of that
  /// context, so the next views and prefetches of the item do not decode it again.
  /// </param>
  private DisplayRendition Failed(string revisionId, string message, ThumbnailSourceContext? rememberFor = null)
  {
    if (rememberFor is not null)
    {
      if (failedRenders.Count >= RememberedFailureLimit)
      {
        failedRenders.Clear();
      }

      failedRenders[revisionId] = TierVersionKey(rememberFor.TierVersion);
    }

    // The message can name the source path, so it goes to the log and not to the viewer.
    Console.Error.WriteLine($"Display rendition for '{revisionId}' failed: {message}");
    return new DisplayRendition(DisplayRenditionStatus.Failed, Message: message);
  }

  /// <summary>
  /// A failure that the same file fails with again: an unsupported format, or a file its decoders
  /// cannot read. A timeout, a missing tool, a full disk, exhausted memory or a locked file can
  /// pass, so such a failure is not remembered, nor is any failure outside the decode.
  /// </summary>
  private static bool IsLastingFailure(string? failureType, string? message) =>
          failureType is "decode_failure" or "unsupported_visual_format" or "keyframe_extraction_failure"
          && !TransientFailureMarkers.Any(marker => message?.Contains(marker, StringComparison.OrdinalIgnoreCase) == true);

  /// <summary>The failure type of a still that could not be read; null for any other exception.</summary>
  private static string? FailureTypeOf(Exception exception) => exception switch
  {
    PerceptualDecodeException decode => decode.WarningType,
    VipsException => "decode_failure",
    { InnerException: { } inner } => FailureTypeOf(inner),
    _ => null,
  };

  // Words of the decoders and the file system for exhausted resources and locked or missing paths.
  private static readonly string[] TransientFailureMarkers =
  {
    "resources exhausted", "memory allocation failed", "out of memory", "not enough memory",
    "no space left", "not enough space", "disk full", "being used by another process",
    "unable to extend", "access to the path", "access is denied", "could not find a part of the path",
    "could not start", "could not be removed",
  };

  private static string TierVersionKey(string? thumbnailGeneratedAt) => thumbnailGeneratedAt ?? string.Empty;

  private static void DeleteQuietly(string path)
  {
    try
    {
      ThumbnailArtifactFiles.DeleteFiles(new[] { path });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }
  }

  private sealed record EncodedDisplay(
          ThumbnailEncodedFile? File,
          int Width,
          int Height,
          string DecodePath,
          string SettingsJson,
          string? FailureMessage,
          string? FailureType);

  /// <summary>One shared render. <see cref="Waiters"/> is guarded by the flights lock.</summary>
  private sealed class RenderFlight
  {
    private int view;

    public RenderFlight(bool view)
    {
      this.view = view ? 1 : 0;
      ToolPriority = new ToolProcessPriority(background: !view);
    }

    /// <summary>A prefetch runs its decode tools below normal priority until a view joins it.</summary>
    public ToolProcessPriority ToolPriority { get; }

    public CancellationTokenSource Cancellation { get; } = new();

    public Task<DisplayRendition> Task { get; set; } = null!;

    public int Waiters { get; set; } = 1;

    public bool IsView => Volatile.Read(ref view) == 1;

    public void PromoteToView()
    {
      Volatile.Write(ref view, 1);
      ToolPriority.RaiseToNormal();
    }
  }
}

/// <summary>
/// Slots for renders a viewer waits on. Import lanes take the shared external tool gate of the
/// resource governor; a display render takes one of these slots for its whole decode instead, so it
/// never queues behind import work. A view takes any free slot. Prefetches together hold at most
/// all slots but one, and a prefetch does not start while a view waits, so the item on screen
/// always finds a slot: with the default three slots, one view and two neighbour prefetches render
/// at the same time. A running prefetch that a view joined counts as a view from then on. The engine
/// has one gate for every render a viewer waits on: the display renders and the editor's previews
/// and versions share its slots.
/// </summary>
public sealed class InteractiveRenderGate
{
  public const int DefaultSlots = 3;

  private readonly object sync = new();
  private readonly int slots;

  // The priority of each running render, read again whenever a render asks for a slot.
  private readonly List<Func<bool>> running = new();
  private int waitingViews;
  private int waiting;

  /// <summary>Number of callers currently waiting inside <see cref="Acquire"/> or <see cref="AcquireAsync"/>.</summary>
  internal int Waiting
  {
    get
    {
      lock (sync)
      {
        return waiting;
      }
    }
  }

  // Completed and replaced whenever a slot may have come free, for the renders that wait without a thread.
  private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public InteractiveRenderGate(int slots = DefaultSlots)
  {
    if (slots < 2)
    {
      throw new ArgumentOutOfRangeException(nameof(slots), "The interactive gate needs at least two slots, one of them kept for views.");
    }

    this.slots = slots;
  }

  /// <summary>
  /// Blocks until the render may run. <paramref name="isView"/> is read again on every wake-up, so
  /// a waiting prefetch that a view request joined is served as a view.
  /// </summary>
  public IDisposable Acquire(Func<bool> isView, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(isView);
    using var registration = cancellationToken.Register(Wake);
    lock (sync)
    {
      var countedAsWaitingView = false;
      try
      {
        while (true)
        {
          cancellationToken.ThrowIfCancellationRequested();
          var view = isView();
          if (view && !countedAsWaitingView)
          {
            waitingViews++;
            countedAsWaitingView = true;
          }

          if (TryEnter(view, isView) is { } lease)
          {
            return lease;
          }

          waiting++;
          try
          {
            Monitor.Wait(sync);
          }
          finally
          {
            waiting--;
          }
        }
      }
      finally
      {
        if (countedAsWaitingView)
        {
          waitingViews--;
        }
      }
    }
  }

  /// <summary>
  /// Waits for a slot without holding a thread, for a render that a request waits on; the same rules as
  /// <see cref="Acquire"/>.
  /// </summary>
  public async Task<IDisposable> AcquireAsync(Func<bool> isView, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(isView);
    var countedAsWaitingView = false;
    try
    {
      while (true)
      {
        Task wait;
        lock (sync)
        {
          cancellationToken.ThrowIfCancellationRequested();
          var view = isView();
          if (view && !countedAsWaitingView)
          {
            waitingViews++;
            countedAsWaitingView = true;
          }

          if (TryEnter(view, isView) is { } lease)
          {
            return lease;
          }

          wait = changed.Task;
          waiting++;
        }

        try
        {
          await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
          lock (sync)
          {
            waiting--;
          }
        }
      }
    }
    finally
    {
      if (countedAsWaitingView)
      {
        lock (sync)
        {
          waitingViews--;
        }
      }
    }
  }

  /// <summary>Wakes waiting renders so that they read their priority again.</summary>
  public void Wake()
  {
    lock (sync)
    {
      WakeAll();
    }
  }

  private IDisposable? TryEnter(bool view, Func<bool> isView)
  {
    if (running.Count < slots && (view || (RunningPrefetches() < slots - 1 && waitingViews == 0)))
    {
      running.Add(isView);
      return new PipelineExternalToolLease(() => Release(isView));
    }

    return null;
  }

  private void WakeAll()
  {
    Monitor.PulseAll(sync);
    var woken = changed;
    changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    woken.TrySetResult();
  }

  private int RunningPrefetches()
  {
    var prefetches = 0;
    foreach (var isView in running)
    {
      if (!isView())
      {
        prefetches++;
      }
    }

    return prefetches;
  }

  private void Release(Func<bool> isView)
  {
    lock (sync)
    {
      running.Remove(isView);
      WakeAll();
    }
  }
}
