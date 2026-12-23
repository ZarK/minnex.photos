using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using CapturePrecision = Minnex.Photos.Sidecar.CapturePrecision;

/// <summary>
/// The time zone of a place where the engine reads times: zone ids the runtime does not know and the nautical
/// zones; capture times read in the zone of their place, in fusion (with the items fused before the zones loaded
/// asked for again) and in the stories; track files and visits with their place's zone, a route that starts at sea,
/// the home and import zones; and the weather day of a moment written in UTC. The zones are the fixture outlines of
/// <see cref="TimeZoneTests"/> (Oslo covers 58–62° N, 5–12° E).
/// </summary>
internal static class TimeZoneStageTests
{
  // Positions off whole hundredths of a degree: fusion takes such a position for a stand-in an app wrote.
  private static readonly GeoPoint Oslo = new(60.01234, 8.01234);
  private static readonly GeoPoint Island = new(59.45123, -3.00123);
  private static readonly GeoPoint Sea = new(59.45123, -3.40123);

  private static void Check(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static void Equal<T>(T actual, T expected, string message) =>
      Check(EqualityComparer<T>.Default.Equals(actual, expected), $"{message} Expected {expected}, got {actual}.");

  public static void Run()
  {
    var zones = TimeZoneAreas.Load(Encoding.UTF8.GetBytes(TimeZoneTests.FixtureOutlines()));
    ZonesTheRuntimeDoesNotKnowAndNauticalZones();
    CaptureTimesTakeTheirZone();
    FusionReadsMomentsInTheZoneOfThePlace(zones);
    FusionAsksAgainForItemsFusedBeforeTheZonesLoaded(zones);
    TracksTakeTheZoneOfTheirFirstLandPosition(zones);
    TrackImportUsesPlacesBeforeTheImportZone(zones);
    WeatherReadsAUtcMomentInTheZoneOfItsLocation(zones);
    VisitsPlaceAUtcMomentByItsUtcTime();
    Console.WriteLine("Time-zone stage tests passed.");
  }

  private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

  private static void ZonesTheRuntimeDoesNotKnowAndNauticalZones()
  {
    Equal(StoryTimeZones.OffsetMinutes("Etc/GMT+3", Utc(2000, 1, 1, 12)), -180, "Etc/GMT+3 is UTC−3.");
    Equal(StoryTimeZones.OffsetMinutes("Etc/GMT+3", Utc(2000, 12, 1, 12)), -180, "A nautical zone has no daylight saving in any year.");
    Equal(StoryTimeZones.OffsetMinutes("Etc/GMT-14", Utc(2024, 7, 1, 12)), 840, "Etc/GMT-14 is UTC+14.");
    Equal(StoryTimeZones.OffsetMinutes("Etc/GMT", Utc(2024, 7, 1, 12)), 0, "Etc/GMT is UTC.");
    Equal(StoryTimeZones.OffsetMinutes("Europe/Oslo", Utc(2024, 7, 1, 12)), 120, "Oslo is UTC+2 in summer.");

    var before = StoryTimeZones.NameGroups;
    try
    {
      StoryTimeZones.NameGroups = null;
      Check(StoryTimeZones.Find("Test/Unlisted_Town") is null, "A zone the runtime does not know is unknown without the name groups.");
      StoryTimeZones.NameGroups = TimeZoneNameGroups.Parse(Encoding.UTF8.GetBytes("""{"Europe/Oslo":["Europe/Oslo","Test/Unlisted_Town","Europe/Stockholm"]}"""));
      Equal(StoryTimeZones.OffsetMinutes("Test/Unlisted_Town", Utc(2024, 7, 1, 12)), 120, "An unknown zone takes a zone of its group, with that zone's rules.");
      Equal(StoryTimeZones.OffsetMinutes("Test/Unlisted_Town", Utc(2024, 1, 1, 12)), 60, "The group's rules hold in winter too.");
      Check(StoryTimeZones.NameGroups.Alternatives("Test/Unlisted_Town").First() == "Europe/Oslo", "The zone standing for the group comes first.");
    }
    finally
    {
      StoryTimeZones.NameGroups = before;
    }

    var groups = TimeZoneNameGroups.Shipped;
    Check(groups.Count > 400 && groups.Alternatives("Europe/Oslo").Contains("Europe/Berlin"), "The builder's name groups load: Oslo has kept Berlin's clocks since 1970.");
  }

  private static FusedCaptureTime Moment(string local, int? offset = null, string precision = CapturePrecision.Datetime) =>
      new(local, offset, precision, CaptureTimeSource.Camera, "copy", MinnexItemFusion.SortKeyOf(local, precision), null, null, null, null, null, false);

  private static void CaptureTimesTakeTheirZone()
  {
    var video = CaptureTimeZones.Apply(Moment("2020-06-03T22:10:00.5"), "Europe/Oslo", utc: true);
    Check(video.Local == "2020-06-04T00:10:00.5" && video.OffsetMinutes == 120, $"A UTC moment becomes the zone's wall clock with its fraction and offset, got {video.Local} {video.OffsetMinutes}.");
    Equal(video.SortKey, MinnexItemFusion.SortKeyOf("2020-06-04T00:10:00.5", CapturePrecision.Datetime), "The capture order follows the local time.");
    var winter = CaptureTimeZones.Apply(Moment("2020-01-15T12:00:00"), "Europe/Oslo", utc: true);
    Check(winter.Local == "2020-01-15T13:00:00" && winter.OffsetMinutes == 60, "A winter UTC moment is an hour behind Oslo.");
    Equal(CaptureTimeZones.Apply(Moment("2020-06-03T14:00:00"), "Europe/Oslo", utc: false).OffsetMinutes, 120, "A wall clock without an offset takes the summer offset.");
    Equal(CaptureTimeZones.Apply(Moment("2020-01-03T14:00:00"), "Europe/Oslo", utc: false).OffsetMinutes, 60, "A wall clock without an offset takes the winter offset.");
    Equal(CaptureTimeZones.Apply(Moment("2020-03-29T02:30:00"), "Europe/Oslo", utc: false).OffsetMinutes, 60, "A time in the spring gap takes the standard offset.");
    Equal(CaptureTimeZones.Apply(Moment("2020-10-25T02:30:00"), "Europe/Oslo", utc: false).OffsetMinutes, 60, "A time in the autumn overlap takes the standard offset.");
    Equal(CaptureTimeZones.Apply(Moment("2020-06-03T14:00:00", 330), "Europe/Oslo", utc: false).OffsetMinutes, 330, "A written offset is kept.");
    var day = CaptureTimeZones.Apply(Moment("2020-06-03", null, CapturePrecision.Date), "Europe/Oslo", utc: true);
    Check(day.Local == "2020-06-03" && day.OffsetMinutes is null, "A day alone is not moved.");
    Equal(CaptureTimeZones.Apply(Moment("2020-06-03T14:00:00"), "Etc/GMT+3", utc: false).OffsetMinutes, -180, "At sea the nautical zone gives the offset.");

    var story = StoryItems.Time("2020-06-03T22:10:00Z", "datetime", null, "exif", zone: "Europe/Oslo");
    Check(story.Local == new DateTime(2020, 6, 4, 0, 10, 0) && story.OffsetMinutes == 120 && !story.UtcClock && story.Day == new DateOnly(2020, 6, 4), "The stories read a UTC moment in its zone: its day is the local day.");
    var unzoned = StoryItems.Time("2020-06-03T22:10:00Z", "datetime", null, "exif");
    Check(unzoned.UtcClock && unzoned.OffsetMinutes == 0 && unzoned.Day == new DateOnly(2020, 6, 3), "Without a zone a UTC moment keeps the UTC clock.");
    Equal(StoryItems.Time("2020-01-03T14:00:00", "datetime", null, "exif", zone: "Europe/Oslo").OffsetMinutes, 60, "A story wall clock takes the zone's offset.");
    Equal(StoryItems.Time("2020-06-03T14:00:00+05:30", "datetime", null, "exif", zone: "Europe/Oslo").OffsetMinutes, 330, "A story time keeps its written offset.");
    var writtenZero = StoryItems.Time("2020-06-03T14:00:00+00:00", "datetime", "UTC", "exif", zone: "Europe/Oslo");
    Check(writtenZero is { OffsetMinutes: 0, UtcClock: false } && writtenZero.Local == new DateTime(2020, 6, 3, 14, 0, 0), "A written +00:00 is a local clock with offset 0, as fusion keeps it, not a UTC moment to move.");
    var fusedZero = CaptureTimeZones.Apply(Moment("2020-06-03T14:00:00", 0), "Europe/Oslo", utc: false);
    Check(fusedZero.Local == "2020-06-03T14:00:00" && fusedZero.OffsetMinutes == 0, "Fusion keeps a written +00:00 as it is.");
    var user = StoryItems.Time("2020-06-03T22:10:00Z", "datetime", null, "exif", intentKind: "datetime", intentLocal: "2020-06-03T09:00:00", zone: "Europe/Oslo");
    Check(user.Local == new DateTime(2020, 6, 3, 9, 0, 0) && user.OffsetMinutes == 120 && user.Source == CaptureSource.User, "A time the user set is a wall clock in the zone.");
    var userUnzoned = StoryItems.Time("2020-06-03T22:10:00Z", "datetime", null, "exif", intentKind: "datetime", intentLocal: "2020-06-03T09:00:00");
    Check(userUnzoned.OffsetMinutes is null, "A time the user set never takes the UTC clock's offset.");
  }

  private static FuseMetadataStageExecutor FuseStage(CopyStageTestLibrary library, Func<Task<TimeZoneAreas?>> zones) =>
      new(library.DatabasePath, library.MinnexItems, library.Captures, library.Changes, library.Clock, library.Derivations, zones);

  private static void FusionReadsMomentsInTheZoneOfThePlace(TimeZoneAreas zones)
  {
    using var library = new CopyStageTestLibrary();
    var video = library.AddFile("video", "a/video.mov", CopyStageTestLibrary.Capture(time: "2020-06-03T22:10:00", utc: true), new ResolvedValuesSeed(CapturedAt: "2020-06-03T22:10:00Z", Latitude: Oslo.Latitude, Longitude: Oslo.Longitude));
    var winter = library.AddFile("winter", "a/winter.jpg", CopyStageTestLibrary.Capture(time: "2020-01-15T12:00:00"), new ResolvedValuesSeed(Latitude: Oslo.Latitude, Longitude: Oslo.Longitude));
    var away = library.AddFile("away", "a/away.mov", CopyStageTestLibrary.Capture(time: "2020-06-03T22:10:00", utc: true), new ResolvedValuesSeed(CapturedAt: "2020-06-03T22:10:00Z"));
    var written = library.AddFile("written", "a/written.jpg", CopyStageTestLibrary.Capture(time: "2020-06-03T14:00:00", offset: 330), new ResolvedValuesSeed(Latitude: Oslo.Latitude, Longitude: Oslo.Longitude));
    var sea = library.AddFile("sea", "a/sea.jpg", CopyStageTestLibrary.Capture(time: "2020-06-03T14:00:00"), new ResolvedValuesSeed(Latitude: Sea.Latitude, Longitude: Sea.Longitude));
    var results = library.Run(FuseStage(library, () => Task.FromResult<TimeZoneAreas?>(zones)), video, winter, away, written, sea);
    Check(results.All(result => result.Result.Success), "Every item fuses.");

    string Row(string id) => library.Scalar<string>(
        "SELECT captured_at_local || '|' || COALESCE(captured_at_offset, 'null') || '|' || COALESCE(json_extract(provenance, '$.timeZone'), 'none') FROM effective_values WHERE minnex_item_id = $id;",
        ("$id", id))!;
    Equal(Row("minnex_item_video"), "2020-06-04T00:10:00|120|Europe/Oslo", "A UTC video in Oslo is dated by Oslo's wall clock, on the next day.");
    Equal(library.Scalar<long>("SELECT captured_at_sort_key FROM effective_values WHERE minnex_item_id = 'minnex_item_video';"), CaptureSortKey.From(new DateTime(2020, 6, 4, 0, 10, 0)), "It sorts by its local time.");
    Equal(Row("minnex_item_winter"), "2020-01-15T12:00:00|60|Europe/Oslo", "A photo without an offset takes Oslo's winter offset.");
    Equal(Row("minnex_item_away"), "2020-06-03T22:10:00|0|none", "A UTC video without a place keeps the UTC clock.");
    Equal(Row("minnex_item_written"), "2020-06-03T14:00:00|330|Europe/Oslo", "A written offset is kept.");
    Equal(Row("minnex_item_sea"), "2020-06-03T14:00:00|0|Etc/GMT", "At sea the nautical zone gives the offset.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_time_zones;"), 4L, "Each item with a place keeps its zone for the stages to read.");
    Equal(library.Scalar<string>("SELECT zone FROM item_time_zones WHERE minnex_item_id = 'minnex_item_video';"), "Europe/Oslo", "The zone is the one fusion read the moment in.");

    using var connection = PipelineSqlite.OpenRead(library.DatabasePath);
    var stories = StoryItems.Load(connection, ["minnex_item_video", "minnex_item_away", "minnex_item_winter"]).ToDictionary(item => item.Id);
    Check(stories["minnex_item_video"].Time is { Local: var local, OffsetMinutes: 120, UtcClock: false } && local == new DateTime(2020, 6, 4, 0, 10, 0), "The stories read the video on Oslo's clock.");
    Check(stories["minnex_item_away"].Time is { OffsetMinutes: 0, UtcClock: true }, "The stories keep the UTC clock of a video without a place.");
    Check(stories["minnex_item_winter"].Time.OffsetMinutes == 60, "The stories read the photo's offset from its zone.");
    Check(CaptureTimeZones.RequestUnzoned(connection, library.Derivations) == 0, "Items fused with the zones are not asked for again.");
  }

