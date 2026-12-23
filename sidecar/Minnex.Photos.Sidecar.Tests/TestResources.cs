using Minnex.Node.Runtime;

/// <summary>
/// What a group needs that a clean checkout may not have: model packs and test media. A group that finds one missing
/// skips itself by name and reason, so a run says what it did not cover; it never passes as if it had run.
/// </summary>
internal static class TestResources
{
  /// <summary>Whether every pack is in the pack store (MINNEX_PACKS_DIR, else the user's).</summary>
  public static bool HasPacks(params string[] packIds) => MissingPacks(packIds).Length == 0;

  /// <summary>Skips the group when a pack is not in the pack store.</summary>
  public static void RequirePacks(params string[] packIds)
  {
    var missing = MissingPacks(packIds);
    if (missing.Length > 0)
    {
      throw new GroupSkippedException($"the model pack {string.Join(", ", missing)}");
    }
  }

  /// <summary>Skips the group when a folder of test media is absent, or empty, under testdata/corpora.</summary>
  public static void RequireCorpus(string repoRoot, string relativeFolder)
  {
    var folder = Path.Combine(repoRoot, "testdata", "corpora", relativeFolder);
    if (!Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any())
    {
      throw new GroupSkippedException($"the test media testdata/corpora/{relativeFolder.Replace(Path.DirectorySeparatorChar, '/')} (see scripts/testdata/setup-testdata.py)");
    }
  }

  private static string[] MissingPacks(string[] packIds)
  {
    var registry = new ModelRegistry(PackStoreRoot.Resolve());
    return packIds.Where(id => registry.Status(id).State == ModelInstallState.NotInstalled).ToArray();
  }
}

/// <summary>Thrown by a group that cannot run here; <see cref="TestGroups"/> counts it as skipped, not as passed or failed.</summary>
internal sealed class GroupSkippedException(string needs) : Exception($"needs {needs}")
{
  public string Needs { get; } = needs;
}
