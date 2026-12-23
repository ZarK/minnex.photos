using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What one fusion pass decided, ready to write.</summary>
internal sealed record FusionPassResult(
    IReadOnlyDictionary<string, FusedItem> Items,
    IReadOnlyDictionary<string, IReadOnlyList<FusionCopy>> Copies,
    IReadOnlyDictionary<string, string> Versions,
    IReadOnlyDictionary<string, string> CurrentCanonical,
    IReadOnlyDictionary<string, string?> StoredSignatures,
    IReadOnlyList<CopyFileFacts> NewFacts);

/// <summary>
/// One fusion pass over minnex items: reads their file copies with their resolved values and copy
/// facts (reading the capture facts of copies that have none yet), the user's decisions and the
/// look-alikes that can lend a time, and fuses each item. The camera times the items of the pass
/// get are what their look-alikes in the same pass read.
/// </summary>
internal static class FusionPass
{
  /// <param name="zoneAt">The time zone at a position, or null while the zones are not known (see <see cref="MinnexItemFusion.Fuse"/>).</param>
  public static FusionPassResult Run(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, IFileCopyCaptureSource captures, CancellationToken cancellationToken, Func<double, double, string?>? zoneAt = null)
  {
    var copies = FusionStore.ReadCopies(connection, minnexItemIds);
    var weights = VisualCopyWeights.Read(connection);
    var ids = minnexItemIds.Where(copies.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
    var allCopies = ids.SelectMany(id => copies[id]).ToArray();
    var stored = CopyFileFactsStore.Read(connection, allCopies.Select(copy => copy.FileCopyId));
    var stale = allCopies
        .Where(copy => copy.RevisionId is not null && (!stored.TryGetValue(copy.FileCopyId, out var fact) || fact.RevisionId != copy.RevisionId))
        .ToArray();
    var newFacts = new List<CopyFileFacts>();
    if (stale.Length > 0)
    {
      var read = captures.Read(connection, stale.Select(copy => copy.RevisionId!).ToArray(), cancellationToken);
      foreach (var copy in stale)
      {
        if (read.TryGetValue(copy.RevisionId!, out var capture))
        {
          var fact = CopyFileFacts.From(copy.FileCopyId, copy.RevisionId!, capture);
          stored[copy.FileCopyId] = fact;
          newFacts.Add(fact);
        }
      }
    }

    var withFacts = ids.ToDictionary(
        id => id,
        id => (IReadOnlyList<FusionCopy>)copies[id]
            .Select(copy => stored.TryGetValue(copy.FileCopyId, out var fact) && fact.RevisionId == copy.RevisionId ? copy with { Facts = fact } : copy)
            .ToArray(),
        StringComparer.Ordinal);
    var intents = FusionStore.ReadIntents(connection, ids);
    var similar = SimilarItemsStore.Read(connection, ids);
    var lendable = similar.Values
        .SelectMany(list => list.Neighbors)
        .Where(neighbor => neighbor.Cosine >= MinnexItemFusion.SameDayLendingCosine)
        .Select(neighbor => neighbor.MinnexItemId);
    var effective = FusionStore.ReadEffective(connection, ids.Concat(lendable));

    // First the camera time of every item of the pass, which lending never changes; then each item
    // with its look-alikes, reading the fresh camera times of look-alikes in this pass.
    var first = ids.ToDictionary(id => id, id => MinnexItemFusion.Fuse(id, withFacts[id], intents[id], Array.Empty<FusionLookAlike>(), zoneAt, weights), StringComparer.Ordinal);
    var fused = new Dictionary<string, FusedItem>(StringComparer.Ordinal);
    foreach (var id in ids)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var lookAlikes = similar.TryGetValue(id, out var list)
          ? list.Neighbors
              .Where(neighbor => neighbor.Cosine >= MinnexItemFusion.SameDayLendingCosine && neighbor.MinnexItemId != id)
              .Select(neighbor => first.TryGetValue(neighbor.MinnexItemId, out var fresh)
                  ? new FusionLookAlike(neighbor.MinnexItemId, neighbor.Cosine, fresh.CameraMoment, fresh.CameraMomentOffset)
                  : new FusionLookAlike(neighbor.MinnexItemId, neighbor.Cosine, effective.GetValueOrDefault(neighbor.MinnexItemId)?.CameraMoment, effective.GetValueOrDefault(neighbor.MinnexItemId)?.CameraMomentOffset))
              .ToArray()
          : Array.Empty<FusionLookAlike>();
      fused[id] = MinnexItemFusion.Fuse(id, withFacts[id], intents[id], lookAlikes, zoneAt, weights);
    }

    var versions = FusionStore.ReadVersions(connection, ids);
    var canonical = versions.ToDictionary(pair => pair.Key, pair => pair.Value[(pair.Value.LastIndexOf('#') + 1)..], StringComparer.Ordinal);
    var signatures = ids.ToDictionary(id => id, id => effective.GetValueOrDefault(id)?.Signature, StringComparer.Ordinal);
    return new FusionPassResult(fused, withFacts, versions, canonical, signatures, newFacts);
  }

