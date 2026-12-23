using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

/// <summary>
/// Runs the test groups of a run: a failing group is reported and the run goes on, so one run names every failure.
/// MINNEX_SIDECAR_TEST_GROUPS (names, comma separated, any part of a group's name) runs only the groups named and the
/// groups inside a group named. MINNEX_SIDECAR_TEST_SHARD (<c>index/count</c>, 0-based) partitions top-level groups
/// deterministically across worker processes so the union of shards covers every group exactly once. At the end the
/// run lists its slowest groups and every failure.
/// </summary>
internal static class TestGroups
{
  public const string EnvironmentName = "MINNEX_SIDECAR_TEST_GROUPS";
  public const string ShardEnvironmentName = "MINNEX_SIDECAR_TEST_SHARD";
  public const string SummaryPathEnvironmentName = "MINNEX_SIDECAR_TEST_SUMMARY_PATH";

  // Slowest top-level groups ordered descending so shard assignment spreads them across distinct workers first.
  private static readonly string[] HeavyGroups =
  {
    "StoryStageTests",
    "HiddenSummaryTests",
    "LibraryMoveTests",
    "RawPairImportTests",
    "ExportJobTests",
    "AiTests",
    "LibraryIdentityTests",
    "FaceStageTests",
    "MediaContentSignatureTests",
    "FaceExpressionTests",
    "ItemNameAndFolderTests",
    "FolderRulesTests",
    "CompanionFilesImportTests",
    "ExportRoundTripTests",
    "StudioToolsTests",
    "ImportWithoutModelsTests",
    "TextReadingTests",
    "SidecarProcess",
    "W2CommandsTests",
    "IntentTests",
    "PeopleTests",
    "LibraryQueryLayerTests",
    "ReadingsTests",
    "CopiesTests",
    "CopyStagesTests",
    "FacetTests",
    "ExportPreviewTests",
  };

  private static readonly string[] Wanted = (Environment.GetEnvironmentVariable(EnvironmentName) ?? string.Empty)
      .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

  private static readonly (int Index, int Count)? Shard = ReadAndClearShard();
  private static readonly string? SummaryPath = ReadAndClearSummaryPath();
  private static readonly AsyncLocal<bool> InsideWanted = new();
  private static readonly AsyncLocal<int> Depth = new();
  private static readonly AsyncLocal<bool> InsideSelectedShard = new();
  private static readonly List<(string Name, TimeSpan Took)> Ran = new();
  private static readonly List<(string Name, Exception Error)> Failed = new();
  private static readonly List<(string Name, string Needs)> Skipped = new();
  private static readonly Stopwatch Whole = Stopwatch.StartNew();
  private static int nextOtherShardSlot;
  private static bool reported;

  /// <summary>Whether only some groups run.</summary>
  public static bool Filtered => Wanted.Length > 0;

  /// <summary>Whether the group of this name runs.</summary>
  public static bool Runs(string name) => !Filtered || InsideWanted.Value || IsWanted(name);

  /// <summary>
  /// Whether a top-level non-grouped section (such as <c>SidecarProcess</c>) runs in this process,
  /// honoring both <see cref="EnvironmentName"/> and <see cref="ShardEnvironmentName"/>.
  /// </summary>
  public static bool RunsTopLevel(string name) => Runs(name) && SelectTopLevelShard(name);

  public static void Run(Action run, [CallerArgumentExpression(nameof(run))] string expression = "") =>
      RunAsync(NameOf(expression), () => { run(); return Task.CompletedTask; }).GetAwaiter().GetResult();

  public static Task RunAsync(Func<Task> run, [CallerArgumentExpression(nameof(run))] string expression = "") =>
      RunAsync(NameOf(expression), run);

