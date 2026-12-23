namespace Minnex.Photos.Pipeline;

/// <summary>
/// The stages of the location history: a location import job reads location files with <c>read_locations</c>,
/// which commits as it reads and emits an item per commit, and <c>merge_timeline</c> merges the UTC days those
/// commits changed. A track import job also runs <c>merge_timeline</c> after <c>merge_workouts</c>, so visit
/// timelines it reads and changed workout routes reach the merged timeline. <c>merge_timeline</c> takes its items
/// from whichever of the two its job enables as a gate: <see cref="TimelineInputField"/> in a location import,
/// <see cref="StoryStageContracts.ActivitiesField"/> in a track import.
/// </summary>
public static class LocationStageContracts
{
  public static readonly StageId ReadLocationsStageId = new("read_locations");
  public static readonly StageId MergeTimelineStageId = new("merge_timeline");

  /// <summary>An item that changed the inputs of UTC days of the timeline; its value is how many days.</summary>
  public static readonly FieldName TimelineInputField = new("timeline_input");

  /// <summary>The merged days of the timeline, after a pass merged the days that were dirty.</summary>
  public static readonly FieldName TimelineDaysField = new("timeline_days");

  public static IReadOnlyList<StageContract> All { get; } = new[]
  {
    CreateReadLocationsContract(),
    CreateMergeTimelineContract(),
  };

  /// <summary>The root of a location import: a generator over the job's location files, committing as it reads.</summary>
  public static StageContract CreateReadLocationsContract() => new(
      ReadLocationsStageId,
      Array.Empty<FieldName>(),
      new[] { TimelineInputField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Read Locations",
      "Reads location histories: Google timelines, phone and logger tracks, Rond backups and long GPX or FIT logs.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 20,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 30);

  /// <summary>
  /// Merges each changed UTC day of the timeline from every source, and finds the stays and moves of it. Its items
  /// only wake it: the location reading's commits, or the track files after <c>merge_workouts</c>.
  /// </summary>
  public static StageContract CreateMergeTimelineContract() => new(
      MergeTimelineStageId,
      Array.Empty<FieldName>(),
      new[] { TimelineDaysField },
      Array.Empty<FieldName>(),
      new[] { TimelineInputField, StoryStageContracts.ActivitiesField },
      PipelineExecutionClass.ConvergenceSweep,
      ScopePolicy.LibraryWide,
      "Merge Timeline",
      "Merges each day of the location history from its sources, and finds where you stayed and how you moved.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 70);
}
