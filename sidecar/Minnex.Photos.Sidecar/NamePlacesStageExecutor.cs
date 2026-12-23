using System.Collections.Concurrent;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The <c>name_places</c> stage: for each minnex item with an effective location, the place that
/// names it (a user place whose radius holds its own position, else the offline geocoder's place),
/// its street address and named feature, the place records of the hierarchy, and the homes and
/// workplace places it was taken at. Lookups share one cache that names positions rounded to about
/// 10 m, so every lane reuses them. An item whose inputs did not change keeps its row without a new
/// lookup. An item without a location completes without a place and is counted.
/// </summary>
internal sealed class NamePlacesStageExecutor : IBatchStageExecutor
{
  /// <summary>The subtask counter of the items by where their location came from; <c>none</c> counts items without one.</summary>
  public const string PlaceSourceCounter = "place_source";

  private const int BatchSize = 128;

  private readonly string databasePath;
  private readonly GeodataService geodata;
  private readonly Func<IPlaceInferenceSources?> sources;
  private readonly Func<ILibraryChangeSink?> changes;
  private readonly Func<DateTimeOffset> clock;
  private readonly object namingGate = new();

  // The place records committed so far, so a batch writes only records that are new or changed.
  private readonly ConcurrentDictionary<string, PlaceRecordRow> committedRecords = new(StringComparer.Ordinal);
  private PlaceNamingCache? cache;
  private GeodataVersions? dataVersions;
  private int geodataGeneration;

  public NamePlacesStageExecutor(
      string databasePath,
      GeodataService geodata,
      Func<IPlaceInferenceSources?>? sources = null,
      Func<ILibraryChangeSink?>? changes = null,
      Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.geodata = geodata ?? throw new ArgumentNullException(nameof(geodata));
    this.sources = sources ?? (() => null);
    this.changes = changes ?? (() => null);
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public StageId StageId => PipelineReferenceStages.NamePlacesStageId;

  /// <summary>Batches of lookups over local data, as many lanes as the processor has cores.</summary>
  public StageLaneProfile LaneProfile { get; } = new(BatchSize, Environment.ProcessorCount);

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var cause = PlaceStageJobs.CauseOf(databasePath, context.JobId, LibraryChangeCause.Import);
    return new Lane(this, context.SubtaskId, cause);
  }

  /// <summary>
  /// The shared naming cache and the versions of the geodata it names from; made again when the geodata was loaded again
  /// from other packs or with a downloaded detailed map.
  /// </summary>
  private (PlaceNamingCache Cache, GeodataVersions Versions) Naming()
  {
    lock (namingGate)
    {
      var generation = geodata.Generation;
      if (cache is null || generation != geodataGeneration)
      {
        var namer = geodata.Namer.GetAwaiter().GetResult();
        dataVersions = GeodataVersions.Of(geodata);
        cache = new PlaceNamingCache(namer);
        geodataGeneration = generation;
      }

      return (cache, dataVersions!);
    }
  }

  private sealed class Lane : IStageLane
  {
    private readonly NamePlacesStageExecutor executor;
    private readonly string subtaskId;
    private readonly LibraryChangeCause cause;

    public Lane(NamePlacesStageExecutor executor, string subtaskId, LibraryChangeCause cause)
    {
      this.executor = executor;
      this.subtaskId = subtaskId;
      this.cause = cause;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();
      var (cache, dataVersions) = executor.Naming();
      Dictionary<string, string> resolved;
      Dictionary<string, PlaceItemInputs> inputs;
      PlaceRecords records;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        resolved = PlaceStageJobs.ResolveMinnexItems(connection, items);
        inputs = PlaceInputReader.Read(connection, resolved.Values.ToArray(), executor.sources());
        records = PlaceRecords.Load(connection);
      }

      var outcomes = new List<(PipelineWorkItem Item, ItemPlaceDerivation? Derivation)>(items.Count);
      foreach (var item in items)
      {
        if (cancellationToken.IsCancellationRequested)
        {
          break;
        }

        if (!resolved.TryGetValue(item.ItemId, out var minnexItemId) || !inputs.TryGetValue(minnexItemId, out var itemInputs))
        {
          // A minnex item that was deleted, or a work item without one, has nothing to name.
          outcomes.Add((item, null));
          continue;
        }

        var version = itemInputs.Location is { } location ? dataVersions.At(location.Position.Latitude, location.Position.Longitude) : dataVersions.Standard;
        outcomes.Add((item, PlaceDerivation.Derive(itemInputs, records, cache.Name, version, PlaceDerivation.NamePlaces)));
      }

      return command => Commit(command, outcomes, inputs);
    }

