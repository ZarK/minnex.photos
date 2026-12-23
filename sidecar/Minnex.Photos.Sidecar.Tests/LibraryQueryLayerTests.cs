/// <summary>The library query layer: the feed, the queries, the searches, the events and their routes.</summary>
internal static class LibraryQueryLayerTests
{
  public static async Task RunAsync()
  {
    await TestGroups.RunAsync(() => LibraryEventTests.RunAsync());
    TestGroups.Run(() => LibraryGridIndexTests.Run());
    await TestGroups.RunAsync(() => LibraryFeedTests.RunAsync());
    await TestGroups.RunAsync(() => LibraryQueryServiceTests.RunAsync());
    await TestGroups.RunAsync(() => FolderGroupingTests.RunAsync());
    await TestGroups.RunAsync(() => LibraryQueryRouteTests.RunAsync());
    await TestGroups.RunAsync(() => AppHostingTests.RunAsync());
    await TestGroups.RunAsync(() => LoopbackHttp2Tests.RunAsync());
    await TestGroups.RunAsync(() => McpServerTests.RunAsync());
    await TestGroups.RunAsync(() => EngineGuardTests.RunAsync());
    await TestGroups.RunAsync(() => CapabilityParityTests.RunAsync());
    await TestGroups.RunAsync(() => SurfacesDocsAndScalarTests.RunAsync());
    await TestGroups.RunAsync(() => MealTests.RunAsync());
    await TestGroups.RunAsync(() => GpuLeaseTests.RunAsync());
  }
}
