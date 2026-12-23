/// <summary>
/// The location history: the chunk codec, the readers of every format, the Rond backup, the merge of a day,
/// placing photos from the timeline, and the location import through its stages and the engine. (Google's
/// timelines and the order of the place sources are also tested with the stories.)
/// </summary>
internal static class LocationTests
{
  public static void Run()
  {
    LocationCodecTests.Run();
    LocationReaderTests.Run();
    RondBackupTests.Run();
    TimelineMergeTests.Run();
    TimelinePlacingTests.Run();
    LocationImportTests.Run();
  }
}