    private IReadOnlyList<StageItemResult> Commit(
        SqliteCommand command,
        IReadOnlyList<(PipelineWorkItem Item, ItemPlaceDerivation? Derivation)> outcomes,
        IReadOnlyDictionary<string, PlaceItemInputs> read)
    {
      var now = MinnexItems.FormatTimestamp(executor.clock());
      var connection = command.Connection!;

      // The inputs again, inside the write: an item whose location or intent changed since the
      // lane read it gets no result, and a lane names it again.
      var current = PlaceInputReader.Read(
          connection,
          outcomes.Where(outcome => outcome.Derivation is not null).Select(outcome => outcome.Derivation!.MinnexItemId).ToArray(),
          executor.sources(),
          command.Transaction);
      var results = new List<StageItemResult>(outcomes.Count);
      var changed = new List<string>();
      var counts = new Dictionary<string, long>(StringComparer.Ordinal);
      var records = new Dictionary<string, PlaceRecordRow>(StringComparer.Ordinal);
      foreach (var (item, derivation) in outcomes)
      {
        if (derivation is null)
        {
          results.Add(new StageItemResult(item.ItemId, Completed(null, 0)));
          continue;
        }

        if (!current.TryGetValue(derivation.MinnexItemId, out var fresh) || !SameInputs(read[derivation.MinnexItemId], fresh))
        {
          continue;
        }

        foreach (var record in derivation.Records)
        {
          if (!executor.committedRecords.TryGetValue(record.Id, out var committed) || committed != record)
          {
            records[record.Id] = record;
          }
        }

        if (PlaceStore.Apply(command, derivation, now))
        {
          changed.Add(derivation.MinnexItemId);
        }

        var source = fresh.Location?.Source ?? "none";
        counts[source] = counts.GetValueOrDefault(source) + 1;
        var placeId = derivation.Row?.PlaceId ?? (derivation.RowIsCurrent ? fresh.StoredPlaceId : null);
        results.Add(new StageItemResult(item.ItemId, Completed(placeId, derivation.AtPlaces.Count, derivation.MinnexItemId)));
      }

      PlaceStore.UpsertRecords(command, records.Values, now);
      SubtaskCounts.Add(command, subtaskId, counts.Select(count => new SubtaskCount(PlaceSourceCounter, count.Key, count.Value)));
      if ((changed.Count > 0 || records.Count > 0) && results.Count > 0)
      {
        var sink = executor.changes();
        var first = results[0];
        results[0] = first with
        {
          AfterCommit = () =>
          {
            first.AfterCommit?.Invoke();
            foreach (var record in records.Values)
            {
              executor.committedRecords[record.Id] = record;
            }

            if (changed.Count > 0)
            {
              sink?.Publish(new LibraryChange(changed, cause, PlaceFacetSources.Dimensions));
            }
          },
        };
      }

      return results;
    }

    private static StageExecutionResult Completed(string? placeId, int atPlaces, string? minnexItemId = null)
    {
      var output = new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [PipelineReferenceStages.AtPlacesField.Value] = atPlaces.ToString(CultureInfo.InvariantCulture),
      };
      if (placeId is not null)
      {
        output[PipelineReferenceStages.PlaceIdField.Value] = placeId;
      }

      return new StageExecutionResult(Success: true, OutputFields: output, MinnexItemId: minnexItemId);
    }

    public void Dispose()
    {
    }
  }

  /// <summary>Whether the inputs that decide an item's place are the same as when the lane read them.</summary>
  internal static bool SameInputs(PlaceItemInputs before, PlaceItemInputs now) =>
      before.Location == now.Location
      && before.UserPlace == now.UserPlace
      && before.Month == now.Month
      && before.Inferred == now.Inferred
      && before.Apple?.Signature == now.Apple?.Signature
      && before.NamesOrder == now.NamesOrder;
}

/// <summary>Job facts the place stages need: which minnex item a work item names now, and what caused a change.</summary>
internal static class PlaceStageJobs
{
  /// <summary>The minnex item of each work item, with merged items resolved to the item they joined.</summary>
  public static Dictionary<string, string> ResolveMinnexItems(SqliteConnection connection, IReadOnlyList<PipelineWorkItem> items)
  {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id FROM minnex_items WHERE id = $id
        UNION ALL
        SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id
        LIMIT 1;
        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    foreach (var item in items)
    {
      if (item.MinnexItemId is null)
      {
        continue;
      }

      id.Value = item.MinnexItemId;
      if (command.ExecuteScalar() is string minnexItemId)
      {
        result[item.ItemId] = minnexItemId;
      }
    }

    return result;
  }

  /// <summary>An import's changes are the import's; any other job runs after a user's decision.</summary>
  public static LibraryChangeCause CauseOf(string databasePath, string jobId, LibraryChangeCause importCause)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT type FROM jobs WHERE id = $id;";
    command.Parameters.AddWithValue("$id", jobId);
    return command.ExecuteScalar() as string is "import" or null ? importCause : LibraryChangeCause.Write;
  }
}