  private static void FusionAsksAgainForItemsFusedBeforeTheZonesLoaded(TimeZoneAreas zones)
  {
    using var library = new CopyStageTestLibrary();
    var loading = new TaskCompletionSource<TimeZoneAreas?>();
    var item = library.AddFile("video", "a/video.mov", CopyStageTestLibrary.Capture(time: "2020-06-03T22:10:00", utc: true), new ResolvedValuesSeed(CapturedAt: "2020-06-03T22:10:00Z", Latitude: Oslo.Latitude, Longitude: Oslo.Longitude));
    library.Run(FuseStage(library, () => loading.Task), item);
    Equal(library.Scalar<string>("SELECT captured_at_local FROM effective_values WHERE minnex_item_id = 'minnex_item_video';"), "2020-06-03T22:10:00", "While the zones load, fusion does not wait: the moment keeps its written clock.");
    Check(!library.Derivations.AnyPending, "Nothing is asked for while the zones still load.");

    loading.SetResult(zones);
    using (var connection = PipelineSqlite.OpenRead(library.DatabasePath))
    {
      Equal(CaptureTimeZones.RequestUnzoned(connection, library.Derivations), 1, "Once loaded, the item fused without them is found.");
    }

    var taken = library.Derivations.Take(_ => false);
    Check(taken is [{ Derivation: EngineDerivationRequests.TimeZone, MinnexItemIds: ["minnex_item_video"] }], "It is asked for as the time-zone derivation.");
    Check(IntentDerivationRoutes.For(EngineDerivationRequests.TimeZone) is { Kind: DerivationRouteKind.Stages } route
        && route.StageIds[0].Value == "fuse_metadata" && route.StageIds.Any(stage => stage.Value == "fetch_weather") && route.StageIds.Any(stage => stage.Value == "summarize_days"),
        "The derivation fuses the item again and runs what follows its time.");
    library.Run(FuseStage(library, () => loading.Task), library.ItemFor("minnex_item_video"));
    Equal(library.Scalar<string>("SELECT captured_at_local FROM effective_values WHERE minnex_item_id = 'minnex_item_video';"), "2020-06-04T00:10:00", "Fused again, it is on Oslo's clock.");

    // Zones that finish loading between the pass and its commit ask for the items at once.
    var other = new CopyStageTestLibrary();
    try
    {
      var calls = 0;
      var late = other.AddFile("late", "a/late.jpg", CopyStageTestLibrary.Capture(time: "2020-06-03T14:00:00"), new ResolvedValuesSeed(Latitude: Oslo.Latitude, Longitude: Oslo.Longitude));
      other.Run(FuseStage(other, () => Interlocked.Increment(ref calls) == 1 ? new TaskCompletionSource<TimeZoneAreas?>().Task : Task.FromResult<TimeZoneAreas?>(zones)), late);
      Check(other.Derivations.Take(_ => false) is [{ Derivation: EngineDerivationRequests.TimeZone, MinnexItemIds: ["minnex_item_late"] }], "An item fused just before the zones loaded is asked for after its commit.");
    }
    finally
    {
      other.Dispose();
    }
  }

