/// <summary>
/// The goals for the order of the engine's work, as behaviour of the engine. Each goal states one decision in
/// its name and in its failure, and fails until the engine keeps it; a goal the engine keeps moves into the group its
/// area belongs to. Every goal runs, and the group fails naming each goal the engine does not keep yet.
/// MINNEX_SIDECAR_TEST_GOAL runs only the goals whose names contain it.
/// </summary>
internal static class GoalTests
{
  public static async Task RunAsync(string repoRoot)
  {
    var goals = new (string Name, Func<Task> Run)[]
    {
      ("Library entry gate: a photo enters once its own steps are done, right after, without waiting for the import", async () => LibraryEntryTests.APhotoEntersTheLibraryOnceItsOwnStepsAreDoneRightAfterAndWithoutWaitingForTheImport(await CopiesImport.RunAsync(repoRoot))),
      ("Library entry gate: a failed optional step does not hold a photo back", async () => LibraryEntryTests.AFailedOptionalStepDoesNotHoldAPhotoBack(await TextFailsImport.RunAsync(repoRoot))),
      ("Once per photo after the merge: place names and weather run once per photo after its merged values", async () => PlaceAfterMergeTests.PlaceNamesAndWeatherRunOncePerPhotoAfterItsMergedValues(await CopiesImport.RunAsync(repoRoot))),
      ("Browser close safe: an undo whose page closes part-way still undoes the whole import", async () => SafeCloseTests.AnUndoWhosePageClosesPartWayStillUndoesTheWholeImport(await ClosedUndo.RunAsync(repoRoot))),
    };
    var only = Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_GOAL");
    var failed = new List<string>();
    foreach (var (name, run) in goals.Where(goal => string.IsNullOrWhiteSpace(only) || goal.Name.Contains(only, StringComparison.OrdinalIgnoreCase)))
    {
      var clock = System.Diagnostics.Stopwatch.StartNew();
      try
      {
        await run();
        Console.WriteLine($"Goal kept ({clock.Elapsed.TotalSeconds:F1} s): {name}");
      }
      catch (Exception exception)
      {
        failed.Add(name);
        Console.WriteLine($"Goal not kept ({clock.Elapsed.TotalSeconds:F1} s): {name}");
        Console.WriteLine($"  {exception.GetBaseException().Message}");
      }
    }

    if (failed.Count > 0)
    {
      throw new InvalidOperationException($"{failed.Count} goal(s) not kept yet: {string.Join("; ", failed)}.");
    }
  }

  private static Task Sync(Action goal)
  {
    goal();
    return Task.CompletedTask;
  }
}
