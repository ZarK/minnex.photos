using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// update_statistics: the convergence sweep of the library's reference statistics that keyword and
/// tag z-scores and the appeal and sharpness percentiles are measured against. Until the library has
/// a snapshot of its own, items are read against the prior the product carries for the model, so no
/// item waits for this sweep. The library's first snapshot replaces the prior once the library has
/// 1,000 read items and the fast path has read 10,000 items or every item of an import (without a
/// prior, from the first item on); a new one is made when the library has grown
/// by 10% or by 10,000 items, or when the vocabularies or the sensitive policy changed. After a new
/// snapshot the sweep checks every reading against it, a bounded number per pass, and writes again
/// the readings whose keyword or tag decisions change (and any made without statistics, which get
/// their keywords and tags), assesses those items again and refreshes the pick scores the new
/// percentiles move. A pass that leaves readings to check returns its items to the queue, so the
/// engine runs the next pass; the sweep has no scheduler of its own.
/// </summary>
public sealed class UpdateStatisticsStageExecutor : IBatchStageExecutor
{
  /// <summary>
  /// The items one pass claims. The engine starts a pass when this many new items are ready or the
  /// stages before the sweep are done (its convergence threshold for this stage), so a pass either
  /// sees 10,000 more items or the end of an import.
  /// </summary>
  public const int ItemsPerPass = (int)ReferenceStatisticsSchedule.FirstSnapshotItems;

  /// <summary>The readings one pass checks against a new snapshot; it bounds the pass's write.</summary>
  public const int ReadingsPerPass = 4_096;

  private const int ReadingBatch = 64;
  private const int SampleBatch = 1_024;

  private static readonly StageLaneProfile Profile = new(ItemsPerPass, MaxLanes: 1);

  private readonly string databasePath;
  private readonly IImageReadingSetupSource setups;
  private readonly ImageReadingVocabularies vocabularies;
  private readonly ReferenceStatisticsStore statistics;
  private readonly SensitivityDerivation sensitivity;
  private readonly PickScoreDerivation pickScores;
  private readonly AiChangePublisher changes;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly int parallelism;
  private readonly int readingsPerPass;
  private readonly object passGate = new();
  private readonly ConcurrentQueue<Action> deferredPublications = new();

