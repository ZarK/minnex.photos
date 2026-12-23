using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// assess_sensitivity: each minnex item's assessment at every level from its stored readings, the
/// detector's reading, the face state and the user's override, with the state and the veil under the
/// library's settings. It reads nothing but stored values, so the whole assessment runs in the batch's
/// write, which also keeps it from racing an override written meanwhile. An item that cannot be
/// assessed yet completes with its reason; it is never drawn as a picture until it is assessed.
/// </summary>
public sealed class AssessSensitivityStageExecutor : IBatchStageExecutor
{
  public const int ItemsPerBatch = 64;

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, int.MaxValue);

  private readonly string databasePath;
  private readonly SensitivityDerivation derivation;
  private readonly AiChangePublisher changes;

  internal AssessSensitivityStageExecutor(string databasePath, SensitivityDerivation derivation, AiChangePublisher? changes = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.derivation = derivation ?? throw new ArgumentNullException(nameof(derivation));
    this.changes = changes ?? AiChangePublisher.None;
  }

  public StageId StageId => AiStages.AssessSensitivityStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var standIn = Stories.FindTripsStageExecutor.SeedsStandForTheLibrary(context.JobParams);
    return new AiBatchLane((items, cancellationToken) => Execute(items, standIn, cancellationToken));
  }

  /// <param name="standIn">The item stands for the library, for a change of the settings: only the settings are brought to every stored state.</param>
  private StageBatchCommit Execute(IReadOnlyList<PipelineWorkItem> items, bool standIn, CancellationToken cancellationToken)
  {
    var (blocked, resolved) = AiItemResolution.Resolve(databasePath, items);
    cancellationToken.ThrowIfCancellationRequested();
    return command =>
    {
      var derived = derivation.Derive(command, standIn ? Array.Empty<string>() : resolved.Select(entry => entry.MinnexItemId).ToArray());
      var rows = ItemSensitivityRow.Find(command.Connection!, resolved.Select(entry => entry.MinnexItemId).ToArray(), command.Transaction);
      var results = blocked.Concat(resolved.Select(entry => new StageItemResult(entry.Item.ItemId, rows.TryGetValue(entry.MinnexItemId, out var row)
          ? AiResults.Completed(entry.MinnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
          {
            [AiStages.SensitivityStateField.Value] = row.State ?? $"not_assessed:{row.NotAssessedReason}",
          })
          : AiResults.Blocked(AiResults.MissingMinnexItemReason)))).ToArray();
      return AiResults.WithAfterCommit(results, derived.Any ? () => changes.Publish(derived, LibraryChangeCause.Import) : null);
    };
  }
}

/// <summary>
/// score_items: each minnex item's pick score from its stored readings and effective sensitive state.
/// It runs in the batch's write, after bringing the stored states to the library's settings.
/// </summary>
public sealed class ScoreItemsStageExecutor : IBatchStageExecutor
{
  public const int ItemsPerBatch = 64;

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, int.MaxValue);

  private readonly string databasePath;
  private readonly SensitivityDerivation derivation;
  private readonly PickScoreDerivation pickScores;
  private readonly AiChangePublisher changes;

  internal ScoreItemsStageExecutor(string databasePath, SensitivityDerivation derivation, PickScoreDerivation pickScores, AiChangePublisher? changes = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.derivation = derivation ?? throw new ArgumentNullException(nameof(derivation));
    this.pickScores = pickScores ?? throw new ArgumentNullException(nameof(pickScores));
    this.changes = changes ?? AiChangePublisher.None;
  }

  public StageId StageId => AiStages.ScoreItemsStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new AiBatchLane(Execute);
  }

  private StageBatchCommit Execute(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    var (blocked, resolved) = AiItemResolution.Resolve(databasePath, items);
    cancellationToken.ThrowIfCancellationRequested();
    return command =>
    {
      var ids = resolved.Select(entry => entry.MinnexItemId).ToArray();
      var settings = derivation.ApplySettings(command);
      var scored = pickScores.Refresh(command, ids);
      var scores = ReadScores(command, ids);
      var results = blocked.Concat(resolved.Select(entry => new StageItemResult(entry.Item.ItemId, scores.TryGetValue(entry.MinnexItemId, out var score)
          ? AiResults.Completed(entry.MinnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
          {
            [AiStages.PickScoreField.Value] = score.ToString("R", CultureInfo.InvariantCulture),
          })
          : AiResults.Blocked(AiResults.MissingMinnexItemReason)))).ToArray();
      var derived = settings.With(new SensitivityChanges(Array.Empty<string>(), scored, false));
      return AiResults.WithAfterCommit(results, derived.Any ? () => changes.Publish(derived, LibraryChangeCause.Import) : null);
    };
  }

  private static Dictionary<string, double> ReadScores(SqliteCommand command, IReadOnlyCollection<string> ids)
  {
    var scores = new Dictionary<string, double>(StringComparer.Ordinal);
    ImageReadingStore.ReadByIds(command.Connection!, command.Transaction, "SELECT minnex_item_id, pick_score FROM pick_scores WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", ids, reader =>
        scores[reader.GetString(0)] = reader.GetDouble(1));
    return scores;
  }
}

/// <summary>The work items of a batch resolved to the minnex items they name now.</summary>
internal static class AiItemResolution
{
  /// <summary>The blocked results of work items without a minnex item, and the others with their current minnex item id.</summary>
  public static (List<StageItemResult> Blocked, List<(PipelineWorkItem Item, string MinnexItemId)> Resolved) Resolve(string databasePath, IReadOnlyList<PipelineWorkItem> items)
  {
    var blocked = new List<StageItemResult>();
    var resolved = new List<(PipelineWorkItem Item, string MinnexItemId)>();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    foreach (var item in items)
    {
      var id = item.MinnexItemId is null ? null : MinnexItems.ResolveId(connection, item.MinnexItemId);
      if (id is null)
      {
        blocked.Add(new StageItemResult(item.ItemId, AiResults.Blocked(AiResults.MissingMinnexItemReason)));
      }
      else
      {
        resolved.Add((item, id));
      }
    }

    return (blocked, resolved);
  }
}
