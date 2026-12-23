/// <summary>The people tests: face learning and people derivations; with scale, the measurements at library size.</summary>
internal static class PeopleTests
{
  public static void Run(bool scale = false)
  {
    TestGroups.Run(() => PeopleFaceLearningTests.Run());
    TestGroups.Run(() => PeopleDerivationTests.Run());
    TestGroups.Run(() => EmbeddedPersonNameTests.Run());
    TestGroups.Run(() => AnimalLearningTests.Run());
    TestGroups.Run(() => PeopleUndoTests.Run());
    TestGroups.Run(() => PeopleReviewBatchTests.Run());
    if (scale)
    {
      TestGroups.Run(() => PeopleScaleTests.Run());
    }
  }
}