  /// <param name="parallelism">Threads that sum the statistics and read the readings again; half the processors by default, at most 8.</param>
  internal UpdateStatisticsStageExecutor(
      string databasePath,
      IImageReadingSetupSource setups,
      ImageReadingVocabularies vocabularies,
      ReferenceStatisticsStore statistics,
      SensitivityDerivation sensitivity,
      PickScoreDerivation pickScores,
      AiChangePublisher? changes = null,
      Func<DateTimeOffset>? utcNow = null,
      int? parallelism = null,
      int readingsPerPass = ReadingsPerPass)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.setups = setups ?? throw new ArgumentNullException(nameof(setups));
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
    this.statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
    this.sensitivity = sensitivity ?? throw new ArgumentNullException(nameof(sensitivity));
    this.pickScores = pickScores ?? throw new ArgumentNullException(nameof(pickScores));
    this.changes = changes ?? AiChangePublisher.None;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.parallelism = Math.Max(1, parallelism ?? Math.Min(8, Environment.ProcessorCount / 2));
    this.readingsPerPass = Math.Max(1, readingsPerPass);
  }

  public StageId StageId => AiStages.UpdateStatisticsStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new AiBatchLane((items, token) => Execute(context.JobId, items, token));
  }

  private StageBatchCommit Execute(string jobId, IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    // The setup is taken without waiting for the tag vectors: a pass that makes no snapshot and checks
    // no readings does not use them, so its items complete at once against the current statistics.
    ImageReadingSetup setup;
    try
    {
      setup = setups.Get(cancellationToken);
    }
    catch (ModelUnavailableException ex)
    {
      return Blocked(items, ex);
    }

    lock (passGate)
    {
      if (Pass(jobId, items, setup, cancellationToken, deferWithoutTags: true) is { } commit)
      {
        return commit;
      }
    }

    // The pass makes a snapshot or checks readings, which needs the tag vectors: it waits for them
    // outside the gate, so the passes of other jobs are not held behind the wait.
    try
    {
      setup = setups.GetWithTags(cancellationToken);
    }
    catch (ModelUnavailableException ex)
    {
      return Blocked(items, ex);
    }

    lock (passGate)
    {
      return Pass(jobId, items, setup, cancellationToken, deferWithoutTags: false)!;
    }
  }

  private static StageBatchCommit Blocked(IReadOnlyList<PipelineWorkItem> items, ModelUnavailableException ex) =>
      StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, AiResults.Blocked(AiResults.ImageModelReason(ex)))).ToArray());

  /// <param name="deferWithoutTags">
  /// Whether the pass returns null, having done nothing, when it would make a snapshot or check readings
  /// while the installed tag vocabulary has no label vectors in the setup yet.
  /// </param>
  private StageBatchCommit? Pass(string jobId, IReadOnlyList<PipelineWorkItem> items, ImageReadingSetup setup, CancellationToken cancellationToken, bool deferWithoutTags)
  {
    CurrentStatistics? current;
    ReferenceStatisticsSnapshot? created = null;
    Chunk? chunk = null;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      current = statistics.Current(connection, setup.ModelId);
      var itemsRead = CountRead(connection, setup.ModelId);

      // The prior stands in for the library's first snapshot until the library has enough read items.
      // A stored snapshot is compared with the installed tag vocabulary, not with the setup's tags,
      // which are missing while their vectors are prepared.
      var due = current is null
          ? ReferenceStatisticsSchedule.IsFirstSnapshotDue(itemsRead, UpstreamDone(connection, jobId))
          : current.Prior
          ? ReferenceStatisticsSchedule.IsPriorReplacementDue(itemsRead, UpstreamDone(connection, jobId))
          : ReferenceStatisticsSchedule.IsRenewalDue(current.Snapshot.ItemCount, itemsRead)
            || IsShrinkDue(current.Snapshot.ItemCount, itemsRead)
            || current.Snapshot.VocabularyId != setup.VocabularyId
            || current.Snapshot.TagVocabularyId != vocabularies.Tags?.Id
            || current.PolicyId != setup.PolicyId;
      var rederiving = due || current?.RederivedThrough is not null;
      if (deferWithoutTags && rederiving && setup.Tags is null && vocabularies.Tags is not null)
      {
        return null;
      }

      if (due)
      {
        created = Compute(connection, setup, cancellationToken);
      }

      var target = created ?? current?.Snapshot;
      var from = created is not null ? 0 : current?.RederivedThrough;
      if (target is not null && from is { } after)
      {
        chunk = Rederive(connection, setup, target, after, cancellationToken);
      }
    }

    var seenId = current?.Snapshot.Id;
    var targetId = (created ?? current?.Snapshot)?.Id;
    var completed = items.Select(item => new StageItemResult(item.ItemId, new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>(StringComparer.Ordinal) { [AiStages.ReferenceStatisticsField.Value] = targetId ?? "none" }))).ToArray();
    var now = ReferenceStatisticsStore.Format(utcNow());
    return command =>
    {
      // Another pass stored a snapshot since this one read the current one: this pass's work is
      // dropped and its items return to the queue, so the next pass starts from that snapshot.
      if (statistics.CurrentId(command, setup.ModelId) != seenId)
      {
        return Array.Empty<StageItemResult>();
      }

      if (created is not null)
      {
        ReferenceStatisticsStore.Insert(command, created, setup.PolicyId, now);
      }

      var derived = SensitivityChanges.None;
      var rewritten = Array.Empty<string>();
      var finished = true;
      if (chunk is not null)
      {
        // A reading that read_image wrote again after this pass read it (another revision, or another
        // snapshot) is left as it is, and the next pass checks again from just before it.
        var (moved, gone) = Changed(command, chunk.Checked);
        var kept = chunk.Rewrites.Where(rewrite => !moved.Contains(rewrite.MinnexItemId) && !gone.Contains(rewrite.MinnexItemId)).ToArray();
        foreach (var rewrite in kept)
        {
          ImageReadingStore.UpsertReading(command, rewrite.MinnexItemId, rewrite.SourceRevisionId, rewrite.Reading, vocabularies, ReadImageStageExecutor.StageVersion, now);
        }

        rewritten = kept.Select(rewrite => rewrite.MinnexItemId).ToArray();
        derived = sensitivity.Derive(command, rewritten);
        var others = chunk.Checked.Select(reading => reading.MinnexItemId)
            .Where(id => !moved.Contains(id) && !gone.Contains(id))
            .Except(rewritten, StringComparer.Ordinal)
            .ToArray();
        derived = derived.With(new SensitivityChanges(Array.Empty<string>(), pickScores.Refresh(command, others), false));
        var next = moved.Count > 0
            ? chunk.Checked.Where(reading => moved.Contains(reading.MinnexItemId)).Min(reading => reading.RowId) - 1
            : chunk.Next;
        ReferenceStatisticsStore.SetRederivedThrough(command, targetId!, next, now);
        finished = next is null;
      }

      Action? publish = created is null && rewritten.Length == 0 && !derived.Any
          ? null
          : () =>
          {
            if (created is not null)
            {
              // Percentiles are read from the snapshot, so every item's quality rows can move.
              changes.PublishLibrary(LibraryChangeCause.Sweep, AiDimensions.Quality);
            }

            changes.Publish(rewritten, LibraryChangeCause.Sweep, AiDimensions.Ai, AiDimensions.Content, AiDimensions.Quality);
            changes.Publish(derived, LibraryChangeCause.Sweep);
          };

      if (!finished)
      {
        // Readings are left to check: no result returns every item to the queue and the engine runs
        // the next pass. What this pass changed is published after the commit of a later pass.
        if (publish is not null)
        {
          deferredPublications.Enqueue(publish);
        }

        return Array.Empty<StageItemResult>();
      }

      return AiResults.WithAfterCommit(completed, () =>
      {
        while (deferredPublications.TryDequeue(out var earlier))
        {
          earlier();
        }

        publish?.Invoke();
      });
    };
  }

  /// <summary>
  /// Whether the library shrank since the snapshot as much as growth renews it (an import undone, many photos taken
  /// out): the statistics would otherwise still count the photos that are gone.
  /// </summary>
  internal static bool IsShrinkDue(long snapshotItemCount, long itemsRead)
  {
    var shrink = snapshotItemCount - itemsRead;
    return shrink > 0 && (shrink >= ReferenceStatisticsSchedule.RenewalItems || shrink >= ReferenceStatisticsSchedule.RenewalGrowth * snapshotItemCount);
  }

  /// <summary>
  /// Items the fast path has read with the model: the embeddings it read, counted on the model's index alone, so a
  /// pass never reads the library's items to count them. Embeddings go with their items, so an item taken out is
  /// not counted; one in recently deleted still is until it is removed for good.
  /// </summary>
  private static long CountRead(SqliteConnection connection, string modelId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COUNT(*) FROM image_embeddings INDEXED BY idx_image_embeddings_model
        WHERE model_id = $modelId AND state = 'read';
        """;
    command.Parameters.AddWithValue("$modelId", modelId);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// Whether every stage before the sweep in this job is done, so the fast path has read every item
  /// of the import it will read.
  /// </summary>
  private bool UpstreamDone(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT resolved_dag FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    if (command.ExecuteScalar() is not string dag)
    {
      return true;
    }

    var edges = new List<(string From, string To)>();
    using (var document = JsonDocument.Parse(dag))
    {
      foreach (var edge in document.RootElement.GetProperty("edges").EnumerateArray())
      {
        edges.Add((edge.GetProperty("fromStageId").GetString()!, edge.GetProperty("toStageId").GetString()!));
      }
    }

    var upstream = new HashSet<string>(StringComparer.Ordinal);
    var queue = new Queue<string>(new[] { StageId.Value });
    while (queue.Count > 0)
    {
      var stage = queue.Dequeue();
      foreach (var (from, to) in edges)
      {
        if (to == stage && upstream.Add(from))
        {
          queue.Enqueue(from);
        }
      }
    }

    if (upstream.Count == 0)
    {
      return true;
    }

    command.Parameters.Clear();
    command.CommandText = """
        SELECT COUNT(*) FROM job_subtasks
        WHERE job_id = $jobId AND stage_id IN (SELECT value FROM json_each($stages))
          AND state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped');
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$stages", JsonSerializer.Serialize(upstream));
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0;
  }

  /// <summary>
  /// The statistics over every stored embedding of the model, streamed from the database and summed
  /// on up to <see cref="parallelism"/> threads; none when there is no embedding.
  /// </summary>
  private ReferenceStatisticsSnapshot? Compute(SqliteConnection connection, ImageReadingSetup setup, CancellationToken cancellationToken)
  {
    var accumulator = new ReferenceStatisticsAccumulator(setup.Vectors, setup.Tags);
    using var gate = new SemaphoreSlim(parallelism);
    var tasks = new List<Task>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT embedding.embedding, embedding.sharpness_raw
          FROM image_embeddings AS embedding
          JOIN minnex_items AS item ON item.id = embedding.minnex_item_id
          WHERE embedding.model_id = $modelId AND embedding.state = 'read' AND item.state = 'active';
          """;
      command.Parameters.AddWithValue("$modelId", setup.ModelId);
      using var reader = command.ExecuteReader();
      var batch = new List<ReferenceSample>(SampleBatch);
      while (reader.Read())
      {
        batch.Add(new ReferenceSample(ImageReadingStore.ToSignedBytes((byte[])reader.GetValue(0)), reader.IsDBNull(1) ? null : reader.GetDouble(1)));
        if (batch.Count == SampleBatch)
        {
          tasks.Add(Add(accumulator, batch, gate, cancellationToken));
          batch = new List<ReferenceSample>(SampleBatch);
        }
      }

      if (batch.Count > 0)
      {
        tasks.Add(Add(accumulator, batch, gate, cancellationToken));
      }
    }

    Task.WaitAll(tasks.ToArray(), cancellationToken);
    return accumulator.Count == 0 ? null : accumulator.ToSnapshot(utcNow());
  }

  private static Task Add(ReferenceStatisticsAccumulator accumulator, IReadOnlyList<ReferenceSample> batch, SemaphoreSlim gate, CancellationToken cancellationToken)
  {
    gate.Wait(cancellationToken);
    return Task.Run(() =>
    {
      try
      {
        accumulator.AddBatch(batch);
      }
      finally
      {
        gate.Release();
      }
    }, CancellationToken.None);
  }

  /// <summary>
  /// The next readings after row <paramref name="after"/>, read again against <paramref name="snapshot"/>:
  /// those whose decisions it changes, and where the check goes next (none once every reading was checked).
  /// </summary>
  private Chunk Rederive(SqliteConnection connection, ImageReadingSetup setup, ReferenceStatisticsSnapshot snapshot, long after, CancellationToken cancellationToken)
  {
    var stored = new List<StoredImageReading>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"{ImageReadingStore.ReadingSelect} WHERE id > $after AND model_id = $modelId ORDER BY id LIMIT $limit;";
      command.Parameters.AddWithValue("$after", after);
      command.Parameters.AddWithValue("$modelId", setup.ModelId);
      command.Parameters.AddWithValue("$limit", readingsPerPass);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        stored.Add(ImageReadingStore.ReadReading(reader, 0, vocabularies));
      }
    }

    var embeddings = ImageReadingStore.FindEmbeddings(connection, stored.Select(reading => reading.MinnexItemId).ToArray());

    // A reading of a revision whose embedding was replaced meanwhile is read again by read_image.
    var candidates = stored
        .Where(reading => embeddings.GetValueOrDefault(reading.MinnexItemId) is { IsRead: true } embedding
            && embedding.ModelId == reading.Reading.ModelId
            && embedding.SourceRevisionId == reading.SourceRevisionId)
        .ToArray();
    var plan = setup.ReaderFor(snapshot);
    var renewed = new ImageReading[candidates.Length];
    Parallel.For(
        0,
        (candidates.Length + ReadingBatch - 1) / ReadingBatch,
        new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
        batch =>
        {
          var slice = candidates.Skip(batch * ReadingBatch).Take(ReadingBatch).ToArray();
          var read = plan.Reader.ReadBatch(
              slice.Select(reading => embeddings[reading.MinnexItemId].Embedding!).ToArray(),
              slice.Select(reading => embeddings[reading.MinnexItemId].SharpnessRaw).ToArray());
          read.ToArray().CopyTo(renewed, batch * ReadingBatch);
        });
    var rewrites = new List<Rewrite>();
    for (var index = 0; index < candidates.Length; index++)
    {
      if (Changes(candidates[index].Reading, renewed[index]))
      {
        rewrites.Add(new Rewrite(candidates[index].MinnexItemId, candidates[index].SourceRevisionId, renewed[index]));
      }
    }

    return new Chunk(
        stored.Select(reading => new CheckedReading(reading.RowId, reading.MinnexItemId, reading.SourceRevisionId, reading.ReadAt)).ToArray(),
        rewrites,
        stored.Count == readingsPerPass ? stored[^1].RowId : null);
  }

  /// <summary>
  /// The checked readings that were written again since the pass read them (<c>Moved</c>) and those
  /// that no longer exist (<c>Gone</c>), inside the commit's transaction.
  /// </summary>
  private static (HashSet<string> Moved, HashSet<string> Gone) Changed(SqliteCommand command, IReadOnlyList<CheckedReading> checkedReadings)
  {
    var moved = new HashSet<string>(StringComparer.Ordinal);
    var gone = checkedReadings.Select(reading => reading.MinnexItemId).ToHashSet(StringComparer.Ordinal);
    if (checkedReadings.Count == 0)
    {
      return (moved, gone);
    }

    var byItem = checkedReadings.ToDictionary(reading => reading.MinnexItemId, StringComparer.Ordinal);
    ImageReadingStore.ReadByIds(command.Connection!, command.Transaction, "SELECT minnex_item_id, source_revision_id, read_at FROM image_readings WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", byItem.Keys, reader =>
    {
      var id = reader.GetString(0);
      gone.Remove(id);
      var was = byItem[id];
      if (reader.GetString(1) != was.SourceRevisionId || reader.GetString(2) != was.ReadAt)
      {
        moved.Add(id);
      }
    });
    return (moved, gone);
  }

  /// <summary>
  /// Whether a reading must be written again: it has no keywords yet, it was made under another model,
  /// vocabulary, tag vocabulary or policy, or its kept keywords or tags differ under the new snapshot.
  /// A reading whose decisions stay is kept as it is.
  /// </summary>
  private bool Changes(ImageReading stored, ImageReading renewed) =>
      stored.Keywords is null
      || stored.ModelId != renewed.ModelId
      || stored.VocabularyId != renewed.VocabularyId
      || stored.PolicyId != renewed.PolicyId
      || stored.TagVocabularyId != renewed.TagVocabularyId
      || ReferenceStatisticsRederivation.Compare(stored, renewed, vocabularies.Policy) != ReadingChanges.None;

  private sealed record Rewrite(string MinnexItemId, string SourceRevisionId, ImageReading Reading);

  private sealed record CheckedReading(long RowId, string MinnexItemId, string SourceRevisionId, string ReadAt);

  private sealed record Chunk(IReadOnlyList<CheckedReading> Checked, IReadOnlyList<Rewrite> Rewrites, long? Next);
}
