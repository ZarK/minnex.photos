using System.Text.Json;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The framing sweep: measures the 1x framing of the camera models whose photos a batch of
/// classified revisions holds, over the whole library, and gives every back-camera photo of a model
/// whose framing changed its new zoom step. It reads the histograms on the lane; the commit writes
/// only the framings that changed and the zoom steps that follow them.
/// </summary>
public sealed class CameraFramingSweepExecutor : IBatchStageExecutor
{
  public static readonly StageId MeasureCameraFramingStageId = CaptureStageContracts.MeasureCameraFramingStageId;
  public static readonly FieldName CameraFramingField = CaptureStageContracts.CameraFramingField;
  public static readonly FieldName ZoomStepField = CaptureStageContracts.ZoomStepField;

  /// <summary>A pass handles at most this many items, so zoom steps appear during an import.</summary>
  public const int ItemsPerPass = 2000;

  private static readonly StageLaneProfile Profile = new(ItemsPerPass, 1);
  private static readonly IReadOnlyList<string> Dimensions = new[] { "camera" };

  private readonly Func<DateTimeOffset> clock;
  private readonly ILibraryChangeSink? changeSink;

  /// <param name="changeSink">Receives the minnex items whose zoom step changed, after the commit that stored it.</param>
  internal CameraFramingSweepExecutor(ILibraryChangeSink? changeSink = null, Func<DateTimeOffset>? utcNow = null)
  {
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.changeSink = changeSink;
  }

  public StageId StageId => MeasureCameraFramingStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new SweepLane(this, context.DatabasePath, context.JobId);
  }

  private sealed class SweepLane : IStageLane
  {
    private readonly CameraFramingSweepExecutor executor;
    private readonly string databasePath;
    private readonly string jobId;

    public SweepLane(CameraFramingSweepExecutor executor, string databasePath, string jobId)
    {
      this.executor = executor;
      this.databasePath = databasePath;
      this.jobId = jobId;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();
      var modelByItem = new Dictionary<string, string?>(StringComparer.Ordinal);
      var zoomByItem = new Dictionary<string, double?>(StringComparer.Ordinal);
      var minnexItemByItem = new Dictionary<string, string?>(StringComparer.Ordinal);
      IReadOnlyDictionary<string, CameraFraming> storedFramings;
      var measured = new Dictionary<string, CameraFraming?>(StringComparer.Ordinal);
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        var files = new ImportDiscoveryRepository(databasePath).LoadDiscoveredFiles(connection, jobId, items);
        var profiles = CaptureProfileStore.Read(connection, files.Values.Select(file => file.RevisionId));
        foreach (var item in items)
        {
          var file = files.GetValueOrDefault(item.ItemId);
          minnexItemByItem[item.ItemId] = file?.MinnexItemId ?? item.MinnexItemId;
          var profile = file is null ? null : profiles.GetValueOrDefault(file.RevisionId)?.Profile;
          modelByItem[item.ItemId] = profile?.Model;
        }

        var models = modelByItem.Values.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        storedFramings = CaptureProfileStore.ReadFramings(connection);
        using var command = connection.CreateCommand();
        var histograms = CaptureProfileStore.ReadFramingHistograms(command, models);
        foreach (var model in models)
        {
          measured[model] = histograms.TryGetValue(model, out var histogram) ? CameraFramings.Framing(model, histogram) : null;
        }

        var framings = storedFramings.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        foreach (var (model, framing) in measured)
        {
          if (framing is null)
          {
            framings.Remove(model);
          }
          else
          {
            framings[model] = framing;
          }
        }

        foreach (var item in items)
        {
          var file = files.GetValueOrDefault(item.ItemId);
          var profile = file is null ? null : profiles.GetValueOrDefault(file.RevisionId)?.Profile;
          zoomByItem[item.ItemId] = profile is null ? null : CameraFramings.ZoomStep(profile, framings);
        }
      }

      var changedFramings = measured
          .Where(entry => !Same(storedFramings.GetValueOrDefault(entry.Key), entry.Value))
          .ToArray();
      return command =>
      {
        var measuredAt = SourceFolders.FormatTimestamp(executor.clock());
        var changedItems = new List<string>();
        foreach (var (model, framing) in changedFramings)
        {
          var framingChanged = storedFramings.GetValueOrDefault(model)?.Framing != framing?.Framing;
          changedItems.AddRange(CaptureProfileStore.ApplyFraming(command, model, framing, measuredAt, framingChanged));
        }

        var results = items
            .Select(item => new StageItemResult(item.ItemId, new StageExecutionResult(
                Success: true,
                OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                  [CameraFramingField.Value] = modelByItem.GetValueOrDefault(item.ItemId) is { } model && measured.GetValueOrDefault(model) is { } framing
                      ? JsonSerializer.Serialize(framing.Framing)
                      : "none",
                  [ZoomStepField.Value] = zoomByItem.GetValueOrDefault(item.ItemId) is { } zoom ? CaptureProfileStore.FormatZoom(zoom) : "none",
                },
                MinnexItemId: minnexItemByItem.GetValueOrDefault(item.ItemId))))
            .ToList();
        if (executor.changeSink is { } sink && changedItems.Count > 0 && results.Count > 0)
        {
          var distinct = changedItems.Distinct(StringComparer.Ordinal).ToArray();
          results[^1] = results[^1] with { AfterCommit = () => sink.Publish(new LibraryChange(distinct, LibraryChangeCause.Sweep, Dimensions)) };
        }

        return results;
      };
    }

    public void Dispose()
    {
    }
  }

  private static bool Same(CameraFraming? stored, CameraFraming? measured) =>
      stored is null ? measured is null : measured is not null && stored.Framing == measured.Framing && stored.SampleCount == measured.SampleCount && stored.Source == measured.Source;
}
