using System.Globalization;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>A mark a copy or a rename left on a file name.</summary>
internal enum RenameMarker
{
  /// <summary>A number in brackets at the end: <c>IMG_1234 (1)</c>.</summary>
  NumberedSuffix,

  /// <summary>The prefix <c>Copy of </c>: <c>Copy of IMG_1234</c>.</summary>
  CopyPrefix,

  /// <summary>A name a sync service gave the file in place of its earlier name: <c>2019-06-15 14.32.10</c>.</summary>
  SyncServiceName,
}

/// <summary>The kind of a candidate folder after any sync-service root levels are removed.</summary>
internal enum FolderKind
{
  /// <summary>A folder with a name of its own (neither a date only nor a name a tool gives its folders).</summary>
  OwnName,

  /// <summary>The root of the source folder (<c>''</c>).</summary>
  Root,

  /// <summary>A folder whose last level names a date only, with no other text.</summary>
  DateOnly,

  /// <summary>A folder with a name a tool or camera card gives its folders.</summary>
  ToolGiven,
}

/// <summary>The file name of a minnex item without its extension, the file copy it came from and the rule that chose it.</summary>
internal sealed record ResolvedFileName(string Value, string FromFileCopyId, string Rule);

/// <summary>
/// The folder of a minnex item with '/' separators ('' at the root), the file copy it came from, the rule that chose
/// it and the sync-service root levels removed from the copy's folder, if any.
/// </summary>
internal sealed record ResolvedFolder(string Value, string FromFileCopyId, string Rule, string? RemovedSyncRoot = null);

/// <summary>File-name layouts written by sync and camera-upload services in place of a file's earlier name.</summary>
internal static class SyncServiceNames
{
  /// <summary>Catalog entry ids of sync and camera-upload service file-name layouts.</summary>
  public static IReadOnlyList<string> EntryIds { get; } =
  [
    "sync-utc-suffix",
    "onedrive-ios",
    "takeout-counter",
    "dropbox",
    "nextcloud-ios",
  ];

  private static readonly Regex[] Patterns = EntryIds
      .Select(id => PathDateCatalog.Get(id).Name ?? throw new InvalidOperationException($"Path date layout '{id}' has no name pattern."))
      .ToArray();

  /// <summary>True when <paramref name="stem"/> matches one of <see cref="EntryIds"/>.</summary>
  public static bool Matches(string stem)
  {
    ArgumentNullException.ThrowIfNull(stem);
    foreach (var pattern in Patterns)
    {
      if (pattern.IsMatch(stem))
      {
        return true;
      }
    }

    return false;
  }
}

/// <summary>Root folder prefixes created by sync services, removed from resolved folders at any depth.</summary>
internal static class SyncServiceRoots
{
  /// <summary>Folder levels of each sync-service root folder, in path order.</summary>
  public static IReadOnlyList<string[]> Roots { get; } =
  [
    ["Takeout"],
    ["Dropbox", "Camera Uploads"],
    ["Camera Uploads"],
    ["Jottacloud"],
    ["Synology"],
  ];

  private static readonly string[][] RootKeys = Roots
      .OrderByDescending(entry => entry.Length)
      .Select(entry => entry.Select(level => PathKeys.Key(level, ignoresCase: true)).ToArray())
      .ToArray();

