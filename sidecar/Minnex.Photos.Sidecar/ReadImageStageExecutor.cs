using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// read_image: the readings of the fast path, derived from each minnex item's stored image embedding
/// without reading an image: curated keywords and tags (z-scores against the current reference
/// statistics), the content type, raw appeal, the surface and the zero-shot sensitive readings. A
/// batch is one matrix product over the tag vocabulary. Until the library has a snapshot of its own,
/// the current statistics are the prior the product carries for the model, so every item is read in
/// full from the first one. Only a model or vocabulary without any statistics gives readings without
/// keywords and tags; the statistics sweep writes them when it makes the library's first snapshot.
/// No reading waits for the tag vocabulary's label vectors either: an item read while they are still
/// prepared (on a new machine) gets its keywords at once, and once the vectors are ready read_image
/// runs again for each item read without them, as the engine derivation
/// <see cref="EngineDerivationRequests.ImageTags"/>, and adds its tags.
/// </summary>
public sealed class ReadImageStageExecutor : IBatchStageExecutor
{
  /// <summary>
  /// The version of the reading rules; a reading made by an older one is read again (<see cref="RequestStale"/>). The
  /// species a reading's tags name are not a rule of the reading: readings made before them get them from their stored
  /// tags (<see cref="ItemSpeciesFill"/>), so no photo is read again for them.
  /// </summary>
  public const int StageVersion = 2;

  internal const string ImageReadingsRuleKey = "rules.image_readings";

