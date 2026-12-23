using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>The filter dimensions the image readings feed.</summary>
internal static class AiDimensions
{
  public const string Ai = "ai";
  public const string Content = "content";
  public const string Quality = "quality";
  public const string Sensitive = "sensitive";
}

/// <summary>
/// Publishes the minnex items whose readings changed to the engine's change sink after a commit. The
/// sink is looked up when a change is published, so stages can be made before the application that
/// owns the sink; without a sink nothing is published.
/// </summary>
internal sealed class AiChangePublisher
{
  public static AiChangePublisher None { get; } = new(() => null);

  private readonly Func<ILibraryChangeSink?> sink;

  public AiChangePublisher(Func<ILibraryChangeSink?> sink)
  {
    this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
  }

  public void Publish(IReadOnlyCollection<string> minnexItemIds, LibraryChangeCause cause, params string[] dimensions)
  {
    if (minnexItemIds.Count == 0 || sink() is not { } target)
    {
      return;
    }

    target.Publish(new LibraryChange(minnexItemIds.Distinct(StringComparer.Ordinal).ToArray(), cause, dimensions));
  }

  public void PublishLibrary(LibraryChangeCause cause, params string[] dimensions) =>
      sink()?.Publish(new LibraryChange(Array.Empty<string>(), cause, dimensions, WholeLibrary: true));

  /// <summary>Publishes what a sensitivity derivation changed: the sensitive values, and the pick scores, which touch no dimension.</summary>
  public void Publish(SensitivityChanges changes, LibraryChangeCause cause)
  {
    if (changes.WholeLibrary)
    {
      PublishLibrary(cause, AiDimensions.Sensitive);
    }

    Publish(changes.Sensitive, cause, AiDimensions.Sensitive);
    Publish(changes.PickScores.Except(changes.Sensitive, StringComparer.Ordinal).ToArray(), cause);
  }
}

/// <summary>A lane of a batch stage whose resources live in the stage, shared by its lanes.</summary>
internal sealed class AiBatchLane : IStageLane
{
  private readonly Func<IReadOnlyList<PipelineWorkItem>, CancellationToken, StageBatchCommit> execute;

  public AiBatchLane(Func<IReadOnlyList<PipelineWorkItem>, CancellationToken, StageBatchCommit> execute)
  {
    this.execute = execute;
  }

  public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken) => execute(items, cancellationToken);

  public void Dispose()
  {
  }
}

/// <summary>
/// A model loaded when a lane first needs it and kept for the process. A model that could not be
/// loaded is not remembered, so a later batch tries again, for example once its files are installed.
/// </summary>
internal sealed class LoadedModel<T>
    where T : class
{
  private readonly Func<CancellationToken, T> load;
  private readonly object gate = new();
  private T? value;

  public LoadedModel(Func<CancellationToken, T> load)
  {
    this.load = load ?? throw new ArgumentNullException(nameof(load));
  }

  public T Get(CancellationToken cancellationToken)
  {
    lock (gate)
    {
      return value ??= load(cancellationToken);
    }
  }
}

/// <summary>The results the image reading stages give their work items.</summary>
internal static class AiResults
{
  public const string MissingMinnexItemReason = "Missing minnex item";
  public const string DeletedMinnexItemReason = "The minnex item was deleted";
  public const string ImageModelNotInstalledReason = "The image model is not installed";
  public const string ImageModelDamagedReason = "The image model's files do not match their pins";
  public const string MissingEmbeddingReason = "The picture was not read by the image model";

  /// <summary>
  /// Why a photo waits when the model runtime could not run its model: the graphics device was lost and the CPU could not
  /// take the work either, or no session could be made. The photo is not finished: it runs again by itself
  /// (<see cref="PipelineItemStore.ReopenWithoutModel"/>, <see cref="DeviceLossRetry"/>).
  /// </summary>
  public const string ModelRuntimeWaitingReason = "Waiting for the model runtime";

  /// <summary>Whether <paramref name="exception"/> is a failure of the model runtime, not of the photo: a model is not loaded, so the photo waits.</summary>
  public static bool IsModelRuntimeFailure(Exception exception) =>
      exception is ModelSessionException || ModelDeviceLoss.Is(exception);

  /// <summary>The result of an item whose stage threw <paramref name="exception"/>: waiting when the model runtime failed, else failed.</summary>
  public static StageExecutionResult FromException(Exception exception) =>
      IsModelRuntimeFailure(exception)
          ? Blocked(ModelRuntimeWaitingReason)
          : new StageExecutionResult(Success: false, ErrorMessage: exception.Message, ErrorStack: exception.StackTrace);

  public static StageExecutionResult Blocked(string reason) => new(Success: false, BlockedReason: reason);

  public static StageExecutionResult Failed(string message) => new(Success: false, ErrorMessage: message);

  public static StageExecutionResult Completed(string minnexItemId, IReadOnlyDictionary<string, string> outputs) =>
      new(Success: true, OutputFields: outputs, MinnexItemId: minnexItemId);

  /// <summary>Why the image model cannot read, as a stable blocked reason.</summary>
  public static string ImageModelReason(ModelUnavailableException exception) =>
      exception.State == ModelInstallState.Failed ? ImageModelDamagedReason : ImageModelNotInstalledReason;

  /// <summary>
  /// The results of a batch with one action that runs once the batch's writes committed, carried by the
  /// first result. The list is copied, so a commit that the writer applies again gives the same results.
  /// </summary>
  public static IReadOnlyList<StageItemResult> WithAfterCommit(IReadOnlyList<StageItemResult> results, Action? afterCommit)
  {
    var copy = results.ToList();
    if (afterCommit is not null && copy.Count > 0)
    {
      var first = copy[0];
      var earlier = first.AfterCommit;
      copy[0] = first with { AfterCommit = earlier is null ? afterCommit : () => { earlier(); afterCommit(); } };
    }

    return copy;
  }

  /// <summary>Why a work item has no minnex item with a revision to read, or none when it has one.</summary>
  public static string? Unreadable(ShownTier? tier) =>
      tier is null ? MissingMinnexItemReason
      : tier.Deleted ? DeletedMinnexItemReason
      : null;
}