  /// <summary>
  /// Removes every occurrence of any entry in <see cref="Roots"/> from <paramref name="folder"/> (ordinal, ignoring
  /// letter case, matching longest entry first). Returns the kept levels joined with '/' ('' when none remain) and
  /// the removed levels joined with '/', or the folder unchanged and null when nothing matched.
  /// </summary>
  public static (string Folder, string? Removed) WithoutRoot(string folder)
  {
    ArgumentNullException.ThrowIfNull(folder);
    if (folder.Length == 0)
    {
      return (string.Empty, null);
    }

    var levels = folder.Split('/');
    var keys = new string[levels.Length];
    for (var i = 0; i < levels.Length; i++)
    {
      keys[i] = PathKeys.Key(levels[i], ignoresCase: true);
    }

    List<string>? kept = null;
    List<string>? removed = null;
    var index = 0;
    while (index < levels.Length)
    {
      var matchedLength = MatchLength(keys, index);
      if (matchedLength > 0)
      {
        if (removed is null)
        {
          kept = new List<string>(levels.Length - matchedLength);
          for (var prev = 0; prev < index; prev++)
          {
            kept.Add(levels[prev]);
          }

          removed = new List<string>(matchedLength);
        }

        for (var offset = 0; offset < matchedLength; offset++)
        {
          removed.Add(levels[index + offset]);
        }

        index += matchedLength;
      }
      else
      {
        kept?.Add(levels[index]);
        index++;
      }
    }

    if (removed is null)
    {
      return (folder, null);
    }

    return (kept!.Count == 0 ? string.Empty : string.Join('/', kept), string.Join('/', removed));
  }

  private static int MatchLength(string[] keys, int index)
  {
    foreach (var root in RootKeys)
    {
      if (index + root.Length > keys.Length)
      {
        continue;
      }

      var matches = true;
      for (var offset = 0; offset < root.Length; offset++)
      {
        if (!string.Equals(keys[index + offset], root[offset], StringComparison.Ordinal))
        {
          matches = false;
          break;
        }
      }

      if (matches)
      {
        return root.Length;
      }
    }

    return 0;
  }
}

/// <summary>
/// The one file name of a minnex item, chosen from the names of all its file copies at their current paths, in every
/// state: a name without a rename marker before a name with one, and among equals the file copy found first.
/// </summary>
internal static partial class MinnexItemFileName
{
  /// <summary>The rule of a name without a rename marker.</summary>
  public const string NoMarkerRule = "no_rename_marker";

  /// <summary>The rule of a name chosen when every file copy's name has a rename marker.</summary>
  public const string MarkerRule = "rename_marker";

  private const string CopyPrefix = "Copy of ";

  /// <summary>The file name of a relative path without its extension: the text before its last '.', unless the name starts with it.</summary>
  public static string Stem(string relativePath)
  {
    var name = PathKeys.Split(relativePath).Name;
    var dot = name.LastIndexOf('.');
    return dot > 0 ? name[..dot] : name;
  }

  /// <summary>The rename marker of a file name without extension, or null when it has none.</summary>
  public static RenameMarker? MarkerOf(string stem)
  {
    ArgumentNullException.ThrowIfNull(stem);
    if (stem.Length > CopyPrefix.Length && stem.StartsWith(CopyPrefix, StringComparison.OrdinalIgnoreCase))
    {
      return RenameMarker.CopyPrefix;
    }

    if (NumberedSuffix().IsMatch(stem))
    {
      return RenameMarker.NumberedSuffix;
    }

    return SyncServiceNames.Matches(stem) ? RenameMarker.SyncServiceName : null;
  }

  /// <summary>The file name of a minnex item from its file copies; the chosen name is kept as it is, with its marker if it has one.</summary>
  public static ResolvedFileName Resolve(IReadOnlyList<FusionCopy> copies)
  {
    ArgumentNullException.ThrowIfNull(copies);
    if (copies.Count == 0)
    {
      throw new ArgumentException("A minnex item has at least one file copy.", nameof(copies));
    }

    var chosen = copies
        .Select(copy => (Copy: copy, Stem: Stem(copy.RelativePath)))
        .Select(candidate => (candidate.Copy, candidate.Stem, Marked: MarkerOf(candidate.Stem) is not null))
        .OrderBy(candidate => candidate.Marked)
        .ThenBy(candidate => candidate.Copy.FoundOrder)
        .ThenBy(candidate => candidate.Copy.FileCopyId, StringComparer.Ordinal)
        .First();
    return new ResolvedFileName(chosen.Stem, chosen.Copy.FileCopyId, chosen.Marked ? MarkerRule : NoMarkerRule);
  }

