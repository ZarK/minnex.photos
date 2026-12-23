/// <summary>The time and place stories: tracks, workouts and their merge, inferred places, trips, special days, captions, chapters and weather.</summary>
internal static class StoriesTests
{
  public static async Task RunAsync()
  {
    TrackTests.Run();
    FitReaderTests.Run();
    TrackFileFormatTests.Run();
    WorkoutReaderTests.Run();
    WorkoutMergeTests.Run();
    TimelineExportTests.Run();
    WorkoutLinkTests.Run();
    PlaceInTimeTests.Run();
    TripTests.Run();
    SpecialDayTests.Run();
    SchoolHolidayTests.Run();
    ChapterTests.Run();
    await WeatherTests.RunAsync();
    await WeatherRetryTests.RunAsync();
  }
}
