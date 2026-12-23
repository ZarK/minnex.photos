using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>Writes what copy sweeps decided about pairs of file copies (<c>copy_pair_decisions</c>).</summary>
internal static class CopyPairDecisionStore
{
  public static void Upsert(SqliteCommand command, IEnumerable<CopyPairDecision> decisions, IReadOnlyDictionary<string, SweepFile> files, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO copy_pair_decisions (
            file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, source, score, method, score_version,
            outcome, signal, compared, decided_at)
        VALUES ($a, $b, $revisionA, $revisionB, $source, $score, $method, $version, $outcome, $signal, $compared, $now)
        ON CONFLICT (file_copy_a_id, file_copy_b_id) DO UPDATE SET
            revision_a_id = excluded.revision_a_id, revision_b_id = excluded.revision_b_id, source = excluded.source,
            score = excluded.score, method = excluded.method, score_version = excluded.score_version,
            outcome = excluded.outcome, signal = excluded.signal, compared = excluded.compared, decided_at = excluded.decided_at;
        """;
    var a = Add(command, "$a");
    var b = Add(command, "$b");
    var revisionA = Add(command, "$revisionA");
    var revisionB = Add(command, "$revisionB");
    var source = Add(command, "$source");
    var score = Add(command, "$score");
    var method = Add(command, "$method");
    var version = Add(command, "$version");
    var outcome = Add(command, "$outcome");
    var signal = Add(command, "$signal");
    var compared = Add(command, "$compared");
    command.Parameters.AddWithValue("$now", now);
    foreach (var decision in decisions)
    {
      if (!files.TryGetValue(decision.First, out var first) || !files.TryGetValue(decision.Second, out var second) || first.RevisionId is null || second.RevisionId is null)
      {
        continue;
      }

      a.Value = decision.First;
      b.Value = decision.Second;
      revisionA.Value = first.RevisionId;
      revisionB.Value = second.RevisionId;
      source.Value = decision.Source is { } found ? CopySweep.SourceName(found) : DBNull.Value;
      score.Value = decision.Score is { } value ? value : DBNull.Value;
      method.Value = decision.Score is null ? DBNull.Value : "direct";
      version.Value = decision.Score is null ? DBNull.Value : SameShotScore.Version;
      outcome.Value = decision.Outcome == CopyPairOutcome.Joined ? "joined" : "refused";
      signal.Value = CopySweep.SignalName(decision.Signal);
      compared.Value = decision.Compared ? 1 : 0;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>
  /// Records the pairs that joined: a Live Photo or a RAW pair, decided by its recorded capture data, or an original and
  /// its edited version, decided by explicit metadata.
  /// </summary>
  public static void UpsertPairs(SqliteCommand command, IEnumerable<CapturePair> pairs, IReadOnlyDictionary<string, SweepFile> files, string now)
  {
    foreach (var pair in pairs)
    {
      var (first, second) = string.CompareOrdinal(pair.Still, pair.Partner) < 0 ? (pair.Still, pair.Partner) : (pair.Partner, pair.Still);
      FusionStore.Execute(
          command,
          """
          INSERT INTO copy_pair_decisions (file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, source, outcome, signal, compared, decided_at)
          VALUES ($a, $b, $revisionA, $revisionB, $source, 'joined', $signal, 0, $now)
          ON CONFLICT (file_copy_a_id, file_copy_b_id) DO UPDATE SET
              revision_a_id = excluded.revision_a_id, revision_b_id = excluded.revision_b_id, source = excluded.source,
              score = NULL, method = NULL, score_version = NULL, outcome = excluded.outcome, signal = excluded.signal,
              compared = excluded.compared, decided_at = excluded.decided_at;
          """,
          ("$a", first),
          ("$b", second),
          ("$revisionA", files[first].RevisionId),
          ("$revisionB", files[second].RevisionId),
          ("$source", pair.Kind == CapturePairKind.EditedVersion ? "explicit_metadata" : "capture_pair"),
          ("$signal", CopySweep.PairSignal(pair.Kind)),
          ("$now", now));
    }
  }

  private static SqliteParameter Add(SqliteCommand command, string name)
  {
    var parameter = command.CreateParameter();
    parameter.ParameterName = name;
    command.Parameters.Add(parameter);
    return parameter;
  }
}

/// <summary>
/// Detect Duplicates: the file copies of the work items against the whole library, as one copy
/// sweep per batch (<see cref="CopySweep"/>). The pixel test runs on the engine's CPU budget, taking
/// only the permits no other lane waits for. The commit merges the minnex items of each group (the
/// older id survives, the user intent of both joins and the faces of the merged files fold into
/// the faces it shows), records every pair's decision, the capture roles of Live Photos and RAW
/// pairs and the statements of explicit metadata that a file copy is an original or an edited
/// version, and marks the file copies swept; once committed, it asks for the survivors' face owners
/// to be learnt again. A group whose file copies moved, or that a user split, since the sweep read
/// it is not written; its items run again, as they do while the dHash index of a library made before
/// it is still being filled.
/// </summary>
internal sealed class DetectDuplicatesStageExecutor : IBatchStageExecutor
{
  /// <summary>The dimensions whose values a merge changes.</summary>
  public static readonly IReadOnlyList<string> Dimensions = new[] { "detail", "file", "tidy" };

  private static readonly StageLaneProfile Profile = new(4096, 1);
  private readonly string databasePath;
  private readonly MinnexItemService minnexItems;
  private readonly IFileCopyCaptureSource captures;
  private readonly ILibraryChangeSink? changes;
  private readonly EngineDerivationRequests? derivations;
  private readonly ImportDiscoveryRepository discovery;
  private readonly Func<DateTimeOffset> clock;

  public DetectDuplicatesStageExecutor(
      string databasePath,
      MinnexItemService minnexItems,
      IFileCopyCaptureSource captures,
      ILibraryChangeSink? changes = null,
      Func<DateTimeOffset>? utcNow = null,
      EngineDerivationRequests? derivations = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.minnexItems = minnexItems ?? throw new ArgumentNullException(nameof(minnexItems));
    this.captures = captures ?? throw new ArgumentNullException(nameof(captures));
    this.changes = changes;
    this.derivations = derivations;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discovery = new ImportDiscoveryRepository(databasePath);
  }

  public StageId StageId => CopyStageContracts.DetectDuplicatesStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    CopyThresholds thresholds;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      thresholds = CopyThresholds.Read(connection);
    }

    return new DuplicatesLane(this, context, CopyStageSupport.ChangeCauseOf(databasePath, context.JobId), thresholds);
  }

  private sealed class DuplicatesLane : IStageLane
  {
    private readonly DetectDuplicatesStageExecutor executor;
    private readonly StageLaneContext context;
    private readonly LibraryChangeCause cause;
    private readonly CopyThresholds thresholds;
    private bool warnedHighThreshold;

    public DuplicatesLane(DetectDuplicatesStageExecutor executor, StageLaneContext context, LibraryChangeCause cause, CopyThresholds thresholds)
    {
      this.executor = executor;
      this.context = context;
      this.cause = cause;
      this.thresholds = thresholds;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();
      if (thresholds.PerceptualHamming <= CopyCandidates.IndexDhashDistance && !DhashSegmentStore.AwaitFilled(executor.databasePath, cancellationToken))
      {
        // The dHash index does not hold the library's photos yet: a sweep now would mark its files swept without
        // them, so its items wait for the index.
        return StageBatch.Results(Array.Empty<StageItemResult>());
      }

      IReadOnlyDictionary<string, string> itemOf;
      Dictionary<string, IReadOnlyList<string>> copiesOfItem;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        itemOf = CopyStageSupport.MinnexItemsOf(connection, executor.discovery, context.JobId, items);
        var files = CopyStageSupport.FilesOf(connection, executor.discovery, context.JobId, items);

        // A work item names its file copy; one seeded by a minnex item stands for all of its file copies.
        copiesOfItem = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
          if (files.TryGetValue(item.ItemId, out var file))
          {
            copiesOfItem[item.ItemId] = new[] { file.FileCopyId };
          }
          else if (itemOf.TryGetValue(item.ItemId, out var minnexItemId))
          {
            copiesOfItem[item.ItemId] = CopySweepStore.CopiesOf(connection, new[] { minnexItemId });
          }
        }
      }

      var sweep = CopySweep.Run(executor.databasePath, copiesOfItem.Values.SelectMany(ids => ids).Distinct(StringComparer.Ordinal).ToArray(), executor.captures, context.CpuPermits, cancellationToken, thresholds: thresholds);

      return command =>
      {
        var now = MinnexItems.FormatTimestamp(executor.clock());
        var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
        if (!StillAsRead(connection, command.Transaction, sweep))
        {
          // File copies moved or a user split a pair since the sweep read them: nothing is written, all run again.
          return Array.Empty<StageItemResult>();
        }

        var merged = new List<string>();
        var survivors = new List<string>();
        var merges = 0;
        var shownBefore = CopyStageSupport.ShownRevisions(command, sweep.Components.SelectMany(component => component).Select(id => sweep.Files[id].MinnexItemId));
        foreach (var component in sweep.Components)
        {
          var minnexItemIds = component.Select(id => sweep.Files[id].MinnexItemId).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
          var survivor = minnexItemIds[0];
          foreach (var other in minnexItemIds.Skip(1))
          {
            if (executor.minnexItems.Merge(command, survivor, other, "copy_detection", now) is { } kept)
            {
              merges++;
              survivor = kept;
            }
          }

          // The retired ids are published too, so the index drops them.
          merged.AddRange(minnexItemIds);
          survivors.Add(survivor);
        }

        CopyPairDecisionStore.Upsert(command, sweep.Decisions, sweep.Files, now);
        var joinedPairs = sweep.Pairs.Where(pair => SameItem(connection, command.Transaction, pair.Still, pair.Partner)).ToArray();
        CopyPairDecisionStore.UpsertPairs(command, joinedPairs, sweep.Files, now);
        foreach (var pair in joinedPairs.Where(pair => pair.Kind != CapturePairKind.EditedVersion))
        {
          var (stillRole, partnerRole) = pair.Kind == CapturePairKind.LivePhoto ? ("still", "motion_clip") : ("processed_still", "raw_source");
          FusionStore.Execute(command, "UPDATE file_copies SET capture_role = $role WHERE id = $id;", ("$role", stillRole), ("$id", pair.Still));
          FusionStore.Execute(command, "UPDATE file_copies SET capture_role = $role WHERE id = $id;", ("$role", partnerRole), ("$id", pair.Partner));
        }

        VersionStatements.Upsert(command, sweep.Swept.Select(swept => swept.FileCopyId).ToArray(), sweep.Statements, now);
        CopyFileFactsStore.Upsert(command, sweep.NewFacts, now);
        CopyFileFactsStore.MarkSwept(command, sweep.Swept);
        SubtaskCounts.Add(command, context.SubtaskId, sweep.Counts.Append(new SubtaskCount("merges", string.Empty, merges)));

        var results = new List<StageItemResult>(items.Count);
        var decided = new List<string>(items.Count + merged.Count);
        foreach (var item in items)
        {
          if (!itemOf.TryGetValue(item.ItemId, out var minnexItemId) || MinnexItems.ResolveId(connection, minnexItemId, command.Transaction) is not { } current)
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(false, ErrorMessage: CopyStageSupport.NoMinnexItemMessage)));
            continue;
          }

          decided.Add(current);
          results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(
              Success: true,
              OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
              {
                [CopyStageContracts.FileCopyMembershipField.Value] = current,
              },
              MinnexItemId: current)));
        }

        decided.AddRange(merged);
        if (decided.Count > 0 && executor.changes is { } sink && results.Count > 0)
        {
          // Single items wait out of sight until copy detection finishes, so every decided item is published; merges
          // also refresh copy counts and file details on the surviving photos.
          var changed = decided.Distinct(StringComparer.Ordinal).ToArray();
          var dimensions = merges > 0 ? Dimensions : null;
          results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, () => sink.Publish(new LibraryChange(changed, cause, dimensions))) };
        }

        // A survivor that shows another revision now makes its pixel products again.
        CopyStageSupport.RequestPixelProducts(command, context.JobId, results, executor.derivations, shownBefore, CopyStageSupport.ShownRevisions(command, survivors));

        // The faces of the merged files folded into the faces each survivor shows: their owners are learnt again.
        var faced = CopyStageSupport.WithFaces(command, survivors);
        if (faced.Count > 0 && executor.derivations is { } requests && results.Count > 0)
        {
          var requested = requests.Save(command, EngineDerivationRequests.FoldedFaces, faced, EngineReason.OfJob(command, context.JobId, EngineDerivationRequests.FoldedFaces));
          results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, requested) };
        }

        if (thresholds.PerceptualHamming > CopyCandidates.IndexDhashDistance && !warnedHighThreshold && results.Count > 0)
        {
          var warning = new StageExecutionWarning(CopyThresholds.HighHammingThresholdWarning, CopyThresholds.HighHammingThresholdMessage(thresholds.PerceptualHamming));
          results[0] = results[0] with
          {
            Result = results[0].Result with
            {
              Warnings = results[0].Result.Warnings is { Count: > 0 } existing ? existing.Append(warning).ToArray() : new[] { warning },
            },
          };
          warnedHighThreshold = true;
        }

        return results;
      };
    }

    public void Dispose()
    {
    }

    /// <summary>
    /// Whether every file copy of the groups to join is still in the minnex item the sweep read, those
    /// minnex items are not deleted, and no "not the same photo" joins two of their file copies.
    /// </summary>
    private static bool StillAsRead(SqliteConnection connection, SqliteTransaction? transaction, CopySweepResult sweep)
    {
      var ids = sweep.Components.SelectMany(component => component).Concat(sweep.Swept.Select(swept => swept.FileCopyId)).Distinct(StringComparer.Ordinal).ToArray();
      if (ids.Length == 0)
      {
        return true;
      }

      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = """
          SELECT c.id, c.minnex_item_id, m.state, c.active_revision_id
          FROM file_copies AS c JOIN minnex_items AS m ON m.id = c.minnex_item_id
          WHERE c.id IN (SELECT value FROM json_each($ids));
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
      var current = new Dictionary<string, (string Item, string State, string? Revision)>(StringComparer.Ordinal);
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          current[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
        }
      }

      foreach (var id in ids)
      {
        if (!current.TryGetValue(id, out var now) || now.Item != sweep.Files[id].MinnexItemId || now.State != "active" || now.Revision != sweep.Files[id].RevisionId)
        {
          return false;
        }
      }

      command.Parameters.Clear();
      command.CommandText = """
          SELECT COUNT(*) FROM file_copy_pair_decisions
          WHERE decision = 'not_same_photo'
            AND file_copy_a_id IN (SELECT value FROM json_each($ids)) AND file_copy_b_id IN (SELECT value FROM json_each($ids));
          """;
      foreach (var component in sweep.Components)
      {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(component));
        if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0)
        {
          return false;
        }
      }

      return true;
    }

    private static bool SameItem(SqliteConnection connection, SqliteTransaction? transaction, string first, string second)
    {
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = "SELECT COUNT(DISTINCT minnex_item_id) FROM file_copies WHERE id IN ($first, $second);";
      command.Parameters.AddWithValue("$first", first);
      command.Parameters.AddWithValue("$second", second);
      return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }
  }
}
