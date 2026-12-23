using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The words a person wrote in a file name ("Swimming clear bay after Aigina"), without what cameras,
/// apps and copying put there, and the file's counter. They are a hint for Tidy and a title
/// suggestion only; they never decide which file copies are one photo, a stack or a value.
/// </summary>
internal static partial class FileNameWords
{
  private const string ResourceName = "Minnex.Photos.Sidecar.Vocabularies.file-name-boilerplate.json";
  private const string Vowels = "aeiouæøåäöüéèáàíóú";
  private static readonly Lazy<HashSet<string>> Boilerplate = new(LoadBoilerplate);

  /// <summary>
  /// The file's own name: the last segment of its relative path without the extension, and without
  /// the "YYYY-Month-D_HH-MM-SS(.fff)_WxH_" an older tool wrote in front.
  /// </summary>
  public static string OwnName(string? relativePath)
  {
    var name = (relativePath ?? string.Empty).Split('/')[^1];
    return OwnNameOf(Extension().Replace(name, string.Empty));
  }

  /// <summary>
  /// A minnex item's own name from its stored file name (which already has no extension): removes
  /// only the "YYYY-Month-D_HH-MM-SS(.fff)_WxH_" an older tool wrote in front, keeping any dots.
  /// </summary>
  public static string OwnNameOf(string? fileName) =>
      fileName is null ? string.Empty : ToolPrefix().Replace(fileName, string.Empty);

  /// <summary>
  /// The words of an own name a person wrote, joined by spaces, or an empty text when there are none
  /// worth showing: the first "Geo-" segment left out, split where a lower-case letter meets a
  /// capital and at anything that is not a letter; words of 3 or more letters that are not
  /// boilerplate and not all capitals, with a vowel share of 0.2 or more; shown only when one has 5
  /// or more letters or two have 4 or more.
  /// </summary>
  public static string Words(string? ownName)
  {
    if (string.IsNullOrEmpty(ownName))
    {
      return string.Empty;
    }

    var text = Geo().Replace(ownName, " ", 1);
    text = CamelCase().Replace(text, "$1 $2");
    var words = NotLetters().Split(text)
        .Where(word => word.Length >= 3 && !Boilerplate.Value.Contains(word.ToLowerInvariant()) && word != word.ToUpperInvariant())
        .Where(word => VowelShare(word) >= 0.2)
        .ToArray();
    if (!words.Any(word => word.Length >= 5) && words.Count(word => word.Length >= 4) < 2)
    {
      return string.Empty;
    }

    return string.Join(' ', words);
  }

  /// <summary>The last run of 2 or more digits in an own name as a number, which orders photos; null without one.</summary>
  public static double? Counter(string? ownName)
  {
    var runs = DigitRuns().Matches(ownName ?? string.Empty);
    return runs.Count > 0 ? double.Parse(runs[^1].Value, NumberStyles.None, CultureInfo.InvariantCulture) : null;
  }

  /// <summary>
  /// The share of vowels in a word; "y" counts only in a word with another vowel, so random letters
  /// ("tfcvhw") are no word.
  /// </summary>
  private static double VowelShare(string word)
  {
    var lower = word.ToLowerInvariant();
    var vowels = lower.Count(letter => Vowels.Contains(letter, StringComparison.Ordinal));
    return vowels == 0 ? 0 : (vowels + lower.Count(letter => letter == 'y')) / (double)word.Length;
  }

  private static HashSet<string> LoadBoilerplate()
  {
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
        ?? throw new InvalidOperationException($"The embedded word list '{ResourceName}' is missing.");
    using var document = JsonDocument.Parse(stream);
    return document.RootElement.GetProperty("groups").EnumerateArray()
        .SelectMany(group => group.GetProperty("words").EnumerateArray().Select(word => word.GetString()!.ToLowerInvariant()))
        .ToHashSet(StringComparer.Ordinal);
  }

  [GeneratedRegex(@"^\d{4}-[A-Za-z]+-\d{1,2}_\d{2}-\d{2}-\d{2}(?:\.\d+)?_\d+x\d+_", RegexOptions.CultureInvariant)]
  private static partial Regex ToolPrefix();

  [GeneratedRegex(@"\.[^.]+$", RegexOptions.CultureInvariant)]
  private static partial Regex Extension();

  [GeneratedRegex("Geo-[^_]+", RegexOptions.CultureInvariant)]
  private static partial Regex Geo();

  [GeneratedRegex("([a-zæøå])([A-ZÆØÅ])", RegexOptions.CultureInvariant)]
  private static partial Regex CamelCase();

  [GeneratedRegex(@"[^\p{L}]+", RegexOptions.CultureInvariant)]
  private static partial Regex NotLetters();

  [GeneratedRegex(@"\d{2,}", RegexOptions.CultureInvariant)]
  private static partial Regex DigitRuns();
}
