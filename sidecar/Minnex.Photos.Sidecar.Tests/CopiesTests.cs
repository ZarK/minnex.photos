/// <summary>
/// Look-alikes, copies, bursts and covers: the similar-items index, the same-shot score, copy detection and
/// merged values, and stacks with their covers.
/// </summary>
internal static class CopiesTests
{
  public static void Run(string repoRoot)
  {
    TestGroups.Run(() => EmbeddingNeighborTests.Run());
    TestGroups.Run(() => LookAlikeEvidenceTests.Run());
    TestGroups.Run(() => EmbeddingThemeTests.Run());
    TestGroups.Run(() => SameShotScoreTests.Run(repoRoot));
    TestGroups.Run(() => CopyDetectionTests.Run());
    TestGroups.Run(() => FileCopyMergeTests.Run());
    TestGroups.Run(() => VisualCopyScoreTests.Run());
    TestGroups.Run(() => BurstStackTests.Run());
    TestGroups.Run(() => StackLevelTests.Run());
    TestGroups.Run(() => RepresentativePickTests.Run());
  }
}
