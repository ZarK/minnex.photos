using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// The place evidence of the library's other features read from a real library: what each feature's table gives,
/// and photos placed by a visit timeline and a workout route that came in through a track import.
/// </summary>
internal static class LibraryPlaceSourceTests
{
  public static void Run()
  {
    ReadsEachFeaturesEvidence();
    PlacesPhotosFromImportedVisitsAndRoutes();
  }

  private static void ReadsEachFeaturesEvidence()
  {
    using var library = new PlacesTestLibrary();
    var photo = library.AddItem("2021-05-17T14:30:00");
    var close = library.AddItem("2021-05-17T14:31:00");
    var closer = library.AddItem("2021-05-17T14:32:00");
    var far = library.AddItem("2021-05-17T14:33:00");
    library.Execute(
        "INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, near_duplicate_group, found_at) VALUES ($id, 'model', 'revision', $neighbors, NULL, '2026-01-01T00:00:00Z');",
        ("$id", photo),
        ("$neighbors", SimilarItemsStore.Encode([(library.Ordinal(close), 0.96f), (library.Ordinal(far), 0.90f), (library.Ordinal(closer), 0.97f)])));
    library.Execute(
        """
        INSERT INTO activity_links (minnex_item_id, activity_id, seconds_from_start, route_latitude, route_longitude, elevation_m, km_along, edge, clock_shift_minutes, off_m, left_out, places_item, updated_at)
        VALUES ($placed, 'activity_1', 60, 60.1, 10.1, NULL, 0.2, 0, 0, NULL, 0, 1, 'now'),
               ($edge, 'activity_1', 4000, 60.2, 10.2, NULL, 9.9, 1, 0, NULL, 0, 0, 'now');
        """,
        ("$placed", photo),
        ("$edge", far));
    library.Execute(
        """
        INSERT INTO item_route_intent (minnex_item_id, kind, activity_id, route_seconds, latitude, longitude, distance_km, elevation_m, clock_shift_minutes, change_id)
        VALUES ($placed, 'placed', 'activity_1', 120, 60.3, 10.3, 0.4, NULL, NULL, 'change_1'),
               ($excluded, 'excluded', 'activity_1', NULL, NULL, NULL, NULL, NULL, NULL, 'change_2');
        """,
        ("$placed", close),
        ("$excluded", far));
    library.Execute(
        """
        INSERT INTO visits (id, file_key, name, kind, arrival_utc, departure_utc, utc_offset_minutes, zone_name, latitude, longitude, accuracy_m, source_app) VALUES
          ('v#1', 'v', 'Hytta', 'Visit', '2021-05-17T10:00:00Z', '2021-05-17T11:00:00Z', 120, 'Europe/Oslo', 60.3, 10.0, 1, 'Rond'),
          ('v#2', 'v', 'Long', 'Visit', '2020-06-01T10:00:00Z', '2021-05-20T11:00:00Z', 120, 'Europe/Oslo', 60.3, 10.0, 1, 'Rond'),
          ('v#3', 'v', 'Before', 'Visit', '2021-05-16T10:00:00Z', '2021-05-16T11:00:00Z', 120, NULL, 60.3, 10.0, NULL, 'Rond');
        """);
    library.Execute(
        """
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
        VALUES ($id, 'model', 'vocabulary', 'policy', 'screenshot', 0.9, 0.1, '{}', 'revision', 1, 'now');
        """,
        ("$id", closer));

    var sources = new LibraryPlaceSources();
    using var connection = library.Open();
    string[] all = [photo, close, closer, far];
    var alikes = sources.LookAlikes(connection, all, 0.95f)[photo];
    Check(alikes.Select(alike => alike.MinnexItemId).SequenceEqual([closer, close]), "Look-alikes at the cosine or above come most similar first.");
    var routes = sources.RouteLinks(connection, all);
    Check(routes.Count == 1 && routes[photo] == ("activity_1", new GeoPoint(60.1, 10.1)), "Only a link whose route places the item is a route position.");
    var dragged = sources.RoutePositionsSetByTheUser(connection, all);
    Check(dragged.Count == 1 && dragged[close] == new GeoPoint(60.3, 10.3), "A placement the user made on a route is read; a leave-out is not a position.");
    var visits = sources.Stays(connection, Utc(2021, 5, 17, 9), Utc(2021, 5, 17, 12));
    Check(visits.Select(visit => visit.VisitId).SequenceEqual(["v#2", "v#1"]) && visits.All(visit => visit.Id is null), "Visits no stay was made of yet, overlapping the span, are read as stays of their own, a long one included, in arrival order.");
    Check(visits[1] is { Name: "Hytta", OffsetMinutes: 120, AccuracyMetres: 1 } && visits[1].ArrivalUtc == Utc(2021, 5, 17, 10), "A visit keeps its fields.");
    Check(sources.ContentTypes(connection, all).SequenceEqual([new KeyValuePair<string, string>(closer, "screenshot")]), "Content types come from the fast path's readings.");
    Check(sources.RouteLinks(connection, []).Count == 0 && sources.LookAlikes(connection, [], 0.95f).Count == 0, "No items, no evidence.");
  }