  /// <summary>Runs one group: when it fails, its failure is kept and the run goes on.</summary>
  public static async Task RunAsync(string name, Func<Task> run)
  {
    var topLevel = Depth.Value == 0;
    if (topLevel && !SelectTopLevelShard(name))
    {
      return;
    }

    if (!topLevel && Shard is not null && !InsideSelectedShard.Value)
    {
      return;
    }

    if (!Runs(name))
    {
      return;
    }

    var watch = Stopwatch.StartNew();
    var inShard = InsideSelectedShard.Value;
    InsideSelectedShard.Value = true;
    Depth.Value++;
    try
    {
      await run().ConfigureAwait(false);
    }
    catch (GroupSkippedException skipped)
    {
      Skip(name, skipped.Needs);
      return;
    }
    catch (Exception ex)
    {
      Failed.Add((name, ex));
      Console.WriteLine($"FAILED {name}: {ex.GetType().Name}: {ex.Message}");
    }
    finally
    {
      Depth.Value--;
      InsideSelectedShard.Value = inShard;
    }

    Ran.Add((name, watch.Elapsed));
  }

  /// <summary>
  /// Counts a group, or a part of one, that cannot run here and says what it needs. A skip is never a pass: the end of
  /// the run lists every skip, and the group is not among the groups that ran.
  /// </summary>
  public static void Skip(string name, string needs)
  {
    Skipped.Add((name, needs));
    Console.WriteLine($"SKIPPED {name}: needs {needs}");
  }

  public static void Group(Action run, [CallerArgumentExpression(nameof(run))] string expression = "") =>
      GroupAsync(NameOf(expression), () => { run(); return Task.CompletedTask; }).GetAwaiter().GetResult();

  public static Task GroupAsync(Func<Task> run, [CallerArgumentExpression(nameof(run))] string expression = "") =>
      GroupAsync(NameOf(expression), run);

  /// <summary>
  /// Runs a group made of groups, each run with <see cref="Run"/>: all of them when it is named, else only those named.
  /// </summary>
  public static async Task GroupAsync(string name, Func<Task> run)
  {
    var topLevel = Depth.Value == 0;
    if (topLevel && !SelectTopLevelShard(name))
    {
      return;
    }

    if (!topLevel && Shard is not null && !InsideSelectedShard.Value)
    {
      return;
    }

    var wanted = InsideWanted.Value;
    var inShard = InsideSelectedShard.Value;
    InsideWanted.Value = wanted || !Filtered || IsWanted(name);
    InsideSelectedShard.Value = true;
    Depth.Value++;
    try
    {
      await run().ConfigureAwait(false);
    }
    catch (GroupSkippedException skipped)
    {
      Skip(name, skipped.Needs);
    }
    catch (Exception ex)
    {
      Failed.Add((name, ex));
      Console.WriteLine($"FAILED {name}: {ex.GetType().Name}: {ex.Message}");
    }
    finally
    {
      Depth.Value--;
      InsideWanted.Value = wanted;
      InsideSelectedShard.Value = inShard;
    }
  }

  /// <summary>Keeps the failure of a part of the run that is not a group of its own.</summary>
  public static void Fail(string name, Exception error)
  {
    Failed.Add((name, error));
    Console.WriteLine($"FAILED {name}: {error.GetType().Name}: {error.Message}");
  }

  /// <summary>Lists the slowest groups and every failure, and sets the exit code: 1 when a group failed.</summary>
  public static void Report()
  {
    if (reported)
    {
      return;
    }

    reported = true;
    WriteSummaryFile();
    if (Ran.Count == 0 && Failed.Count == 0 && Skipped.Count == 0)
    {
      return;
    }

    Console.WriteLine();
    Console.WriteLine($"{Ran.Count} groups in {Whole.Elapsed.TotalSeconds:0} s. Slowest:");
    foreach (var (name, took) in Ran.OrderByDescending(group => group.Took).Take(15))
    {
      Console.WriteLine($"  {took.TotalSeconds,7:0.0} s  {name}");
    }

    if (Skipped.Count > 0)
    {
      Console.WriteLine();
      Console.WriteLine($"{Skipped.Count} groups skipped: {string.Join(", ", Skipped.Select(skip => skip.Name))}");
      foreach (var (name, needs) in Skipped)
      {
        Console.WriteLine($"  {name}: needs {needs}");
      }
    }

    if (Failed.Count == 0)
    {
      Console.WriteLine(Skipped.Count == 0 ? "All groups passed." : $"All groups that ran passed; {Skipped.Count} skipped.");
      return;
    }

    Console.WriteLine();
    Console.WriteLine($"{Failed.Count} failed:");
    foreach (var (name, error) in Failed)
    {
      Console.WriteLine($"--- {name}");
      Console.WriteLine(error.ToString());
    }

    Console.WriteLine();
    Console.WriteLine($"Run only these again: {EnvironmentName}={string.Join(",", Failed.Select(failure => failure.Name).Distinct())}");
    Environment.ExitCode = 1;
  }

