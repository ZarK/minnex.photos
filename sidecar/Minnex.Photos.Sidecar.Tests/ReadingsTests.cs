/// <summary>The image readings, sensitivity assessment and pick score tests, in one entry point.</summary>
internal static class ReadingsTests
{
  public static async Task RunAsync(string repoRoot)
  {
    TestGroups.Run(() => ImageReadingRuleTests.Run());
    await TestGroups.RunAsync(() => ImageReadingReferenceTests.RunAsync(repoRoot));
    TestGroups.Run(() => ImageSharpnessTests.Run(repoRoot));
    TestGroups.Run(() => SensitivityAssessmentTests.Run(repoRoot));
    TestGroups.Run(() => PickScoreTests.Run(repoRoot));
    await TestGroups.RunAsync(() => ReadingDataTests.RunAsync());
    await TestGroups.RunAsync(() => ImageReadingThroughputTests.RunAsync());
  }
}
