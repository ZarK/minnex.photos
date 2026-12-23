using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>How the engine brings one derivation of a write up to date.</summary>
internal enum DerivationRouteKind
{
  /// <summary>Pipeline stages run again for the affected minnex items.</summary>
  Stages,

  /// <summary>A filter dimension's leaves or an index follow the changed values: the change is published.</summary>
  Leaves,

  /// <summary>A query computes it when it is read (counts, clusters, representatives, lists); nothing runs.</summary>
  OnRead,
}

/// <summary>One derivation and what runs it.</summary>
/// <param name="StageIds">The stages that recompute it, in the order they run (<see cref="DerivationRouteKind.Stages"/>).</param>
/// <param name="Dimension">The filter dimension or index that follows it (<see cref="DerivationRouteKind.Leaves"/>).</param>
internal sealed record DerivationRoute(string Derivation, DerivationRouteKind Kind, IReadOnlyList<StageId> StageIds, string? Dimension = null);

/// <summary>
/// Maps the derivation names of the intent derivation plan (engine contract 4.4) to the stages of
/// the stage graph (engine contract 2.2) that compute them, to the filter dimensions whose leaves
/// follow, or to the queries that compute them on read. A name the table does not know is
/// reported, never guessed.
/// </summary>
internal static class IntentDerivationRoutes
{
  public const string LeavesPrefix = "leaves:";

  private static readonly StageId ResolveMetadata = new("resolve_metadata");
  private static readonly StageId ClassifyCapture = new("classify_capture");
  private static readonly StageId DetectDuplicates = new("detect_duplicates");
  private static readonly StageId FuseMetadata = new("fuse_metadata");
  private static readonly StageId DetectStacks = new("detect_stacks");
  private static readonly StageId FindStackLevels = new("find_stack_levels");
  private static readonly StageId PlaceInTime = new("place_in_time");
  private static readonly StageId NamePlaces = new("name_places");
  private static readonly StageId WeatherFromCache = new("weather_from_cache");
  private static readonly StageId FetchWeather = new("fetch_weather");
  private static readonly StageId LinkWorkouts = new("link_workouts");
  private static readonly StageId MergeTimeline = new("merge_timeline");
  private static readonly StageId SummarizeDays = new("summarize_days");
  private static readonly StageId FindTrips = new("find_trips");
  private static readonly StageId ReadImage = new("read_image");
  private static readonly StageId RecognizeMeal = new("recognize_meal");
  private static readonly StageId AssessSensitivity = new("assess_sensitivity");
  private static readonly StageId ScoreItems = new("score_items");
  private static readonly StageId LearnPeople = new("learn_people");
  private static readonly StageId MatchFaces = new("match_faces");
  private static readonly StageId FindSimilar = new("find_similar");
  private static readonly StageId UpdateStatistics = new("update_statistics");
  private static readonly StageId FindCircles = new("find_circles");
  private static readonly StageId StoreLibraryPaths = new("store_library_paths");

  /// <summary>
  /// The pixel products of a minnex item, which a new shown copy makes again (engine contract 1.0
  /// rule 1), with what follows them: its similar photos after its new embedding, the matching and
  /// naming of its new faces, and the pick score that follows its readings and sensitivity. They
  /// start with the previews, which a shown revision without them gets first: a file that joined a
  /// photo by its bytes and is shown by a photo of its own after a split or a move was never
  /// decoded. A shown revision with current previews is not decoded again.
  /// </summary>
  private static readonly StageId[] PixelStages =
  {
    PipelineReferenceStages.GenerateThumbnailsStageId,
    new("analyze_color"),
    new("embed_image"),
    new("store_copy_descriptors"),
    FindSimilar,
    new("read_image"),
    AiStages.DetectSensitivityStageId,
    new("read_text"),
    new("detect_faces"),
    new("read_faces"),
    new("detect_pets"),
    MatchFaces,
    LearnPeople,
    AssessSensitivity,
    ScoreItems,
  };

  private static readonly IReadOnlyDictionary<string, DerivationRoute> Routes = Build();

  /// <summary>The route of a derivation, or null for a name the table does not know.</summary>
  public static DerivationRoute? For(string derivation)
  {
    if (Routes.TryGetValue(derivation, out var route))
    {
      return route;
    }

    return derivation.StartsWith(LeavesPrefix, StringComparison.Ordinal) && derivation.Length > LeavesPrefix.Length
        ? new DerivationRoute(derivation, DerivationRouteKind.Leaves, Array.Empty<StageId>(), derivation[LeavesPrefix.Length..])
        : null;
  }

