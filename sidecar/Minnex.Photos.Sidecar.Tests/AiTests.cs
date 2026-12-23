/// <summary>The tests of the image reading stages, their derivations, filter dimensions, detail part, intent evidence and reference priors.</summary>
internal static class AiTests
{
  public static async Task RunAsync(string repoRoot)
  {
    await TestGroups.RunAsync(() => AiFastPathTests.RunAsync(repoRoot));
    TestGroups.Run(() => AiSensitivityTests.Run(repoRoot));
    TestGroups.Run(() => SensitivityCheckFailureTests.Run());
    await TestGroups.RunAsync(() => AiFacetAndDetailTests.RunAsync(repoRoot));
    await TestGroups.RunAsync(() => AiModelStageTests.RunAsync(repoRoot));
    await TestGroups.RunAsync(() => ReferencePriorTests.RunAsync(repoRoot));
  }
}
