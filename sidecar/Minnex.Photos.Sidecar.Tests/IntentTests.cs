/// <summary>Every user intent test: the change log, the commands, the registry, albums, settings and history.</summary>
internal static class IntentTests
{
  public static async Task RunAsync()
  {
    TestGroups.Run(() => IntentLogTests.Run());
    TestGroups.Run(() => IntentItemCommandTests.Run());
    TestGroups.Run(() => IntentPeopleTests.Run());
    TestGroups.Run(() => IntentPlaceTests.Run());
    TestGroups.Run(() => IntentAlbumTests.Run());
    TestGroups.Run(() => IntentSettingsTests.Run());
    TestGroups.Run(() => IntentHistoryTests.Run());
    TestGroups.Run(() => IntentTargetTests.Run());
    TestGroups.Run(() => IntentIdentityTests.Run());
    TestGroups.Run(() => IntentWriteTurnTests.Run());
    await TestGroups.RunAsync(() => IntentEndpointTests.RunAsync());
  }
}
