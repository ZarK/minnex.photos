/// <summary>The facet index and library query tests that run in the regular suite.</summary>
internal static class FacetTests
{
  public static void Run()
  {
    TestGroups.Run(() => OrdinalBitmapTests.Run());
    TestGroups.Run(() => FacetQueryTests.Run());
    TestGroups.Run(() => FacetIndexUpdateTests.Run());
    TestGroups.Run(() => FacetIndexSnapshotTests.Run());
  }
}