  /// <summary>
  /// A Rond visit export and a GPX run imported with read_tracks and merge_workouts: a photo taken during the visit
  /// is placed by the visit, a photo taken during the run by the route, through the place stage's own reading of
  /// the library.
  /// </summary>
  private static void PlacesPhotosFromImportedVisitsAndRoutes()
  {
    using var library = new PlacesTestLibrary();
    var hillside = GeodataTests.Hillside;
    var farmland = GeodataTests.Farmland;
    var named = library.AddItem("2020-01-01T09:00:00", hillside.Lat, hillside.Lon);
    var atVisit = library.AddItem("2021-05-17T14:30:00");
    var onRoute = library.AddItem("2021-05-17T18:15:00");

    var folder = Path.Combine(Path.GetDirectoryName(library.Path)!, "tracks");
    Directory.CreateDirectory(folder);
    var visits = Path.Combine(folder, "Visit Records.csv");
    var spot = (hillside.Lat + (100 / MetresPerDegree)).ToString("0.00000", CultureInfo.InvariantCulture);
    File.WriteAllText(visits, SyntheticRondExports.RondVisits(new[]
    {
      ("Hytta", Utc(2021, 5, 17, 12), Utc(2021, 5, 17, 13), "Europe/Oslo", spot, hillside.Lon.ToString("0.00000", CultureInfo.InvariantCulture)),
    }));
    var run = Path.Combine(folder, "evening.gpx");
    var route = new SyntheticRoute(Utc(2021, 5, 17, 16), farmland.Lat, farmland.Lon, 361, HeartRate: null);
    File.WriteAllText(run, SyntheticTracks.Gpx(route, name: "Evening run"));

    var jobParams = JsonSerializer.SerializeToElement(new { timeZone = "Europe/Oslo" });
    var files = new[] { visits, run }.Select((path, index) => new PipelineWorkItem($"work_track_{index}", index, path, null, null)).ToArray();
    var read = PipelineEngineTestSupport.RunLaneBatch(new ReadTracksStageExecutor(), library.Path, "job_places", "subtask_read_tracks", StoryStageContracts.ReadTracksStageId, files, jobParams);
    Check(read.All(result => result.Result.Success), "The visit export and the run are read.");
    PipelineEngineTestSupport.RunLaneBatch(new MergeWorkoutsStageExecutor(), library.Path, "job_places", "subtask_merge_workouts", StoryStageContracts.MergeWorkoutsStageId, files, jobParams);
    Equal(library.Scalar<long>("SELECT places_item FROM activity_links WHERE minnex_item_id = $id;", ("$id", onRoute)), 1L, "The run's route places the photo taken during it.");

    var sources = new LibraryPlaceSources();
    var name = new NamePlacesStageExecutor(library.Path, library.Geodata, () => sources, () => library.Changes);
    var infer = new PlaceInTimeStageExecutor(library.Path, () => sources, () => library.Changes);
    var items = PlacesTestLibrary.WorkItems([named, atVisit, onRoute]);
    PipelineEngineTestSupport.RunLaneBatch(name, library.Path, "job_places", "subtask_name_places", PipelineReferenceStages.NamePlacesStageId, items, default);
    PipelineEngineTestSupport.RunLaneBatch(infer, library.Path, "job_places", "subtask_place_in_time", PipelineReferenceStages.PlaceInTimeStageId, items, default);
    Equal(library.Scalar<string>("SELECT how || '|' || visit_name FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", atVisit)), "visit|Hytta", "The imported visit places the photo taken during it.");
    var workout = library.Scalar<string>("SELECT id FROM activities;");
    Equal(library.Scalar<string>("SELECT how || '|' || activity_id FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", onRoute)), "route|" + workout, "The imported route places the photo taken during the run.");
    Near(library.Scalar<double>("SELECT latitude FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", onRoute)), route.At(15 * 60).Latitude, 1e-4, "It sits where the route was 15 minutes into the run.");
  }
}