  private static bool SelectTopLevelShard(string name)
  {
    if (Shard is not { } shard)
    {
      return true;
    }

    return AssignShard(name, shard.Count, ref nextOtherShardSlot) == shard.Index;
  }

  /// <summary>
  /// Assigns a top-level test group to a shard in <c>[0, shardCount)</c>. Known heavy groups use serpentine ordering
  /// across shards to keep makespan balanced; all other groups round-robin deterministically.
  /// </summary>
  internal static int AssignShard(string name, int shardCount, ref int nextOther)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
    var heavyIndex = Array.FindIndex(HeavyGroups, entry => string.Equals(entry, name, StringComparison.Ordinal));
    if (heavyIndex >= 0)
    {
      var band = heavyIndex / shardCount;
      var offset = heavyIndex % shardCount;
      return (band % 2) == 0 ? offset : shardCount - 1 - offset;
    }

    return nextOther++ % shardCount;
  }

  internal static (int Index, int Count)? ParseShard(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw))
    {
      return null;
    }

    var parts = raw.Split('/', StringSplitOptions.TrimEntries);
    if (parts.Length != 2
        || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
        || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
        || count < 1
        || index < 0
        || index >= count)
    {
      throw new ArgumentException($"{ShardEnvironmentName} must be '<index>/<count>' with 0 <= index < count; got '{raw}'.");
    }

    return (index, count);
  }

  private static (int Index, int Count)? ReadAndClearShard()
  {
    var parsed = ParseShard(Environment.GetEnvironmentVariable(ShardEnvironmentName));
    Environment.SetEnvironmentVariable(ShardEnvironmentName, null);
    return parsed;
  }

  private static string? ReadAndClearSummaryPath()
  {
    var path = Environment.GetEnvironmentVariable(SummaryPathEnvironmentName);
    Environment.SetEnvironmentVariable(SummaryPathEnvironmentName, null);
    return string.IsNullOrWhiteSpace(path) ? null : path;
  }

  private static void WriteSummaryFile()
  {
    if (string.IsNullOrWhiteSpace(SummaryPath))
    {
      return;
    }

    var path = SummaryPath;

    var directory = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(directory))
    {
      Directory.CreateDirectory(directory);
    }

    var payload = new
    {
      shard = Shard is { } s ? $"{s.Index}/{s.Count}" : null,
      elapsedSeconds = Math.Round(Whole.Elapsed.TotalSeconds, 3),
      ran = Ran.Select(entry => new { name = entry.Name, seconds = Math.Round(entry.Took.TotalSeconds, 3) }).ToArray(),
      skipped = Skipped.Select(entry => new { name = entry.Name, needs = entry.Needs }).ToArray(),
      failed = Failed.Select(entry => new { name = entry.Name, error = entry.Error.ToString() }).ToArray(),
    };
    File.WriteAllText(path, JsonSerializer.Serialize(payload));
  }

  private static bool IsWanted(string name) => Wanted.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase));

  // "() => PeopleTests.Run()" names the group PeopleTests; "() => StepOrderTests.EveryNewJob()" StepOrderTests.EveryNewJob.
  private static string NameOf(string expression)
  {
    var call = expression[(expression.IndexOf("=>", StringComparison.Ordinal) + 2)..].Trim();
    if (call.StartsWith("await ", StringComparison.Ordinal))
    {
      call = call["await ".Length..];
    }

    var end = call.IndexOf('(');
    var path = end < 0 ? call : call[..end];
    return path.EndsWith(".Run", StringComparison.Ordinal) ? path[..^".Run".Length]
        : path.EndsWith(".RunAsync", StringComparison.Ordinal) ? path[..^".RunAsync".Length]
        : path;
  }
}
