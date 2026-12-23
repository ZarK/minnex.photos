using System.Globalization;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// match_faces: a convergence sweep that keeps the 32 nearest faces of every face as faces arrive,
/// change and leave. A pass takes the minnex items whose faces were detected since the last pass,
/// brings them up to date in the in-memory face library (only the new faces are compared with every
/// face, and only the lists that named a face that went are searched again) and stores every list
/// that changed through the engine writer.
/// </summary>
public sealed class MatchFacesStageExecutor : IBatchStageExecutor
{
  /// <summary>The most minnex items one pass takes.</summary>
  public const int ItemsPerPass = 2_048;

  private static readonly StageLaneProfile Profile = new(ItemsPerPass, 1);
  private readonly string databasePath;
  private readonly PeopleService people;

  internal MatchFacesStageExecutor(string databasePath, PeopleService people)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.people = people ?? throw new ArgumentNullException(nameof(people));
  }

  public StageId StageId => FaceStageContracts.MatchFacesStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context) => new SweepLane((items, _) =>
  {
    var writes = people.Match(FaceSweeps.MinnexItemIds(databasePath, items));
    var fields = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [FaceStageContracts.FaceNeighborsField.Value] = writes.Count.ToString(CultureInfo.InvariantCulture),
    };
    return command =>
    {
      writes.Apply(command);
      return FaceSweeps.Completed(items, fields, () => people.MatchStored(writes));
    };
  });
}

/// <summary>
/// learn_people: a convergence sweep that learns who each face is across the whole library: owners,
/// suggestions, look-alike set-asides, unknown groups, automatic names, twin sets, average faces and
/// fits. A pass makes a new learning state from the face library and the user's answers, makes it the
/// one the people queries read, and writes what changed through the engine writer, up to
/// <see cref="WritesPerPass"/> rows; the people service writes the rest in its own short
/// transactions. Between passes, answers are learned at once by the people service.
/// </summary>
public sealed class LearnPeopleStageExecutor : IBatchStageExecutor
{
  /// <summary>The most minnex items one pass takes; every pass learns from the whole library.</summary>
  public const int ItemsPerPass = 8_192;

  /// <summary>The most derived rows a pass writes in the engine's write transaction, so a large change never holds the writer for long.</summary>
  public const int WritesPerPass = 20_000;

  private static readonly StageLaneProfile Profile = new(ItemsPerPass, 1);
  private readonly PeopleService people;
  private readonly int writesPerPass;

  internal LearnPeopleStageExecutor(PeopleService people, int writesPerPass = WritesPerPass)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(writesPerPass, 1);
    this.people = people ?? throw new ArgumentNullException(nameof(people));
    this.writesPerPass = writesPerPass;
  }

  public StageId StageId => FaceStageContracts.LearnPeopleStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context) => new SweepLane((items, cancellationToken) =>
  {
    var writes = people.LearnPass(cancellationToken);
    var fields = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [FaceStageContracts.FaceTwinGroupField.Value] = "learned",
      [FaceStageContracts.FaceOwnerField.Value] = "learned",
      [FaceStageContracts.FaceSuggestionField.Value] = "learned",
      [FaceStageContracts.FaceGroupField.Value] = "learned",
    };
    return command =>
    {
      var count = Math.Min(writes.Count, writesPerPass);
      writes.Apply(command, 0, count);
      return FaceSweeps.Completed(items, fields, () => people.Committed(writes, "sweep", count));
    };
  });
}

/// <summary>What the face sweeps share: their lanes and their results.</summary>
internal static class FaceSweeps
{
  /// <summary>The minnex items a pass is about, as they are named now (a merged minnex item by the one it was merged into).</summary>
  public static IReadOnlyCollection<string> MinnexItemIds(string databasePath, IReadOnlyList<PipelineWorkItem> items)
  {
    var ids = new HashSet<string>(StringComparer.Ordinal);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    foreach (var item in items)
    {
      if (!string.IsNullOrWhiteSpace(item.MinnexItemId) && MinnexItems.ResolveId(connection, item.MinnexItemId) is { } id)
      {
        ids.Add(id);
      }
    }

    return ids;
  }

  /// <summary>Every item of the pass completed with the pass's fields; the first result carries the pass's after-commit work.</summary>
  public static IReadOnlyList<StageItemResult> Completed(IReadOnlyList<PipelineWorkItem> items, IReadOnlyDictionary<string, string> fields, Action afterCommit)
  {
    var results = new List<StageItemResult>(items.Count);
    foreach (var item in items)
    {
      results.Add(new StageItemResult(
          item.ItemId,
          new StageExecutionResult(Success: true, OutputFields: fields, MinnexItemId: item.MinnexItemId),
          results.Count == 0 ? afterCommit : null));
    }

    return results;
  }
}

/// <summary>A sweep's lane: a pass over the whole claimed batch, which fails the batch when it throws.</summary>
internal sealed class SweepLane : IStageLane
{
  private readonly Func<IReadOnlyList<PipelineWorkItem>, CancellationToken, StageBatchCommit> pass;

  public SweepLane(Func<IReadOnlyList<PipelineWorkItem>, CancellationToken, StageBatchCommit> pass)
  {
    this.pass = pass;
  }

  public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(items);
    cancellationToken.ThrowIfCancellationRequested();
    return items.Count == 0 ? StageBatch.Results(Array.Empty<StageItemResult>()) : pass(items, cancellationToken);
  }

  public void Dispose()
  {
  }
}
