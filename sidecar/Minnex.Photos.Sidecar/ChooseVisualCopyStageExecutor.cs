using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Choose Visual Copy: updates which file copy shows each minnex item after the user chose another (or undid that
/// choice) without merging any values again or running look-alike time lending. Reads outside the write and commits in
/// the engine's write transaction; an item changed in between is run again.
/// </summary>
internal sealed class ChooseVisualCopyStageExecutor : IBatchStageExecutor
{
  /// <summary>The dimensions whose values a new visual copy feeds.</summary>
  public static readonly IReadOnlyList<string> Dimensions = new[] { "file", "detail", "tidy" };

  private static readonly StageLaneProfile Profile = new(512, 1);
  private readonly string databasePath;
  private readonly MinnexItemService minnexItems;
  private readonly ILibraryChangeSink? changes;
  private readonly EngineDerivationRequests? derivations;
  private readonly ImportDiscoveryRepository discovery;
  private readonly Func<DateTimeOffset> clock;

  public ChooseVisualCopyStageExecutor(
      string databasePath,
      MinnexItemService minnexItems,
      ILibraryChangeSink? changes = null,
      Func<DateTimeOffset>? utcNow = null,
      EngineDerivationRequests? derivations = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.minnexItems = minnexItems ?? throw new ArgumentNullException(nameof(minnexItems));
    this.changes = changes;
    this.derivations = derivations;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discovery = new ImportDiscoveryRepository(databasePath);
  }

  public StageId StageId => CopyStageContracts.ChooseVisualCopyStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new ChooseLane(this, context.JobId, CopyStageSupport.ChangeCauseOf(databasePath, context.JobId));
  }

  private sealed class ChooseLane : IStageLane
  {
    private readonly ChooseVisualCopyStageExecutor executor;
    private readonly string jobId;
    private readonly LibraryChangeCause cause;

    public ChooseLane(ChooseVisualCopyStageExecutor executor, string jobId, LibraryChangeCause cause)
    {
      this.executor = executor;
      this.jobId = jobId;
      this.cause = cause;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();
      IReadOnlyDictionary<string, string> itemOf;
      string[] ids;
      Dictionary<string, IReadOnlyList<FusionCopy>> copiesWithFacts;
      Dictionary<string, CanonicalCopyChoice> choices;
      Dictionary<string, string> versions;
      Dictionary<string, string> currentCanonical;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        itemOf = CopyStageSupport.MinnexItemsOf(connection, executor.discovery, jobId, items);
        var active = CopyStageSupport.ActiveItems(connection, itemOf.Values);
        var copies = active.Count > 0 ? FusionStore.ReadCopies(connection, active) : new Dictionary<string, List<FusionCopy>>(StringComparer.Ordinal);
        ids = active.Where(copies.ContainsKey).ToArray();
        copiesWithFacts = new Dictionary<string, IReadOnlyList<FusionCopy>>(ids.Length, StringComparer.Ordinal);
        choices = new Dictionary<string, CanonicalCopyChoice>(ids.Length, StringComparer.Ordinal);
        if (ids.Length > 0)
        {
          var intents = FusionStore.ReadIntents(connection, ids);
          var facts = CopyFileFactsStore.Read(connection, ids.SelectMany(id => copies[id]).Select(copy => copy.FileCopyId));
          var weights = VisualCopyWeights.Read(connection);
          foreach (var id in ids)
          {
            cancellationToken.ThrowIfCancellationRequested();
            var withFacts = copies[id]
                .Select(copy => facts.TryGetValue(copy.FileCopyId, out var fact) && fact.RevisionId == copy.RevisionId ? copy with { Facts = fact } : copy)
                .ToArray();
            copiesWithFacts[id] = withFacts;
            choices[id] = MinnexItemFusion.ChooseCanonical(withFacts, intents[id], weights);
          }

          versions = FusionStore.ReadVersions(connection, ids);
          currentCanonical = versions.ToDictionary(pair => pair.Key, pair => pair.Value[(pair.Value.LastIndexOf('#') + 1)..], StringComparer.Ordinal);
        }
        else
        {
          versions = new Dictionary<string, string>(StringComparer.Ordinal);
          currentCanonical = new Dictionary<string, string>(StringComparer.Ordinal);
        }
      }

      return command =>
      {
        var now = MinnexItems.FormatTimestamp(executor.clock());
        HashSet<string> current;
        if (ids.Length > 0)
        {
          var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
          var currentVersions = FusionStore.ReadVersions(connection, ids, command.Transaction);
          current = ids
              .Where(id => currentVersions.TryGetValue(id, out var version) && version == versions[id])
              .ToHashSet(StringComparer.Ordinal);
        }
        else
        {
          current = new HashSet<string>(StringComparer.Ordinal);
        }

        var shownBefore = current.Count > 0
            ? CopyStageSupport.ShownRevisions(command, current)
            : new Dictionary<string, string?>(StringComparer.Ordinal);
        var changed = new List<string>();
        foreach (var id in ids)
        {
          if (!current.Contains(id))
          {
            continue;
          }

          if (FusionStore.WriteShown(command, executor.minnexItems, id, choices[id], copiesWithFacts[id], currentCanonical[id], now))
          {
            changed.Add(id);
          }
        }

        var results = new List<StageItemResult>(items.Count);
        foreach (var item in items)
        {
          if (!itemOf.TryGetValue(item.ItemId, out var minnexItemId))
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(false, ErrorMessage: CopyStageSupport.NoMinnexItemMessage)));
            continue;
          }

          if (choices.ContainsKey(minnexItemId) && !current.Contains(minnexItemId))
          {
            // Changed since the pass read it: no result, so the engine runs it again.
            continue;
          }

          var visualCopyId = choices.TryGetValue(minnexItemId, out var choice) ? choice.CanonicalFileCopyId : minnexItemId;
          results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(
              Success: true,
              OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
              {
                [CopyStageContracts.VisualCopyField.Value] = visualCopyId,
              },
              MinnexItemId: minnexItemId)));
        }

        if (changed.Count > 0 && executor.changes is { } sink && results.Count > 0)
        {
          var first = results[0];
          results[0] = first with { AfterCommit = CopyStageSupport.Then(first.AfterCommit, () => sink.Publish(new LibraryChange(changed, cause, Dimensions))) };
        }

        if (current.Count > 0)
        {
          CopyStageSupport.RequestPixelProducts(command, jobId, results, executor.derivations, shownBefore, CopyStageSupport.ShownRevisions(command, current));
        }

        return results;
      };
    }

    public void Dispose()
    {
    }
  }
}
