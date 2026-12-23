/// <summary>
/// One photo, one tile, as stages: similar items, the dHash index, copy detection with Live Photo and
/// RAW pairs, the early joining of near-duplicates, merged and effective values, bursts and their
/// covers, and the commands, queries and facets built on them.
/// </summary>
internal static class CopyStagesTests
{
  public static void Run(string repoRoot)
  {
    TestGroups.Run(() => FindSimilarStageTests.Run());
    TestGroups.Run(() => FuseMetadataStageTests.Run());
    TestGroups.Run(() => ChooseVisualCopyStageTests.Run());
    TestGroups.Run(() => MinnexItemNamesTests.Run());
    TestGroups.Run(() => DhashSegmentStoreTests.Run());
    TestGroups.Run(() => DetectDuplicatesStageTests.Run());
    TestGroups.Run(() => VersionStatementTests.Run());
    TestGroups.Run(() => EditedVersionsTests.Run());
    TestGroups.Run(() => DetectDuplicatesStageTests.RunOnCorpus(repoRoot));
    TestGroups.Run(() => JoinNearDuplicatesStageTests.Run());
    TestGroups.Run(() => DetectStacksStageTests.Run());
    TestGroups.Run(() => FindStackLevelsStageTests.Run());
    TestGroups.Run(() => FileNameWordsTests.Run());
    TestGroups.Run(() => CopiesQueryTests.Run());
  }
}
