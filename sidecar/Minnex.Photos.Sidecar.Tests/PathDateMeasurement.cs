using System.Globalization;
using Minnex.Photos.Sidecar;

/// <summary>
/// Counts what the path date parsers read from the file names and folders of the given roots, or
/// of listings of paths (one per line), with no file opened: the catalog layouts of the names, the
/// folder layouts, the leading numbers and their series per folder. Prints counts only, never a
/// name or a path.
/// </summary>
internal static class PathDateMeasurement
{
  private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
  {
    ".jpg", ".jpeg", ".png", ".heic", ".heif", ".tif", ".tiff", ".gif", ".bmp", ".webp", ".dng", ".cr2", ".cr3", ".nef", ".arw", ".rw2", ".orf", ".raf",
    ".mov", ".mp4", ".m4v", ".mts", ".m2ts", ".avi", ".3gp", ".mkv", ".wmv", ".mpg", ".insv", ".jxl", ".avif",
  };

  public static void Run(IReadOnlyList<string> roots)
  {
    foreach (var root in roots)
    {
      var files = File.Exists(root)
          ? File.ReadLines(root).Where(line => line.Length > 0 && !line.Contains("/@eaDir/", StringComparison.Ordinal) && !line.Contains("/.@__thumb/", StringComparison.Ordinal))
          : Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System });
      Measure(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), files.Where(path => MediaExtensions.Contains(Path.GetExtension(path))).ToArray());
    }
  }

  private static void Measure(string label, string[] files)
  {
    var names = new SortedDictionary<string, int>(StringComparer.Ordinal);
    var folders = new SortedDictionary<string, int>(StringComparer.Ordinal);
    var series = new SortedDictionary<string, int>(StringComparer.Ordinal);
    var shapes = new Dictionary<string, int>(StringComparer.Ordinal);
    int tokens = 0, validTokens = 0, dayDirectly = 0, bounds = 0, tokenInDay = 0, seriesTimes = 0;
    foreach (var group in files.GroupBy(path => Path.GetDirectoryName(path) ?? string.Empty, StringComparer.OrdinalIgnoreCase))
    {
      var fileNames = group.Select(Path.GetFileName).OfType<string>().ToArray();
      var folder = FolderDateParser.Find(group.First());
      var day = folder is { IsDay: true } ? DateOnly.FromDateTime(folder.Value) : (DateOnly?)null;
      var check = FileNameTimes.Series(fileNames, day);
      if (check.Shots > 0 || check.InvalidNumbers > 0)
      {
        Add(series, (check.Rejection ?? "passes") + (folder is { IsDay: true, DirectlyAbove: true } ? " (day folder right above)" : " (no day folder right above)"));
      }

      foreach (var path in group)
      {
        var name = FilenameDateParser.Read(path);
        if (name is null && Path.GetFileNameWithoutExtension(path).Count(char.IsAsciiDigit) >= 6)
        {
          shapes[Shape(Path.GetFileNameWithoutExtension(path))] = shapes.GetValueOrDefault(Shape(Path.GetFileNameWithoutExtension(path))) + 1;
        }

        Add(names, name is null ? "(none)" : name.Pattern.GivesDate ? $"{name.Pattern.Id} [{(name.Pattern.IsCapture ? "capture" : "bound")}]" : $"{name.Pattern.Id} [never]");
        Add(folders, folder is null ? "(none)" : $"{folder.Pattern.Id} {folder.Precision}{(folder.Bound ? " bound" : string.Empty)}");
        dayDirectly += folder is { IsDay: true, DirectlyAbove: true } ? 1 : 0;
        bounds += folder is { Bound: true } ? 1 : 0;
        if (name is null && FileNameTimes.Token(Path.GetFileName(path)) is { } token)
        {
          tokens++;
          validTokens += token.Time is not null ? 1 : 0;
          var joins = folder is { IsDay: true, DirectlyAbove: true };
          tokenInDay += joins ? 1 : 0;
          seriesTimes += joins && token.Time is not null && check.Passes ? 1 : 0;
        }
      }
    }

    Console.WriteLine($"== {label}: {files.Length.ToString(CultureInfo.InvariantCulture)} media files");
    Console.WriteLine($"   leading numbers {tokens}, reading as times {validTokens}, under a day folder right above {tokenInDay}, given a time by an unproven series {seriesTimes}; day folders right above {dayDirectly}; bound folders {bounds}");
    Print("names", names);
    Print("folders", folders);
    Print("folder series", series);
    Console.WriteLine("   unmatched names with six or more digits, by shape:");
    foreach (var (shape, count) in shapes.OrderByDescending(entry => entry.Value).Take(12))
    {
      Console.WriteLine($"     {count,9} {shape}");
    }
  }

  /// <summary>The shape of a name: letters as a, digits as 9, anything else kept; never the name itself.</summary>
  private static string Shape(string stem) =>
      new(stem.Select(character => char.IsAsciiDigit(character) ? '9' : char.IsLetter(character) ? 'a' : character).ToArray());

  private static void Add(SortedDictionary<string, int> counts, string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

  private static void Print(string title, SortedDictionary<string, int> counts)
  {
    Console.WriteLine($"   {title}:");
    foreach (var (key, count) in counts.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal))
    {
      Console.WriteLine($"     {count,9} {key}");
    }
  }
}