  private static void TracksTakeTheZoneOfTheirFirstLandPosition(TimeZoneAreas zones)
  {
    var summer = Utc(2024, 6, 1, 8);
    var tokyo = StoryTimeZones.Find("Asia/Tokyo");
    var none = new TrackTimeZones(() => zones, null, []);
    var home = new TrackTimeZones(() => zones, null, [new HomePeriod(Oslo)]);
    var imported = new TrackTimeZones(() => zones, tokyo, [new HomePeriod(Oslo)]);
    Equal(none.OffsetAt(Oslo, summer), 120, "A position takes its zone.");
    Equal(imported.OffsetAt(Oslo, summer), 120, "A position's zone comes before the import's zone.");
    Equal(none.OffsetAt(Sea, summer), 0, "At sea with no home or import zone: the nautical zone.");
    Equal(home.OffsetAt(Sea, summer), 120, "At sea: the home zone at that month.");
    Equal(imported.OffsetAt(Sea, summer), 120, "At sea: the home zone comes before the zone the import names.");
    Equal(new TrackTimeZones(() => zones, tokyo, []).OffsetAt(Sea, summer), 0, "At sea without a home: the nautical zone, not the import's zone.");
    Equal(home.OffsetAt(null, summer), 120, "Without a position: the home zone.");
    Equal(imported.OffsetAt(null, summer), 540, "Without a position: the import's zone.");
    Equal(none.OffsetAt(null, summer), (int)TimeZoneInfo.Local.GetUtcOffset(summer).TotalMinutes, "Without a position, home or import zone: the machine's zone.");
    var missing = new TrackTimeZones(() => null, null, [new HomePeriod(Oslo)]);
    Equal(missing.OffsetAt(Oslo, summer), (int)TimeZoneInfo.Local.GetUtcOffset(summer).TotalMinutes, "Without zone outlines the machine's zone holds.");
    Check(missing.OnLand(Sea), "Without zone outlines every position counts, so a route takes its first.");

    // A ferry from the sea to the island: the route takes the zone of its first position on land.
    var route = new[] { Sea, new GeoPoint(59.45, -3.3), Island }.Select(point => new RoutePoint(point.Latitude, point.Longitude, 0, null, null, null)).ToArray();
    Equal(TrackFiles.OffsetPosition(route, none.OnLand), Island, "The first position on land is where the offset is taken.");
    Equal(TrackFiles.OffsetPosition(route[..2], none.OnLand), Sea, "A route wholly at sea takes its first position.");
    Equal(TrackFiles.OffsetPosition(route, null), Sea, "Without a land test the first position holds.");

    var visit = new Visit("v1", "Harbour", null, Utc(2024, 6, 1, 8), Utc(2024, 6, 1, 9), null, null, Oslo, 10, "Rond");
    var zoned = ReadTracksStageExecutor.WithZone(visit, none);
    Check(zoned.OffsetMinutes == 120 && zoned.ZoneName == "Europe/Oslo", "A visit without an offset takes the zone at its place.");
    Check(ReadTracksStageExecutor.WithZone(visit with { OffsetMinutes = 60 }, none).OffsetMinutes == 60, "A visit's own offset is kept.");
    Check(ReadTracksStageExecutor.WithZone(visit with { Position = Sea }, home) is { OffsetMinutes: 120, ZoneName: "Europe/Oslo" }, "A visit at sea takes the home zone.");
  }

