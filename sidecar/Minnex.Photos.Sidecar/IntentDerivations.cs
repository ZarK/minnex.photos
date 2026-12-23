namespace Minnex.Photos.Sidecar;

/// <summary>The kinds of intent writes, by what they make the engine compute again.</summary>
internal static class IntentWriteKind
{
  public const string CaptureTime = "capture_time";
  public const string Place = "place";
  public const string Route = "route";
  public const string FileCopies = "file_copies";
  public const string ShownCopy = "shown_copy";
  public const string StackCover = "stack_cover";
  public const string Text = "text";
  public const string Turn = "turn";
  public const string Sensitivity = "sensitivity";
  public const string Export = "export";
  public const string Favorite = "favorite";
  public const string Deferral = "deferral";
  public const string Collage = "collage";
  public const string Scan = "scan";
  public const string Album = "album";
  public const string PeopleRecords = "people_records";
  public const string LifeDates = "life_dates";
  public const string PersonMerge = "person_merge";
  public const string Relationships = "relationships";
  public const string Homes = "homes";
  public const string UserPlaces = "user_places";
  public const string SensitivitySetting = "sensitivity_setting";
  public const string CalendarSetting = "calendar_setting";
  public const string WeatherSetting = "weather_setting";
  public const string AppleHiddenSetting = "apple_hidden_setting";
  public const string PlaceNamesSetting = "place_names_setting";
  public const string FoodSetting = "food_setting";
  public const string AutoNamingSetting = "auto_naming_setting";
  public const string MeSetting = "me_setting";
  public const string FaceIntent = "face_intent";
  public const string PersonHidden = "person_hidden";
  public const string Pets = "pets";
}

/// <summary>
/// What each kind of write makes the engine compute again, in order, for the items it touched
/// (engine contract 4.4). The order follows the order the derivations depend on each other:
/// copies, times, route positions, places, people, special days, trips, then the facet leaves,
/// chapters and representatives. The names are the derivations a dispatcher runs; a change set
/// records the ones it queued.
/// </summary>
internal sealed class IntentDerivationPlan : IIntentDerivationPlan
{
  public static readonly IntentDerivationPlan Default = new(BuildDefault());

  private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> plan;

  public IntentDerivationPlan(IReadOnlyDictionary<string, IReadOnlyList<string>> plan)
  {
    this.plan = plan;
  }

  public IReadOnlyList<string> For(string writeKind) =>
      plan.TryGetValue(writeKind, out var derivations) ? derivations : Array.Empty<string>();

  /// <summary>The derivations of several write kinds, each once, in the order of the first write kind that queues it.</summary>
  public static IReadOnlyList<string> Union(IIntentDerivationPlan plan, IEnumerable<string> writeKinds)
  {
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var result = new List<string>();
    foreach (var writeKind in writeKinds)
    {
      foreach (var derivation in plan.For(writeKind))
      {
        if (seen.Add(derivation))
        {
          result.Add(derivation);
        }
      }
    }

    return result;
  }