  [GeneratedRegex(@"^.*\S\s*\(\d+\)$", RegexOptions.CultureInvariant)]
  private static partial Regex NumberedSuffix();
}

/// <summary>
/// The one folder of a minnex item, chosen from the folders of all its file copies at their current paths, in every
/// state: sync-service roots are removed first, then folders with a name of their own or the source root come before
/// date-only and tool-given folders, and among equals the file copy found first wins.
/// </summary>
internal static class MinnexItemFolder
{
  /// <summary>The rule of a folder with a name of its own.</summary>
  public const string OwnNameRule = "own_name";

  /// <summary>The rule of the root of the source folder.</summary>
  public const string RootRule = "root";

  /// <summary>The rule of a folder whose name is a date only.</summary>
  public const string DateOnlyRule = "date_only";

  /// <summary>The rule of a folder with a name a tool gives its folders.</summary>
  public const string ToolGivenRule = "tool_given";

  private static readonly Regex YearPattern = PathDateCatalog.Get("year").Name!;

  private static readonly Regex[] DayPatterns =
  [
    PathDateCatalog.Get("iso-date").Name!,
    PathDateCatalog.Get("flat-yyyymmdd").Name!,
    PathDateCatalog.Get("dd-mon-yyyy").Name!,
    PathDateCatalog.Get("mon-dd-yyyy").Name!,
    PathDateCatalog.Get("dd.mm.yyyy").Name!,
  ];

  private static readonly Regex[] MonthPatterns =
  [
    PathDateCatalog.Get("named-month").Name!,
    PathDateCatalog.Get("iso-month").Name!,
  ];

  private static readonly string[] DateGroupNames = ["y", "y2", "yy", "mo", "mon", "d", "sep"];

  /// <summary>The folder part of a relative path, '' at the root.</summary>
  public static string FolderOf(string relativePath) => PathKeys.Split(relativePath).Folder;

  /// <summary>The kind of a folder path after sync-service root removal.</summary>
  public static FolderKind KindOf(string folder)
  {
    ArgumentNullException.ThrowIfNull(folder);
    if (folder.Length == 0)
    {
      return FolderKind.Root;
    }

    var levels = folder.Split('/');
    if (IsDateOnly(levels))
    {
      return FolderKind.DateOnly;
    }

    if (FolderDateParser.IsCardFolder(levels[^1]) || FolderDateParser.IsMastersSession(levels))
    {
      return FolderKind.ToolGiven;
    }

    return FolderKind.OwnName;
  }

  /// <summary>The folder of a minnex item from its file copies.</summary>
  public static ResolvedFolder Resolve(IReadOnlyList<FusionCopy> copies)
  {
    ArgumentNullException.ThrowIfNull(copies);
    if (copies.Count == 0)
    {
      throw new ArgumentException("A minnex item has at least one file copy.", nameof(copies));
    }

    var chosen = copies
        .Select(copy =>
        {
          var (folder, removed) = SyncServiceRoots.WithoutRoot(FolderOf(copy.RelativePath));
          var kind = KindOf(folder);
          return (Copy: copy, Folder: folder, Removed: removed, Kind: kind, Rank: RankOf(kind));
        })
        .OrderBy(candidate => candidate.Rank)
        .ThenBy(candidate => candidate.Copy.FoundOrder)
        .ThenBy(candidate => candidate.Copy.FileCopyId, StringComparer.Ordinal)
        .First();
    return new ResolvedFolder(chosen.Folder, chosen.Copy.FileCopyId, RuleOf(chosen.Kind), chosen.Removed);
  }

  private static int RankOf(FolderKind kind) => kind is FolderKind.OwnName or FolderKind.Root ? 0 : 1;

