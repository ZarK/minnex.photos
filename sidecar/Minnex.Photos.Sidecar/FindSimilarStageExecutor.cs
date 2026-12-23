using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Find Similar: brings the library's similarity index up to date with the image embeddings of the
/// current model (<see cref="LibrarySimilarity"/>) and writes the look-alike lists and near-duplicate
/// groups that changed. The index is library-wide and incremental: a pass indexes the new and changed
/// embeddings against every stored one and updates only the lists they enter. When two passes of
/// different jobs overlap, the newer one writes.
/// </summary>
internal sealed class FindSimilarStageExecutor : IBatchStageExecutor
{
  /// <summary>The dimensions whose values look-alikes feed: near-duplicates in quality, and Tidy's piles.</summary>
  public static readonly IReadOnlyList<string> Dimensions = new[] { "quality", "tidy" };

  private static readonly StageLaneProfile Profile = new(4096, 1);
  private readonly string databasePath;
  private readonly ISimilarityEmbeddings embeddings;
  private readonly ILibraryChangeSink? changes;
  private readonly ImportDiscoveryRepository discovery;
  private readonly Func<DateTimeOffset> clock;

  public FindSimilarStageExecutor(string databasePath, ISimilarityEmbeddings embeddings, ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
    this.changes = changes;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discovery = new ImportDiscoveryRepository(databasePath);
  }

  public StageId StageId => CopyStageContracts.FindSimilarStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new SimilarLane(this, context.JobId, CopyStageSupport.ChangeCauseOf(databasePath, context.JobId));
  }

  private sealed class SimilarLane : IStageLane
  {
    private readonly FindSimilarStageExecutor executor;
    private readonly string jobId;
    private readonly LibraryChangeCause cause;

    public SimilarLane(FindSimilarStageExecutor executor, string jobId, LibraryChangeCause cause)
    {
      this.executor = executor;
      this.jobId = jobId;
      this.cause = cause;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();
      var similarity = LibrarySimilarity.For(executor.databasePath);
      IReadOnlyDictionary<string, string> itemOf;
      SimilarityPass pass;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        itemOf = CopyStageSupport.MinnexItemsOf(connection, executor.discovery, jobId, items);
        pass = similarity.Refresh(connection, executor.embeddings, cancellationToken);
      }

      var groups = similarity.GroupsOf(itemOf.Values);
      return command =>
      {
        // A newer pass holds everything this one found and writes it.
        var writes = pass.Version == similarity.LatestVersion;
        if (writes)
        {
          SimilarItemsStore.Write(command, pass, MinnexItems.FormatTimestamp(executor.clock()));
        }

        var results = new List<StageItemResult>(items.Count);
        foreach (var item in items)
        {
          if (!itemOf.TryGetValue(item.ItemId, out var minnexItemId))
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(false, ErrorMessage: CopyStageSupport.NoMinnexItemMessage)));
            continue;
          }

          var indexed = pass.Indexed.Contains(minnexItemId);
          results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(
              Success: true,
              OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
              {
                // Without an embedding of the current model the item has no look-alikes: its state is "none".
                [CopyStageContracts.SimilarItemsField.Value] = indexed ? minnexItemId : "none",
                [CopyStageContracts.NearDuplicateGroupField.Value] = groups.TryGetValue(minnexItemId, out var group)
                    ? group.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : "none",
              },
              MinnexItemId: minnexItemId)));
        }

        if (writes && results.Count > 0)
        {
          var changed = pass.Upserts.Select(row => row.MinnexItemId).Concat(pass.Deletes).ToArray();
          results[0] = results[0] with
          {
            AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, () =>
            {
              similarity.MarkWritten(pass);
              if (changed.Length > 0)
              {
                executor.changes?.Publish(new LibraryChange(changed, cause, Dimensions));
              }
            }),
          };
        }

        return results;
      };
    }

    public void Dispose()
    {
    }
  }
}