  private static void TrackImportUsesPlacesBeforeTheImportZone(TimeZoneAreas zones)
  {
    using var library = new StoryTestLibrary();
    var ferry = Path.Combine(library.TrackFolder, "ferry.gpx");
    // Starts at sea south of the island at 07:00 UTC and sails north onto it.
    File.WriteAllText(ferry, SyntheticTracks.Gpx(new SyntheticRoute(Utc(2024, 6, 1, 7), 59.20, -3.1, 200), name: "Ferry"));
    var visits = Path.Combine(library.TrackFolder, "timeline.csv");
    File.WriteAllText(visits, SyntheticTracks.VisitsCsv([("Café", Utc(2024, 6, 1, 11), Utc(2024, 6, 1, 12), Oslo.Latitude, Oslo.Longitude)]));
    var summary = Path.Combine(library.TrackFolder, "tracks-workouts-export.csv");
    File.WriteAllText(summary, "start_time,end_time,meters\n2024-06-01-17:42:10,2024-06-01-18:12:10,5000\n");
    var tokyo = JsonSerializer.SerializeToElement(new { timeZone = "Asia/Tokyo" });
    var read = library.RunOnFiles(new ReadTracksStageExecutor(timeZones: () => Task.FromResult<TimeZoneAreas?>(zones)), [ferry, visits, summary], tokyo);
    Check(read.All(result => result.Result.Success), $"Every file is read: {string.Join("; ", read.Select(result => result.Result.ErrorMessage))}");
    Equal(library.Scalar<long>("SELECT utc_offset_minutes FROM activity_sources WHERE format = 'gpx';"), 120L, "The route takes the zone of its first position on land, not the import's zone.");
    Equal(library.Scalar<long>("SELECT utc_offset_minutes FROM activity_sources WHERE format <> 'gpx';"), 540L, "A summary row without a position takes the import's zone.");
    Equal(library.Scalar<string>("SELECT utc_offset_minutes || '|' || zone_name FROM visits;"), "120|Europe/Oslo", "A visit written in UTC takes the zone at its place.");
  }