  private static Dictionary<string, IReadOnlyList<string>> BuildDefault()
  {
    string[] captureTime =
    {
      "effective_time", "stack_membership", "inferred_place", "place_name", "weather", "workout_link",
      "special_days", "day_summaries", "trips", "leaves:date", "leaves:age", "leaves:day", "leaves:weather", "leaves:sun",
      "leaves:trip", "leaves:tidy", "chapters", "representatives",
    };
    string[] place =
    {
      "effective_location", "inferred_place", "place_name", "whose_place", "weather", "day_summaries", "trips", "leaves:place",
      "leaves:home", "leaves:weather", "leaves:trip", "leaves:workout", "leaves:tidy", "map_clusters", "representatives",
    };
    string[] fileCopies = { "canonical_copy", "merged_values" };
    string[] visualCopy = { "visual_copy" };
    string[] fileCopyLeaves = { "leaves:file", "leaves:detail", "leaves:tidy" };
    string[] pixelProducts = { "pixel_products" };
    string[] sensitivity =
    {
      "sensitivity_state", "veil", "pick_scores", "representatives", "counts", "covers", "portraits", "map_clusters",
    };
    // What the pages read when what is hidden changed: every page tells the photos it shows when it is read.
    string[] readSight = { "representatives", "counts", "map_clusters" };
    string[] faceIntent =
    {
      "face_owners", "people_in_items", "suggestions", "unknown_groups", "automatic_names", "person_averages",
      "portraits", "trips", "leaves:person", "leaves:age", "leaves:day", "leaves:home", "pick_scores", "chapters", "circles",
    };
    // A change about people records: the people are learnt again over the library, and what their photos tell (best
    // photos, days with their birthdays and names, trips) follows for the photos they are in and the days of their
    // dates, never for every photo of the library. A birth or death date moves their days, which every day is read
    // again for.
    string[] peopleRecords = { "names", "automatic_naming_limits", EngineDerivationRequests.PeopleStories };
    string[] lifeDates = { "names", "special_days", "automatic_naming_limits", "leaves:age", EngineDerivationRequests.PeopleStories };
    string[] peoplePhotos = { "trips", "pick_scores", "chapters", "leaves:day", "special_days" };
    return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
      [IntentWriteKind.CaptureTime] = captureTime,
      [IntentWriteKind.Place] = place,
      // A hand placement along a route counts like the item's own location; leaving out changes the workout link first.
      [IntentWriteKind.Route] = new[] { "workout_link" }.Concat(place).ToArray(),
      // A changed file copy set changes the merged values, and through them time and place. A merge
      // can change the shown copy and a split makes a minnex item without pixel products, so those
      // run too; a stage keeps a reading made from the revision the item still shows.
      [IntentWriteKind.FileCopies] = fileCopies.Concat(pixelProducts).Concat(captureTime).Concat(place).Concat(fileCopyLeaves).Distinct().ToArray(),
      // A new visual copy changes the picture only: its pixel products, what reads its faces, and the file, detail and Tidy leaves. No value is merged again, and no time or place work runs.
      [IntentWriteKind.ShownCopy] = visualCopy.Concat(pixelProducts).Concat(peoplePhotos).Concat(fileCopyLeaves).Distinct().ToArray(),
      [IntentWriteKind.StackCover] = new[] { "stack_tile", "representatives" },
      [IntentWriteKind.Text] = new[] { "leaves:ai", "text_search" },
      [IntentWriteKind.Turn] = new[] { "dimensions", "turned_renditions", "face_boxes", "leaves:file", "grid_layout" },
      [IntentWriteKind.Sensitivity] = sensitivity,
      // The level and the flagged display switch which stored state is in use, in one write over the states; the
      // pick score penalty moves with them. Nothing is worked out again photo by photo.
      [IntentWriteKind.SensitivitySetting] = readSight.Concat(new[] { "sensitivity_state", "veil" }).ToArray(),
      [IntentWriteKind.Export] = new[] { "leaves:export" },
      [IntentWriteKind.Favorite] = new[] { "leaves:favorite", "pick_scores", "covers", "representatives", "map_clusters" },
      [IntentWriteKind.Deferral] = new[] { "tidy_lists" },
      // A collage changes who the faces of the photo can be and who is in photos together.
      [IntentWriteKind.Collage] = new[] { "face_candidates", "circles" },
      // Manual scan marks and rejections update scan facets, tile borders, and Tidy -> Scans immediately.
      [IntentWriteKind.Scan] = new[] { "leaves:detail", "leaves:origin", "leaves:source", "leaves:tidy", "tidy_lists" },
      [IntentWriteKind.Album] = new[] { "album_aggregates" },
      [IntentWriteKind.PeopleRecords] = peopleRecords,
      [IntentWriteKind.LifeDates] = lifeDates,
      // A merge without face answers to move has no photos of its own: the best photos, days and trips of the merged
      // people's photos and dates follow once the people are learnt again, never every photo of the library.
      [IntentWriteKind.PersonMerge] = peopleRecords.Concat(faceIntent.Where(derivation => !peoplePhotos.Contains(derivation))).Distinct().ToArray(),
      [IntentWriteKind.Relationships] = new[] { "family_suggestions", "household_suggestions", "special_days", "face_candidates" },
      // The user's homes place the school region by date, so special days follow them.
      [IntentWriteKind.Homes] = new[] { "whose_place", "special_days", "leaves:home", "trips", "chapters", "tidy_candidates" },
      [IntentWriteKind.UserPlaces] = new[] { "place_name", "whose_place", "leaves:place", "leaves:home", "trips", "chapters", "tidy_candidates" },
      [IntentWriteKind.CalendarSetting] = new[] { "special_days", "day_summaries", "leaves:day" },
      [IntentWriteKind.WeatherSetting] = new[] { "fetch_weather" },
      // Which photos are kept out of sight moved, as when a person is hidden.
      [IntentWriteKind.AppleHiddenSetting] = readSight.Append("leaves:apple_hidden").ToArray(),
      // The names of every photo with names of its own in its metadata, and what tells them: day captions and trips.
      [IntentWriteKind.PlaceNamesSetting] = new[] { "place_name", "day_summaries", "trips", "leaves:place", "map_clusters", "representatives" },
      // The food work starts by itself from the switch, in small steps (MealBackfill): only the counts are read again.
      [IntentWriteKind.FoodSetting] = new[] { "counts" },
      [IntentWriteKind.AutoNamingSetting] = new[] { "automatic_names", "face_owners", "people_in_items", "leaves:person", "leaves:age" },
      [IntentWriteKind.FaceIntent] = faceIntent,
      // A hidden person is left out when a page is read, the places named after them with them; only the days of their
      // dates are made again.
      [IntentWriteKind.PersonHidden] = readSight.Append("leaves:person").Append("leaves:age").Append("leaves:home").Append(EngineDerivationRequests.HiddenPersonDays).ToArray(),
      // A pet's photos are the photos put with it: the pet dimension follows them, and the pet itself when it is named,
      // hidden or switched. A hidden pet's photos are left out when a page is read, as a hidden person's are.
      [IntentWriteKind.Pets] = readSight.Append("leaves:pet").Append("leaves:age").Append("pet_matches").ToArray(),
      [IntentWriteKind.MeSetting] = new[] { "whose_place", "special_days", "leaves:home", "trips", "family_suggestions", "chapters" },
    };
  }
}
