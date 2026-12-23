/// <summary>Intent derivations, import progress, Tidy queries and the revision checks of every import.</summary>
internal static class W2CommandsTests
{
  public static void Run()
  {
    TestGroups.Run(() => RevisionCheckStageTests.Run());
    TestGroups.Run(() => IntentDerivationTests.Run());
    TestGroups.Run(() => ImportProgressTests.Run());
    TestGroups.Run(() => ImportLiveDataTests.Run());
    TestGroups.Run(() => TidyQueryTests.Run());
    TestGroups.Run(() => PetTests.Run());
    TestGroups.Run(() => DerivativeTests.Run());
  }
}