  private static void VisitsPlaceAUtcMomentByItsUtcTime()
  {
    var visit = new Stay(null, "v1", "Café", Utc(2024, 6, 1, 10), Utc(2024, 6, 1, 11), 120, Oslo, 10);
    var video = PlaceInputReader.MergedMoment("2024-06-01T10:30:00Z", "datetime", "quicktime");
    Check(video.UtcClock && video.OffsetMinutes == 0, "A merged value in UTC is on the UTC clock.");
    var placed = PlaceInTime.Infer([new PlaceInTimeItem(1, video)], [], _ => [], [visit]);
    Check(placed is [{ How: InferredPlaceSource.Visit }], "A UTC moment within a visit's UTC span is placed at the visit.");
    var photo = PlaceInTime.Infer([new PlaceInTimeItem(1, StoryCaptureTime.At(new DateTime(2024, 6, 1, 12, 30, 0)))], [], _ => [], [visit]);
    Check(photo is [{ How: InferredPlaceSource.Visit }], "A local clock is read with the visit's offset.");
    var zoned = PlaceInputReader.MergedMoment("2024-06-01T10:30:00Z", "datetime", "quicktime").WithZone("Europe/Oslo");
    Check(zoned is { UtcClock: false, OffsetMinutes: 120 } && zoned.Local == new DateTime(2024, 6, 1, 12, 30, 0), "With its place's zone the place inputs read it on the local clock.");
  }