  private static Dictionary<string, DerivationRoute> Build()
  {
    var routes = new Dictionary<string, DerivationRoute>(StringComparer.Ordinal);
    void Stages(string derivation, params StageId[] stageIds) => routes[derivation] = new DerivationRoute(derivation, DerivationRouteKind.Stages, stageIds);
    void OnRead(string derivation) => routes[derivation] = new DerivationRoute(derivation, DerivationRouteKind.OnRead, Array.Empty<StageId>());

    // Merged and effective values of the minnex item: canonical copy, time, location, pixel size after a turn.
    Stages("effective_time", FuseMetadata);
    Stages("effective_location", FuseMetadata);
    Stages("canonical_copy", FuseMetadata);
    Stages("merged_values", FuseMetadata);
    Stages("dimensions", FuseMetadata);
    // The file the user chose shows the photo; its values are not merged again.
    Stages("visual_copy", CopyStageContracts.ChooseVisualCopyStageId);
    Stages("pixel_products", PixelStages);
    // A file copy's capture time from new file-name time evidence, and what follows the item's time.
    Stages(
        EngineDerivationRequests.FileNameTimes,
        ResolveMetadata, ClassifyCapture, FuseMetadata, DetectStacks, FindStackLevels, PlaceInTime, NamePlaces, WeatherFromCache, FetchWeather, LinkWorkouts, SummarizeDays, FindTrips);
    Stages(EngineDerivationRequests.CaptureProfile, ClassifyCapture);
    // Copies found again by changed rules, the time a photo of several files takes, and what follows its time and faces.
    Stages(
        EngineDerivationRequests.CopyRules,
        DetectDuplicates, FuseMetadata, DetectStacks, FindStackLevels, PlaceInTime, NamePlaces, WeatherFromCache, FetchWeather, LinkWorkouts, SummarizeDays, FindTrips, LearnPeople);
    // The time a photo of several files takes by changed time rules, and what follows its time; or only the rules it was chosen by.
    Stages(EngineDerivationRequests.CopyTimes, FuseMetadata, DetectStacks, FindStackLevels, PlaceInTime, NamePlaces, WeatherFromCache, FetchWeather, LinkWorkouts, SummarizeDays, FindTrips);
    Stages(EngineDerivationRequests.CopyTimeRules, FuseMetadata);
    // A photo whose file moved or was renamed takes its file name and folder from the paths again.
    Stages(EngineDerivationRequests.ItemFolders, FuseMetadata);
    // A photo whose shown file changed rules choose again, and what follows its values; its new file's pixel products
    // follow from the merge.
    Stages(EngineDerivationRequests.ShownFiles, FuseMetadata, DetectStacks, FindStackLevels, PlaceInTime, NamePlaces, WeatherFromCache, FetchWeather, LinkWorkouts, SummarizeDays, FindTrips);
    // A place named again by other naming rules, and the day captions and trips that tell its name.
    Stages(EngineDerivationRequests.PlaceNames, NamePlaces, SummarizeDays, FindTrips);
    Stages(EngineDerivationRequests.ImageTags, ReadImage, UpdateStatistics);
    Stages(EngineDerivationRequests.Meals, RecognizeMeal);
    Stages(EngineDerivationRequests.ImageReadings, ReadImage, AssessSensitivity, ScoreItems);
    Stages(EngineDerivationRequests.FaceAttributes, FaceStageContracts.ReadFacesStageId);
    // The sensitivity check of photos it has not checked, or checked without the detector: the classifier's reading,
    // the detector's, the check and the pick score that reads it. A reading that is there already is not made again.
    Stages(EngineDerivationRequests.SensitivityCheck, new StageId("embed_image"), ReadImage, AiStages.DetectSensitivityStageId, AssessSensitivity, ScoreItems);
    // What remains after an undone import: its stacks, places and their names, days, trips, similar photos
    // and the library's reading statistics, which the photos taken out counted in. People and pets are rebuilt
    // once by PeopleService.ForgetRemoved.
    Stages(EngineDerivationRequests.ImportUndone, DetectStacks, FindStackLevels, PlaceInTime, NamePlaces, SummarizeDays, FindTrips, FindSimilar, UpdateStatistics);
    Stages(EngineDerivationRequests.StoryRules, SummarizeDays, FindTrips);
    Stages(EngineDerivationRequests.TracksUndone, MergeTimeline, LinkWorkouts, PlaceInTime, NamePlaces, WeatherFromCache, FetchWeather, SummarizeDays, FindTrips);
    // A capture time read in the time zone of the item's place, and what follows the item's time.
    Stages(EngineDerivationRequests.TimeZone, FuseMetadata, DetectStacks, FindStackLevels, PlaceInTime, NamePlaces, WeatherFromCache, FetchWeather, LinkWorkouts, SummarizeDays, FindTrips);
    // A photo's place from a changed day of the location history, and the weather, day captions and trip temperatures that follow it.
    Stages(EngineDerivationRequests.TimelinePlaces, PlaceInTime, WeatherFromCache, FetchWeather, SummarizeDays, FindTrips);
    // A photo the photos around it placed again: its place name, weather, day caption and the places and temperatures
    // of its trip follow, never its place.
    Stages(EngineDerivationRequests.NeighbourPlaces, NamePlaces, WeatherFromCache, FetchWeather, SummarizeDays, FindTrips);
    // The best photos, days and trips of the photos people are in and of the days of their dates, after the people changed.
    Stages(EngineDerivationRequests.PeopleStories, ScoreItems, SummarizeDays, FindTrips);
    Stages(EngineDerivationRequests.HiddenPersonDays, SummarizeDays);
    Stages(EngineDerivationRequests.DaysAndTrips, SummarizeDays, FindTrips);
    Stages(EngineDerivationRequests.WorkoutStories, SummarizeDays, FindTrips);
    Stages("stack_membership", DetectStacks, FindStackLevels);
    Stages("stack_tile", DetectStacks, FindStackLevels);
    Stages("covers", DetectStacks, FindStackLevels);
    // The stacks above bursts again after the rules they were made by changed (StackLevelRules).
    Stages(EngineDerivationRequests.StackLevels, FindStackLevels);
    Stages("inferred_place", PlaceInTime);
    Stages("place_name", NamePlaces);
    Stages("whose_place", NamePlaces);
    // The weather of photos, after their time or place changed or once the service can be reached again, and the
    // weather of their day captions and trips.
    Stages("weather", WeatherFromCache, FetchWeather, SummarizeDays, FindTrips);
    // The weather of every photo, once weather is turned on or off: the weather stages ask for the days and trips of the
    // photos whose weather they changed, so only those are made again.
    Stages("fetch_weather", WeatherFromCache, FetchWeather);
    Stages("workout_link", LinkWorkouts);
    Stages("special_days", SummarizeDays);
    Stages("day_summaries", SummarizeDays);
    Stages("chapters", SummarizeDays);
    Stages("trips", FindTrips);
    Stages("sensitivity_state", AssessSensitivity);
    Stages("veil", AssessSensitivity);
    Stages("pick_scores", ScoreItems);
    Stages(EngineDerivationRequests.PickScoresRefresh, ScoreItems, DetectStacks, FindStackLevels);
    foreach (var derivation in new[]
    {
      "face_owners", "people_in_items", "suggestions", "unknown_groups", "automatic_names", "person_averages",
      "portraits", "names", "automatic_naming_limits", "face_candidates",
    })
    {
      Stages(derivation, LearnPeople);
    }

    // Faces folded from other files: matched again first, so the faces that went leave the learning state.
    Stages(EngineDerivationRequests.FoldedFaces, MatchFaces, LearnPeople);

    // The photos put with a pet or taken out: the pets' faces are learnt again with the faces of people.
    Stages("pet_matches", LearnPeople);
    // Photos whose tags name a cat or a dog and that have no current detection: the animals are found, matched and learnt.
    Stages(PetDetectionRules.Derivation, new StageId("detect_pets"), MatchFaces, LearnPeople);

    Stages("circles", FindCircles);

    // The previews of a library made before, stored relative to its folder (LibraryPathRules).
    Stages(EngineDerivationRequests.LibraryPaths, StoreLibraryPaths);
    // Previews whose files are gone are made again; the step decodes only the photos whose files are missing.
    Stages(EngineDerivationRequests.Previews, PipelineReferenceStages.GenerateThumbnailsStageId);

    // The title and caption search index follows the changed values like a dimension.
    routes["text_search"] = new DerivationRoute("text_search", DerivationRouteKind.Leaves, Array.Empty<StageId>(), "text");

    // Computed by the queries that show them (engine contract 3.3). Face boxes are turned with the
    // stored turn when they are read (open question 13: no detection on the upright picture yet).
    foreach (var derivation in new[]
    {
      "representatives", "map_clusters", "counts", "grid_layout", "turned_renditions", "face_boxes",
      "tidy_lists", "tidy_candidates", "album_aggregates", "family_suggestions", "household_suggestions",
    })
    {
      OnRead(derivation);
    }

    return routes;
  }
}