  /// <summary>
  /// Runs the startup image-reading rule-version check only when the persisted version in <c>library_settings</c>
  /// differs from <see cref="StageVersion"/>, persisting the version afterward so unchanged startups skip in under 1 ms.
  /// </summary>
  internal static void RequestStaleIfVersionChanged(string databasePath, EngineDerivationRequests derivations)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(derivations);
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      if (CameraQuirkVersions.ReadRuleVersion(connection, ImageReadingsRuleKey) == StageVersion)
      {
        return;
      }
    }

    IReadOnlyList<string> items;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      items = StaleItems(connection);
    }

    if (items.Count > 0)
    {
      derivations.Request(EngineDerivationRequests.ImageReadings, items, EngineReason.ForRules(EngineDerivationRequests.ImageReadings, "readings", StageVersion));
    }

    CameraQuirkVersions.WriteRuleVersion(databasePath, ImageReadingsRuleKey, StageVersion);
  }

  /// <summary>Asks for every reading that older keyword and tag rules made to be read again, with what follows it.</summary>
  internal static void RequestStale(SqliteConnection connection, EngineDerivationRequests derivations)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(derivations);
    var items = StaleItems(connection);
    if (items.Count > 0)
    {
      derivations.Request(EngineDerivationRequests.ImageReadings, items, EngineReason.ForRules(EngineDerivationRequests.ImageReadings, "readings", StageVersion));
    }
  }

  internal static IReadOnlyList<string> StaleItems(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id FROM image_readings WHERE stage_version < $version;";
    command.Parameters.AddWithValue("$version", StageVersion);
    using var reader = command.ExecuteReader();
    var items = new List<string>();
    while (reader.Read())
    {
      items.Add(reader.GetString(0));
    }

    items.Sort(StringComparer.Ordinal);
    return items;
  }

  /// <summary>Items per batch: one pass over the tag vocabulary's vectors reads them all.</summary>
  public const int ItemsPerBatch = 64;

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, int.MaxValue);

  private readonly string databasePath;
  private readonly IImageReadingSetupSource setups;
  private readonly ImageReadingVocabularies vocabularies;
  private readonly ReferenceStatisticsStore statistics;
  private readonly AiChangePublisher changes;
  private readonly Func<DateTimeOffset> utcNow;
  private int tagsAwaited;

  internal ReadImageStageExecutor(
      string databasePath,
      IImageReadingSetupSource setups,
      ImageReadingVocabularies vocabularies,
      ReferenceStatisticsStore statistics,
      AiChangePublisher? changes = null,
      Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.setups = setups ?? throw new ArgumentNullException(nameof(setups));
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
    this.statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
    this.changes = changes ?? AiChangePublisher.None;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public StageId StageId => AiStages.ReadImageStageId;

  /// <summary>Where the items read before the tag vectors were ready are asked for again; none outside the engine.</summary>
  internal EngineDerivationRequests? Derivations { get; init; }

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new AiBatchLane(Execute);
  }

  private StageBatchCommit Execute(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    var results = new List<StageItemResult>(items.Count);
    var pending = new List<(PipelineWorkItem Item, string MinnexItemId, StoredImageEmbedding Embedding)>();
    IReadOnlyDictionary<string, StoredImageReading> stored;
    CurrentStatistics? current;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      foreach (var item in items)
      {
        var shown = item.MinnexItemId is null ? null : ShownTiers.Find(connection, item.MinnexItemId, ThumbnailTiers.Medium);
        if (AiResults.Unreadable(shown) is { } reason)
        {
          results.Add(new StageItemResult(item.ItemId, AiResults.Blocked(reason)));
          continue;
        }

        var embedding = ImageReadingStore.FindEmbedding(connection, shown!.MinnexItemId);
        if (embedding is not { IsRead: true } || embedding.ModelId != setups.ModelId || embedding.SourceRevisionId != shown.RevisionId)
        {
          // A work item of a minnex item merged away is done: the surviving item's own derivation
          // reads the revision it shows, and this one never blocks it.
          results.Add(new StageItemResult(item.ItemId, shown.MinnexItemId != item.MinnexItemId
              ? AiResults.Completed(shown.MinnexItemId, new Dictionary<string, string>(StringComparer.Ordinal))
              : AiResults.Blocked(AiResults.MissingEmbeddingReason)));
          continue;
        }

        pending.Add((item, shown.MinnexItemId, embedding));
      }

      stored = ImageReadingStore.FindReadings(connection, pending.Select(entry => entry.MinnexItemId).ToArray(), vocabularies);
      current = statistics.Current(connection, setups.ModelId);
    }

    if (pending.Count == 0)
    {
      return StageBatch.Results(results);
    }

    ImageReadingSetup setup;
    try
    {
      setup = setups.Get(cancellationToken);
    }
    catch (ModelUnavailableException ex)
    {
      results.AddRange(pending.Select(entry => new StageItemResult(entry.Item.ItemId, AiResults.Blocked(AiResults.ImageModelReason(ex)))));
      return StageBatch.Results(results);
    }

    cancellationToken.ThrowIfCancellationRequested();
    var withoutTags = setup.Tags is null && vocabularies.Tags is not null;
    if (withoutTags)
    {
      RequestTagsWhenPrepared();
    }

    var plan = setup.ReaderFor(current?.Snapshot);
    var toRead = new List<(PipelineWorkItem Item, string MinnexItemId, StoredImageEmbedding Embedding)>();
    var readAt = ReferenceStatisticsStore.Format(utcNow());
    foreach (var entry in pending)
    {
      if (stored.GetValueOrDefault(entry.MinnexItemId) is { } reading
          && reading.SourceRevisionId == entry.Embedding.SourceRevisionId
          && reading.StageVersion == StageVersion
          && plan.Made(reading.Reading))
      {
        results.Add(new StageItemResult(entry.Item.ItemId, Completed(entry.MinnexItemId, reading.Reading)));
        continue;
      }

      toRead.Add(entry);
    }

    var unique = toRead.GroupBy(entry => entry.MinnexItemId, StringComparer.Ordinal).Select(group => group.First()).ToArray();
    var readings = unique.Length == 0
        ? Array.Empty<ImageReading>()
        : plan.Reader.ReadBatch(unique.Select(entry => entry.Embedding.Embedding!).ToArray(), unique.Select(entry => entry.Embedding.SharpnessRaw).ToArray());
    var readingByItem = unique.Select((entry, index) => (entry.MinnexItemId, Reading: readings[index], entry.Embedding.SourceRevisionId))
        .ToDictionary(entry => entry.MinnexItemId, StringComparer.Ordinal);
    var readResults = toRead.Select(entry => new StageItemResult(entry.Item.ItemId, Completed(entry.MinnexItemId, readingByItem[entry.MinnexItemId].Reading))).ToArray();
    var seenSnapshotId = current?.Snapshot.Id;
    var modelId = setups.ModelId;
    var written = readingByItem.Keys.ToArray();
    return command =>
    {
      // A reading made against a snapshot that another commit replaced meanwhile is not stored: its
      // items return to the queue and are read again against the new snapshot.
      if (statistics.CurrentId(command, modelId) != seenSnapshotId)
      {
        return results;
      }

      foreach (var (minnexItemId, reading, sourceRevisionId) in readingByItem.Values)
      {
        ImageReadingStore.UpsertReading(command, minnexItemId, sourceRevisionId, reading, vocabularies, StageVersion, readAt);
      }

      // Read without tags while the vectors became ready: the request made when they were ready
      // may have looked before these readings were stored, so they are asked for with this commit,
      // or, when the vectors became ready while it committed, by a request of their own.
      Action? requested = null;
      if (withoutTags && written.Length > 0 && Derivations is { } derivations)
      {
        var reason = EngineReason.ForLibrary(EngineDerivationRequests.ImageTags);
        requested = setups.TagsPrepared.IsCompletedSuccessfully
            ? derivations.Save(command, EngineDerivationRequests.ImageTags, written, reason)
            : () =>
            {
              if (setups.TagsPrepared.IsCompletedSuccessfully)
              {
                derivations.Request(EngineDerivationRequests.ImageTags, written, reason);
              }
            };
      }

      return AiResults.WithAfterCommit(
          results.Concat(readResults).ToArray(),
          written.Length == 0 ? null : () =>
          {
            changes.Publish(written, LibraryChangeCause.Import, AiDimensions.Ai, AiDimensions.Content, AiDimensions.Quality);
            requested?.Invoke();
          });
    };
  }

  /// <summary>
  /// Once the tag vectors are ready, asks for read_image again for every item of this model read
  /// without them; once per process. The engine calls it when the readings are prepared at start,
  /// so items read without tags in an earlier run that ended before they were tagged get their tags
  /// too, and read_image calls it when it reads an item without them.
  /// </summary>
  internal void RequestTagsWhenPrepared()
  {
    if (vocabularies.Tags is null || Interlocked.Exchange(ref tagsAwaited, 1) != 0)
    {
      return;
    }

    setups.TagsPrepared.ContinueWith(_ => RequestTags(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
  }

  /// <summary>Maximum untagged items queued per <see cref="RequestTags"/> chunk so startup memory stays bounded.</summary>
  internal const int MostTagsPerRequest = 5_000;

  /// <summary>
  /// Asks for tags on every item of this model read without the installed tag vocabulary. When the library's own
  /// stored statistics snapshot lacks the installed tag vocabulary (or has an unfinished re-derivation sweep), seeds
  /// the <see cref="EngineDerivationRequests.ImageTags"/> sweep with one active embedded item so
  /// <c>update_statistics</c> builds the tag-aware snapshot and re-derives every reading cleanly in bounded chunks.
  /// </summary>
  private void RequestTags()
  {
    if (Derivations is not { } derivations || vocabularies.Tags is null)
    {
      return;
    }

    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var tagVocabularyId = vocabularies.Tags.Id;
      var current = statistics.Current(connection, setups.ModelId);
      if (current is { Prior: false }
          && (current.Snapshot.TagVocabularyId != tagVocabularyId || current.RederivedThrough is not null)
          && ImageReadingStore.FindSeedForStatisticsSweep(connection, setups.ModelId) is { } seed)
      {
        derivations.Request(EngineDerivationRequests.ImageTags, new[] { seed }, EngineReason.ForLibrary(EngineDerivationRequests.ImageTags));
        return;
      }

      ImageReadingStore.TagReadCursor? cursor = ImageReadingStore.TagReadCursor.Start;
      while (cursor is { } pageCursor)
      {
        var (items, next) = ImageReadingStore.ReadWithoutTagsPage(connection, setups.ModelId, tagVocabularyId, pageCursor, MostTagsPerRequest);
        if (items.Count > 0)
        {
          derivations.Request(EngineDerivationRequests.ImageTags, items, EngineReason.ForLibrary(EngineDerivationRequests.ImageTags));
        }

        cursor = next;
      }
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"The items read before the tag vectors were ready could not be listed: {ex.Message}");
    }
  }

  private static StageExecutionResult Completed(string minnexItemId, ImageReading reading) => AiResults.Completed(minnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
  {
    [AiStages.AiKeywordsField.Value] = reading.Keywords is null ? "waiting_for_reference_statistics" : reading.Keywords.Count.ToString(CultureInfo.InvariantCulture),
    [AiStages.ContentTypeField.Value] = reading.ContentType.Id,
    [AiStages.TagsField.Value] = reading.Tags is null ? "none" : reading.Tags.Count.ToString(CultureInfo.InvariantCulture),
    [AiStages.AppealRawField.Value] = reading.AppealRaw.ToString("R", CultureInfo.InvariantCulture),
    [AiStages.SurfaceField.Value] = reading.Surface?.Kind ?? "none",
    [AiStages.SensitiveScoresField.Value] = reading.SensitiveScores.Count.ToString(CultureInfo.InvariantCulture),
  });
}