  /// <summary>
  /// The items whose time can come from a look-alike, in the near-duplicate groups of the given
  /// items: when an item of the group gains or loses a camera time, they are fused again.
  /// </summary>
  public static IReadOnlyList<string> BorrowersNear(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var groups = SimilarItemsStore.Read(connection, minnexItemIds)
        .Values
        .Where(list => list.NearDuplicateGroup is not null)
        .Select(list => list.NearDuplicateGroup!.Value)
        .Distinct()
        .ToArray();
    if (groups.Length == 0)
    {
      return Array.Empty<string>();
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT s.minnex_item_id
        FROM similar_items AS s
        JOIN effective_values AS e ON e.minnex_item_id = s.minnex_item_id
        WHERE s.near_duplicate_group IN (SELECT value FROM json_each($groups))
          AND e.captured_at_source <> 'user'
          AND (e.captured_at_source IN ('copy', 'file_date') OR e.captured_at_precision = 'date');
        """;
    command.Parameters.AddWithValue("$groups", JsonSerializer.Serialize(groups));
    var known = minnexItemIds.ToHashSet(StringComparer.Ordinal);
    var borrowers = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!known.Contains(id))
      {
        borrowers.Add(id);
      }
    }

    return borrowers;
  }

  /// <summary>
  /// The items of a pass that are still as the pass read them: their file copies and the intent
  /// about them did not change since. Read on the caller's command inside the write transaction.
  /// </summary>
  public static IReadOnlySet<string> Current(SqliteCommand command, FusionPassResult pass)
  {
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var versions = FusionStore.ReadVersions(connection, pass.Items.Keys, command.Transaction);
    return pass.Items.Keys
        .Where(id => versions.TryGetValue(id, out var version) && version == pass.Versions[id])
        .ToHashSet(StringComparer.Ordinal);
  }

  /// <summary>
  /// Writes the given current items of a pass on the caller's command inside the engine write
  /// transaction, with the copy facts the pass read. Returns the items whose effective values changed.
  /// </summary>
  public static IReadOnlyList<string> Write(SqliteCommand command, FusionPassResult pass, IReadOnlySet<string> current, MinnexItemService minnexItems, string now)
  {
    CopyFileFactsStore.Upsert(command, pass.NewFacts, now);
    var changed = new List<string>();
    foreach (var (id, item) in pass.Items)
    {
      if (!current.Contains(id))
      {
        continue;
      }

      var signature = FusionStore.Write(command, minnexItems, item, pass.Copies[id], pass.CurrentCanonical[id], now);
      if (!string.Equals(signature, pass.StoredSignatures[id], StringComparison.Ordinal))
      {
        changed.Add(id);
      }
    }

    return changed;
  }
}

/// <summary>
/// Fuse Metadata: for the minnex items of the work items, the file copy that shows each, the values
/// it takes from its file copies with where each came from, and the effective capture time and
/// location with the user's intent applied. Items whose time a look-alike in the same
/// near-duplicate group can lend are fused again with them. A pass reads outside the write and
/// writes in the engine's write transaction; an item changed in between is fused again.
/// </summary>
internal sealed class FuseMetadataStageExecutor : IBatchStageExecutor
{
  /// <summary>The dimensions whose values fusion feeds.</summary>
  public static readonly IReadOnlyList<string> Dimensions = new[] { "date", FaceAgeFacetSource.DimensionKey, "detail", "file", "item_folder", "tidy", "place", "keywords", "apple", "apple_hidden", "ai" };

  private static readonly StageLaneProfile Profile = new(512, 1);
  private readonly string databasePath;
  private readonly MinnexItemService minnexItems;
  private readonly IFileCopyCaptureSource captures;
  private readonly ILibraryChangeSink? changes;
  private readonly EngineDerivationRequests? derivations;
  private readonly ImportDiscoveryRepository discovery;
  private readonly Func<DateTimeOffset> clock;
  private readonly Func<Task<TimeZoneAreas?>>? timeZones;

  /// <param name="timeZones">
  /// The time zones of positions (the geodata's zone outlines). A pass never waits for them: while they load, a
  /// moment keeps its clock as written, and once they have loaded the items fused meanwhile are asked for again.
  /// </param>
  public FuseMetadataStageExecutor(
      string databasePath,
      MinnexItemService minnexItems,
      IFileCopyCaptureSource captures,
      ILibraryChangeSink? changes = null,
      Func<DateTimeOffset>? utcNow = null,
      EngineDerivationRequests? derivations = null,
      Func<Task<TimeZoneAreas?>>? timeZones = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.minnexItems = minnexItems ?? throw new ArgumentNullException(nameof(minnexItems));
    this.captures = captures ?? throw new ArgumentNullException(nameof(captures));
    this.changes = changes;
    this.derivations = derivations;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discovery = new ImportDiscoveryRepository(databasePath);
    this.timeZones = timeZones;
  }

  /// <summary>The time zones when they have loaded; null while they load or when none are installed.</summary>
  private TimeZoneAreas? LoadedZones() => timeZones?.Invoke() is { IsCompletedSuccessfully: true } loaded ? loaded.Result : null;

  public StageId StageId => CopyStageContracts.FuseMetadataStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new FuseLane(this, context.JobId, CopyStageSupport.ChangeCauseOf(databasePath, context.JobId));
  }

  private sealed class FuseLane : IStageLane
  {
    private readonly FuseMetadataStageExecutor executor;
    private readonly string jobId;
    private readonly LibraryChangeCause cause;

    public FuseLane(FuseMetadataStageExecutor executor, string jobId, LibraryChangeCause cause)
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
      FusionPassResult pass;
      TimeZoneAreas? zones;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        itemOf = CopyStageSupport.MinnexItemsOf(connection, executor.discovery, jobId, items);
        var dirty = CopyStageSupport.ActiveItems(connection, itemOf.Values);
        var all = dirty.Concat(FusionPass.BorrowersNear(connection, dirty)).Distinct(StringComparer.Ordinal).ToArray();
        zones = executor.LoadedZones();
        pass = FusionPass.Run(connection, all, executor.captures, cancellationToken, zones is null ? null : zones.ZoneAt);
      }

      return command =>
      {
        var now = MinnexItems.FormatTimestamp(executor.clock());
        var written = FusionPass.Current(command, pass);
        var shownBefore = CopyStageSupport.ShownRevisions(command, written);
        var changed = FusionPass.Write(command, pass, written, executor.minnexItems, now);
        // The photo is settled in its minnex item: when imported album creation is turned on, the albums its Apple Photos
        // records, Google Takeout folders, and XMP sidecars name take it in.
        if (ImportedAlbums.IsEnabled(command))
        {
          ImportedAlbums.Apply(command, written, executor.clock());
        }
        var results = new List<StageItemResult>(items.Count);
        foreach (var item in items)
        {
          if (!itemOf.TryGetValue(item.ItemId, out var minnexItemId))
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(false, ErrorMessage: CopyStageSupport.NoMinnexItemMessage)));
            continue;
          }

          if (pass.Items.ContainsKey(minnexItemId) && !written.Contains(minnexItemId))
          {
            // Changed since the pass read it: no result, so the engine runs it again.
            continue;
          }

          var fused = pass.Items.GetValueOrDefault(minnexItemId);
          results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(
              Success: true,
              OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
              {
                [CopyStageContracts.CanonicalFileCopyField.Value] = fused?.Canonical.CanonicalFileCopyId ?? minnexItemId,
                [CopyStageContracts.MergedValuesField.Value] = minnexItemId,
                [CopyStageContracts.EffectiveCaptureTimeField.Value] = fused?.Time.Precision ?? CapturePrecision.Unknown,
                [CopyStageContracts.EffectiveLocationField.Value] = fused?.Location?.Source ?? "none",
              },
              MinnexItemId: minnexItemId)));
        }

        if (changed.Count > 0 && executor.changes is { } sink && results.Count > 0)
        {
          var first = results[0];
          results[0] = first with { AfterCommit = CopyStageSupport.Then(first.AfterCommit, () => sink.Publish(new LibraryChange(changed, cause, Dimensions))) };
        }

        // An item with a new canonical copy that shows another revision makes its pixel products again.
        CopyStageSupport.RequestPixelProducts(command, jobId, results, executor.derivations, shownBefore, CopyStageSupport.ShownRevisions(command, written));

        // Moments fused while the zones loaded are read in their zone once the zones are there; a zone that loads
        // after this commit finds them in the library instead (CaptureTimeZones.RequestUnzoned). Zones that load
        // between this check and the commit are seen after it, by the rare request of its own.
        if (zones is null && executor.timeZones is not null && executor.derivations is { } requests && results.Count > 0)
        {
          var unzoned = written
              .Where(id => pass.Items[id] is { Location.StandIn: false, Time.Precision: CapturePrecision.Datetime })
              .ToArray();
          if (unzoned.Length > 0)
          {
            var reason = EngineReason.OfJob(command, jobId, EngineDerivationRequests.TimeZone);
            var requested = executor.LoadedZones() is not null
                ? requests.Save(command, EngineDerivationRequests.TimeZone, unzoned, reason)
                : () =>
                {
                  if (executor.LoadedZones() is not null)
                  {
                    requests.Request(EngineDerivationRequests.TimeZone, unzoned, reason);
                  }
                };
            results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, requested) };
          }
        }

        return results;
      };
    }

    public void Dispose()
    {
    }
  }
}
