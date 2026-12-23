using System.Globalization;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A time of day written as the leading number of a file name (<c>152300_img1234.jpg</c>,
/// <c>152300.jpg</c>, <c>15.23.00.jpg</c>). Such a number is low-confidence evidence: cameras and
/// tools number files the same way, and no camera firmware writes a bare time there. It gives a file
/// its time only under a day folder, and only when the folder's group of date folders has not shown
/// that its names disagree with camera times, and one of these holds: the group's camera times prove
/// the names (<see cref="PathTimeVerdicts"/>); the file's camera is proven to write its capture time
/// there (<see cref="CameraQuirks.NameTimeProven"/>); or the file's folder holds a series that reads
/// as times (<see cref="Series"/>). A lone file from an unproven camera in an unproven group gets
/// no time.
/// </summary>
public static class FileNameTimes
{
  /// <summary>The fewest shots with a leading number in one folder that make a series; one file alone is never trusted.</summary>
  public const int MinimumSeries = CameraQuirks.NameTimeSeriesMinimum;

  // Six digits at the start of the name, optionally with one separator repeated between the pairs,
  // and not followed by another digit: 152300_P1000123, 152300, 15.23.00 and 15-23-00 all start
  // with one; 1523001 and 20070803 do not.
  private static readonly Regex LeadingNumber = new(@"^(\d{2})([-_.]?)(\d{2})\2(\d{2})(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  /// <summary>A leading number read as a time of day, with the text it was read from.</summary>
  public readonly record struct FileNameTime(TimeSpan Time, string Text);

  /// <summary>
  /// The leading number of a name: its text, its six digits as a number, and its time of day, which
  /// is null when the number cannot be a time (hour 24 or more, minute or second 60 or more).
  /// </summary>
  public readonly record struct LeadingToken(string Text, int Number, TimeSpan? Time);

  /// <summary>
  /// The leading number of the name (without its extension), or null when it has none: a name that
  /// a catalog layout reads by itself (a date of its own, an id such as a UUID or a Facebook id, a
  /// counter) has no leading number.
  /// </summary>
  public static LeadingToken? Token(string fileName) => Token(fileName, out _);

  /// <summary>
  /// The leading number of the name; <paramref name="negative"/> is true when the name starts with
  /// six digits but a catalog layout names it an id, a counter or a bound (a named negative).
  /// </summary>
  public static LeadingToken? Token(string fileName, out bool negative)
  {
    negative = false;
    var stem = Stem(fileName);
    var match = LeadingNumber.Match(stem);
    if (!match.Success)
    {
      return null;
    }

    if (FilenameDateParser.NameAloneMatches(stem, out var notCapture))
    {
      negative = notCapture;
      return null;
    }

    var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    var minute = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
    var second = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
    var number = (hour * 10_000) + (minute * 100) + second;
    TimeSpan? time = hour <= 23 && minute <= 59 && second <= 59 ? new TimeSpan(hour, minute, second) : null;
    return new LeadingToken(match.Value, number, time);
  }

  /// <summary>True when the name (without its extension) starts with a six-digit leading number.</summary>
  public static bool HasLeadingNumber(string fileName) => Token(fileName) is not null;

  /// <summary>The leading number of the name as a time of day; null when it has none or it is not a time.</summary>
  public static FileNameTime? LeadingTime(string fileName) =>
      Token(fileName) is { Time: { } time } token ? new FileNameTime(time, token.Text) : null;

  /// <summary>
  /// True when the leading numbers of the file names of one folder are a series of times of day
  /// (<see cref="Series"/>), without the folder's own date.
  /// </summary>
  public static bool SeriesReadsAsTimes(IEnumerable<string> fileNamesInFolder) => Series(fileNamesInFolder, null).Passes;

  /// <summary>
  /// Checks the leading numbers of the file names of one folder. Names that differ only in their
  /// extension (a RAW file and its JPEG, a Live Photo's picture and video) are one shot. The series
  /// is rejected when a name is an id or a counter the catalog names (<c>negative</c>), when one
  /// number cannot be a time (<c>invalid</c>: then every number of the folder is a counter), when it
  /// has fewer than <see cref="MinimumSeries"/> shots (<c>few</c>), when at least half of the steps
  /// between the sorted numbers are +1 (<c>steps</c>: a counter), when a number is the folder's own
  /// date written short as YYMMDD, DDMMYY or MMDDYY (<c>date</c>), or when one number is shared by
  /// at least half the shots (<c>shared</c>: a roll or date prefix).
  /// </summary>
  /// <param name="folderDay">The day the folder names, for the date test; null when not known.</param>
  public static SeriesCheck Series(IEnumerable<string> fileNamesInFolder, DateOnly? folderDay)
  {
    ArgumentNullException.ThrowIfNull(fileNamesInFolder);
    var numbers = new List<int>();
    var texts = new HashSet<string>(StringComparer.Ordinal);
    var invalid = 0;
    var negatives = 0;
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var fileName in fileNamesInFolder)
    {
      if (!seen.Add(Stem(fileName)))
      {
        continue;
      }

      if (Token(fileName, out var negative) is not { } token)
      {
        negatives += negative ? 1 : 0;
        continue;
      }

      if (token.Time is null)
      {
        invalid++;
      }

      numbers.Add(token.Number);
      texts.Add(token.Number.ToString("D6", CultureInfo.InvariantCulture));
    }

    var shots = numbers.Count;
    string? rejection = null;
    if (negatives > 0 && shots > 0)
    {
      rejection = SeriesCheck.Negative;
    }
    else if (invalid > 0)
    {
      rejection = SeriesCheck.Invalid;
    }
    else if (shots < MinimumSeries)
    {
      rejection = SeriesCheck.Few;
    }
    else if (CountsUp(numbers))
    {
      rejection = SeriesCheck.Steps;
    }
    else if (folderDay is { } day && DateTexts(day).Any(texts.Contains))
    {
      rejection = SeriesCheck.Date;
    }
    else if (numbers.GroupBy(number => number).Max(group => group.Count()) * 2 >= shots)
    {
      rejection = SeriesCheck.Shared;
    }

    return new SeriesCheck(shots, invalid, rejection);
  }

  /// <summary>The certainty of a time from a series that no camera time confirms: it grows with the number of shots.</summary>
  public static double SeriesCertainty(int shots) => shots switch
  {
    >= 20 => 0.30,
    >= 5 => 0.25,
    _ => 0.20,
  };

  /// <summary>
  /// True when a trusted leading number of the file would join a day folder of its path as the
  /// time of day: the name has a leading time and no date of its own, and a day folder sits right
  /// above the file (camera card and format folders aside).
  /// </summary>
  public static bool JoinsDayFolder(string evidencePath) =>
      LeadingTime(Path.GetFileName(evidencePath)) is not null
      && FilenameDateParser.Read(evidencePath) is null
      && FolderDateParser.Find(evidencePath) is { IsDay: true, DirectlyAbove: true };

  /// <summary>True when at least two steps separate the sorted numbers and half of them or more are +1.</summary>
  private static bool CountsUp(IReadOnlyList<int> numbers)
  {
    var sorted = numbers.Distinct().Order().ToArray();
    var steps = sorted.Length - 1;
    if (steps < 2)
    {
      return false;
    }

    var plusOne = 0;
    for (var index = 1; index < sorted.Length; index++)
    {
      plusOne += sorted[index] - sorted[index - 1] == 1 ? 1 : 0;
    }

    return plusOne * 2 >= steps;
  }

  /// <summary>A day written short: YYMMDD, DDMMYY and MMDDYY.</summary>
  private static IEnumerable<string> DateTexts(DateOnly day)
  {
    var yy = (day.Year % 100).ToString("D2", CultureInfo.InvariantCulture);
    var mm = day.Month.ToString("D2", CultureInfo.InvariantCulture);
    var dd = day.Day.ToString("D2", CultureInfo.InvariantCulture);
    yield return yy + mm + dd;
    yield return dd + mm + yy;
    yield return mm + dd + yy;
  }

  private static string Stem(string fileName) => Path.GetFileNameWithoutExtension(Path.GetFileName(fileName));
}

/// <summary>
/// The leading numbers of one folder: how many shots start with one, how many of them cannot be a time, and
/// why the folder is no series of times; null <paramref name="Rejection"/> when it is one.
/// </summary>
public sealed record SeriesCheck(int Shots, int InvalidNumbers, string? Rejection)
{
  public const string Negative = "negative";
  public const string Invalid = "invalid";
  public const string Few = "few";
  public const string Steps = "steps";
  public const string Date = "date";
  public const string Shared = "shared";

  /// <summary>True when the leading numbers read as a series of times.</summary>
  public bool Passes => Rejection is null;
}