  private static void WeatherReadsAUtcMomentInTheZoneOfItsLocation(TimeZoneAreas zones)
  {
    // A video at 22:10 UTC in a place on UTC+2 reads the 00:00 hour of the next local day, on that day's cell.
    var time = StoryItems.Time("2020-06-03T22:10:00Z", "datetime", null, "quicktime");
    var inferred = new InferredPlace(1, Oslo, InferredPlaceSource.Visit, null, null, "v1", 5, false, null, "Café");
    var item = new WeatherItem(1, time, Inferred: inferred);
    var need = new WeatherLocations([item], position => zones.ZoneAt(position.Latitude, position.Longitude)).Need(item);
    Check(need.Days is [var day] && day == new DateOnly(2020, 6, 4) && need.Local == new DateTime(2020, 6, 4, 0, 10, 0), $"The cell day is the local date of the inferred place: got {string.Join(",", need.Days)} at {need.Local}.");
    var unzoned = new WeatherLocations([item]).Need(item);
    Check(unzoned.Days is [var utcDay] && utcDay == new DateOnly(2020, 6, 3) && unzoned.Local == new DateTime(2020, 6, 3, 22, 10, 0), "Without zones the moment keeps its UTC clock.");
    var photo = new WeatherItem(2, StoryCaptureTime.At(new DateTime(2020, 6, 3, 22, 10, 0), CaptureSource.Camera, 120), Gps: Oslo);
    Check(new WeatherLocations([photo], position => zones.ZoneAt(position.Latitude, position.Longitude)).Need(photo).Local == new DateTime(2020, 6, 3, 22, 10, 0), "A wall-clock time is not moved.");
  }
}
