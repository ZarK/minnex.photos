namespace Minnex.Photos.Pipeline;

/// <summary>
/// The stages of the time and place stories: reading track files, one workout per session, the
/// photos taken during workouts, trips, day summaries and weather. A track import job runs
/// <c>read_tracks</c> and <c>merge_workouts</c> over track files; a photo import or a derivation runs
/// <c>link_workouts</c>, <c>find_trips</c>, <c>summarize_days</c> and, when the user turned weather on,
/// <c>fetch_weather</c> over minnex items.
/// </summary>
public static class StoryStageContracts
{
  public static readonly StageId ReadTracksStageId = new("read_tracks");
  public static readonly StageId MergeWorkoutsStageId = new("merge_workouts");
  public static readonly StageId LinkWorkoutsStageId = new("link_workouts");
  public static readonly StageId FindTripsStageId = new("find_trips");
  public static readonly StageId SummarizeDaysStageId = new("summarize_days");
  public static readonly StageId WeatherFromCacheStageId = new("weather_from_cache");
  public static readonly StageId FetchWeatherStageId = new("fetch_weather");

  /// <summary>
  /// The path of a track file: a root input of the track import job, whose items are the files it
  /// was given. No stage produces it, so an import of photos never runs the track stages.
  /// </summary>
  public static readonly FieldName TrackFilePathField = new("track_file_path");

  public static readonly FieldName WorkoutSourceField = new("workout_source");
  public static readonly FieldName ActivitiesField = new("activities");
  public static readonly FieldName ActivityLinkField = new("activity_link");
  public static readonly FieldName TripIdField = new("trip_id");
  public static readonly FieldName DaySummaryField = new("day_summary");
  public static readonly FieldName WeatherReadingField = new("weather_reading");

  /// <summary>Whether the weather cache told a minnex item's weather (<c>settled</c>) or it needs a lookup (<c>lookup</c>).</summary>
  public static readonly FieldName WeatherFromCacheField = new("weather_from_cache");

  /// <summary>The root input fields the story stages add to a registry.</summary>
  public static IReadOnlyList<FieldName> RootInputFields { get; } = new[] { TrackFilePathField };

  public static IReadOnlyList<StageContract> All { get; } = new[]
  {
    CreateReadTracksContract(),
    CreateMergeWorkoutsContract(),
    CreateLinkWorkoutsContract(),
    CreateFindTripsContract(),
    CreateSummarizeDaysContract(),
    CreateWeatherFromCacheContract(),
    CreateFetchWeatherContract(),
  };

  /// <summary>The root of a track import: one item per track file, read on parallel lanes.</summary>
  public static StageContract CreateReadTracksContract() => new(
      ReadTracksStageId,
      new[] { TrackFilePathField },
      new[] { WorkoutSourceField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Read Tracks",
      "Reads GPX, TCX and FIT workouts, workout summaries and visit timelines.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 20,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 30);

  /// <summary>Keeps one workout per session over every workout source, then links the photos taken during the workouts that changed.</summary>
  public static StageContract CreateMergeWorkoutsContract() => new(
      MergeWorkoutsStageId,
      new[] { WorkoutSourceField },
      new[] { ActivitiesField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.ConvergenceSweep,
      ScopePolicy.LibraryWide,
      "Merge Workouts",
      "Keeps one workout per session and links the photos taken during it.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 70);

  /// <summary>Links each photo once: it waits for the copy decision when its job makes one, and leaves a copy to its photo.</summary>
  public static StageContract CreateLinkWorkoutsContract() => new(
      LinkWorkoutsStageId,
      new[] { PipelineReferenceStages.MinnexItemValuesField },
      new[] { ActivityLinkField },
      Array.Empty<FieldName>(),
      new[] { CopyStageContracts.CopyDecisionField },
      PipelineExecutionClass.ConvergenceSweep,
      ScopePolicy.SelectedPlusNeighbors,
      "Link Workouts",
      "Links photos to the workouts they were taken during and corrects camera clocks.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 70);

  /// <summary>
  /// Trips read each photo's merged time and place, so a photo takes part once its values are merged: a time that a
  /// rerun or a new copy changes reaches its trips in the same job. They tell the names of the places and the
  /// temperatures of their photos, so they wait for the place names and the weather a job makes.
  /// </summary>
  public static StageContract CreateFindTripsContract() => new(
      FindTripsStageId,
      new[] { ActivityLinkField, CopyStageContracts.EffectiveCaptureTimeField, CopyStageContracts.EffectiveLocationField },
      new[] { TripIdField },
      Array.Empty<FieldName>(),
      new[] { PipelineReferenceStages.PlaceIdField, WeatherReadingField },
      PipelineExecutionClass.ConvergenceSweep,
      ScopePolicy.LibraryWide,
      "Find Trips",
      "Finds the runs of photos taken away from home.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 80);

  /// <summary>
  /// A day's caption tells its trip, the names of the places its photos were taken at, whose place they were taken at and
  /// their weather, so it waits for the trips, the place names and the weather a job makes.
  /// </summary>
  public static StageContract CreateSummarizeDaysContract() => new(
      SummarizeDaysStageId,
      new[] { TripIdField },
      new[] { DaySummaryField },
      Array.Empty<FieldName>(),
      new[] { PipelineReferenceStages.PlaceIdField, WeatherReadingField },
      PipelineExecutionClass.ConvergenceSweep,
      ScopePolicy.SelectedPlusNeighbors,
      "Summarize Days",
      "Keeps each day's caption and chapter up to date.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 90);

  /// <summary>
  /// The weather the cache can tell, on parallel lanes and never online: a photo without a place or a date, or whose
  /// place and day are cached, gets its weather here. Only the others wait for a lookup. It runs once per photo: it
  /// waits for the copy decision when its job makes one.
  /// </summary>
  public static StageContract CreateWeatherFromCacheContract() => new(
      WeatherFromCacheStageId,
      new[] { PipelineReferenceStages.MinnexItemValuesField },
      new[] { WeatherFromCacheField },
      Array.Empty<FieldName>(),
      new[] { CopyStageContracts.CopyDecisionField },
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Weather from the cache",
      "Gives photos the weather already looked up for their area and day, and those without a place or a date their state.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 84);

  /// <summary>
  /// One lane with the weather service's rate limit, for the photos the cache could not tell; it sends nothing unless
  /// the user turned weather on, and checks the cache again before each request.
  /// </summary>
  public static StageContract CreateFetchWeatherContract() => new(
      FetchWeatherStageId,
      new[] { WeatherFromCacheField },
      new[] { WeatherReadingField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.ProviderBound,
      null,
      "Weather",
      "Looks up past weather at Open-Meteo for areas of about 5 km and dates, when weather is turned on.",
      StageCategory.ExternalEnrichment,
      EstimatedCostPerItem: 5,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 85);
}