  private static string RuleOf(FolderKind kind) => kind switch
  {
    FolderKind.OwnName => OwnNameRule,
    FolderKind.Root => RootRule,
    FolderKind.DateOnly => DateOnlyRule,
    FolderKind.ToolGiven => ToolGivenRule,
    _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown folder kind."),
  };

  private static bool IsDateOnly(string[] levels)
  {
    var last = levels[^1];
    if (YearPattern.Match(last) is { Success: true } yearOnly && HasNoOtherText(last, yearOnly))
    {
      return true;
    }

    foreach (var pattern in DayPatterns)
    {
      if (pattern.Match(last) is { Success: true } dayMatch && HasNoOtherText(last, dayMatch))
      {
        var year = ParseGroup(dayMatch, "y");
        var month = dayMatch.Groups["mo"].Success
            ? ParseGroup(dayMatch, "mo")
            : PathDateCatalog.MonthOf(dayMatch.Groups["mon"].Value) ?? -1;
        var day = ParseGroup(dayMatch, "d");
        if (FolderDateParser.TryMoment(year, month, day, 0, 0, 0, out _))
        {
          return true;
        }
      }
    }

    foreach (var pattern in MonthPatterns)
    {
      if (pattern.Match(last) is { Success: true } monthMatch && HasNoOtherText(last, monthMatch))
      {
        var year = ParseGroup(monthMatch, "y");
        var month = monthMatch.Groups["mo"].Success
            ? ParseGroup(monthMatch, "mo")
            : PathDateCatalog.MonthOf(monthMatch.Groups["mon"].Value) ?? -1;
        if (FolderDateParser.TryMoment(year, month, 1, 0, 0, 0, out _))
        {
          return true;
        }
      }
    }

    if (levels.Length >= 2
        && FolderDateParser.YearLevel.Match(levels[^2]) is { Success: true } nestedMonthYear
        && FolderDateParser.MonthLevel.Match(last) is { Success: true } nestedMonth
        && HasNoOtherText(last, nestedMonth))
    {
      var year = ParseGroup(nestedMonthYear, "y");
      if (FolderDateParser.MonthOf(nestedMonth, year) is { } month
          && FolderDateParser.TryMoment(year, month, 1, 0, 0, 0, out _))
      {
        return true;
      }
    }

    if (levels.Length >= 3
        && FolderDateParser.YearLevel.Match(levels[^3]) is { Success: true } nestedDayYear
        && FolderDateParser.MonthLevel.Match(levels[^2]) is { Success: true } nestedDayMonth
        && HasNoOtherText(levels[^2], nestedDayMonth)
        && FolderDateParser.DayLevel.Match(last) is { Success: true } nestedDay
        && HasNoOtherText(last, nestedDay))
    {
      var year = ParseGroup(nestedDayYear, "y");
      if (FolderDateParser.MonthOf(nestedDayMonth, year) is { } month
          && FolderDateParser.TryMoment(year, month, ParseGroup(nestedDay, "d"), 0, 0, 0, out _))
      {
        return true;
      }
    }

    return false;
  }

  private static bool HasNoOtherText(string level, Match match)
  {
    var covered = new bool[level.Length];
    foreach (var groupName in DateGroupNames)
    {
      var group = match.Groups[groupName];
      if (!group.Success)
      {
        continue;
      }

      foreach (Capture capture in group.Captures)
      {
        var end = Math.Min(level.Length, capture.Index + capture.Length);
        for (var i = capture.Index; i < end; i++)
        {
          covered[i] = true;
        }
      }
    }

    for (var i = 0; i < level.Length; i++)
    {
      if (!covered[i] && !" .,-_()".Contains(level[i]))
      {
        return false;
      }
    }

    return true;
  }

  private static int ParseGroup(Match match, string group) =>
      match.Groups[group] is { Success: true } value ? int.Parse(value.Value, CultureInfo.InvariantCulture) : -1;
}
