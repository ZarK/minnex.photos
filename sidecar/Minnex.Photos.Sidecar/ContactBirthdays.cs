using System.Globalization;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Birthdays from the user's contacts, offered for people who have none. A person linked to contacts matches those
/// contacts only. Another person matches a contact when one of their names (name or other names) has the same words as
/// the contact's name, in any order, with case and accents left out, and the contact is linked to no one. Only names of
/// two words or more match, and a name that two people share matches neither. Nothing is saved here: the user accepts an
/// offer through the person's life dates, or says no to it.
/// </summary>
internal static class ContactBirthdays
{
  /// <summary>
  /// A person as the offers read them. <paramref name="Born"/> and <paramref name="Died"/> are life values;
  /// <paramref name="Links"/> are the records in other apps the person was linked to.
  /// </summary>
  public sealed record Person(string Id, string Name, IReadOnlyList<string> OtherNames, string? Born, string? Died, IReadOnlyList<ContactRef>? Links = null)
  {
    public IReadOnlyList<ContactRef> Links { get; init; } = Links ?? [];
  }

  /// <summary>
  /// One offer. <paramref name="Birthday"/> is the contact's value ("YYYY-MM-DD" or "--MM-DD"). <paramref name="Born"/>
  /// is the birth value to save; it is null when the contact has no year and the person has no birth year, so the user
  /// gives the year.
  /// </summary>
  public sealed record Suggestion(string PersonId, string Name, string ContactName, string Birthday, string? Born);

  /// <summary>A contact birthday: "YYYY-MM-DD", or "--MM-DD" without a year (29 February is a day then). Null for anything else.</summary>
  public static (int? Year, int Month, int Day)? Parse(string? value)
  {
    if (value is { Length: 10 } && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var full))
    {
      return (full.Year, full.Month, full.Day);
    }

    if (value is { Length: 7 } && value.StartsWith("--", StringComparison.Ordinal)
        && DateOnly.TryParseExact("2000" + value[1..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
    {
      return (null, day.Month, day.Day);
    }

    return null;
  }

  /// <summary>
  /// A vCard birthday as a life date: "YYYY-MM-DD", or "--MM-DD" when the card has no year. Apple writes a card without a
  /// year as 1604 with X-APPLE-OMIT-YEAR; that year is not a birth year. Null for anything else.
  /// </summary>
  public static string? Normalize(string? value, string? omitYear = null)
  {
    var match = System.Text.RegularExpressions.Regex.Match(value?.Trim() ?? string.Empty, @"^(?:(\d{4})-?(\d{2})-?(\d{2})(?:T.*)?|--(\d{2})-?(\d{2}))$");
    if (!match.Success) return null;
    var year = match.Groups[1].Success ? match.Groups[1].Value : null;
    var month = match.Groups[1].Success ? match.Groups[2].Value : match.Groups[4].Value;
    var day = match.Groups[1].Success ? match.Groups[3].Value : match.Groups[5].Value;
    if (year is "1604" || year == omitYear) year = null;
    var text = year is null ? $"--{month}-{day}" : $"{year}-{month}-{day}";
    return Parse(text) is { } parsed && (parsed.Year is null || parsed.Year >= 1000) ? text : null;
  }

  public static string OfferKey(string birthday) => ContactCards.OfferKey("birthday", birthday);

  /// <summary>Whether a person has no birthday yet: no birth value, or a birth year only.</summary>
  public static bool Lacks(Person person) => Born(person.Born) is not { Month: > 0 } && (person.Born is null || Born(person.Born) is not null);

  /// <summary>
  /// The offers: one for each active person without a birthday whose links or names match contacts with one birthday.
  /// A person with a birth year only is offered the day in that year; a contact with another year is not offered.
  /// <paramref name="shared"/> gains the name of each contact with a birthday that is not offered because two people
  /// without a link have its name.
  /// </summary>
  public static List<Suggestion> Suggest(IReadOnlyCollection<Person> people, IEnumerable<ContactsClient.BirthdayContact> contacts, Func<string, string, bool> refused, ICollection<string>? shared = null)
  {
    var linked = people.SelectMany(person => person.Links).ToHashSet();
    var all = contacts.Where(contact => Parse(contact.Birthday) is not null).ToList();
    var contactsByKey = new Dictionary<string, List<ContactsClient.BirthdayContact>>(StringComparer.Ordinal);
    foreach (var contact in all.Where(contact => !linked.Contains(contact.ContactRef)))
    {
      if (Key(contact.Name) is { } key)
      {
        if (!contactsByKey.TryGetValue(key, out var list)) contactsByKey[key] = list = new();
        list.Add(contact);
      }
    }

    var owners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    var keysOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    foreach (var person in people)
    {
      var keys = keysOf[person.Id] = new HashSet<string>(StringComparer.Ordinal);
      foreach (var name in person.OtherNames.Prepend(person.Name))
      {
        if (Key(name) is not { } key) continue;
        keys.Add(key);
        if (!owners.TryGetValue(key, out var set)) owners[key] = set = new(StringComparer.Ordinal);
        set.Add(person.Id);
      }
    }

    var suggestions = new List<Suggestion>();
    foreach (var person in people)
    {
      if (!Lacks(person)) continue;
      var born = Born(person.Born);
      if (person.Links.Count == 0 && shared is not null)
      {
        foreach (var key in keysOf[person.Id].Where(key => owners[key].Count > 1 && contactsByKey.ContainsKey(key)))
        {
          var name = contactsByKey[key][0].Name;
          if (!shared.Contains(name)) shared.Add(name);
        }
      }

      var matched = person.Links.Count > 0
          ? all.Where(contact => person.Links.Contains(contact.ContactRef)).ToList()
          : keysOf[person.Id]
              .Where(key => owners[key].Count == 1 && contactsByKey.ContainsKey(key))
              .SelectMany(key => contactsByKey[key])
              .ToList();
      if (matched.Count == 0 || One(matched.Select(contact => contact.Birthday)) is not { } birthday) continue;
      var (year, month, day) = Parse(birthday)!.Value;
      string? value;
      if (born is { } birthYear)
      {
        if (year is { } contactYear && contactYear != birthYear.Year) continue;
        if (!DateOnly.TryParseExact($"{birthYear.Year:0000}-{month:00}-{day:00}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;
        value = $"{birthYear.Year:0000}-{month:00}-{day:00}";
      }
      else
      {
        value = year is null ? null : birthday;
      }

      if (value is not null && Born(person.Died) is { } died && Born(value) is { } suggested && suggested.Year > died.Year) continue;
      if (refused(person.Id, birthday)) continue;
      var contactName = matched.First(contact => contact.Birthday == birthday).Name;
      suggestions.Add(new Suggestion(person.Id, person.Name, contactName, birthday, value));
    }

    return suggestions.OrderBy(suggestion => suggestion.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(suggestion => suggestion.PersonId, StringComparer.Ordinal).ToList();
  }

  /// <summary>
  /// The one birthday some contacts give: a date with a year wins over the same day without one. Null when they give
  /// two different days or years.
  /// </summary>
  private static string? One(IEnumerable<string> birthdays)
  {
    var distinct = birthdays.Distinct(StringComparer.Ordinal).ToList();
    var full = distinct.Where(value => !value.StartsWith("--", StringComparison.Ordinal)).ToList();
    if (full.Count > 1) return null;
    if (full.Count == 1) return distinct.All(value => value == full[0] || value == "--" + full[0][5..]) ? full[0] : null;
    return distinct.Count == 1 ? distinct[0] : null;
  }

  private static Minnex.Photos.Sidecar.People.LifeDate? Born(string? value) => Minnex.Photos.Sidecar.People.LifeDate.Parse(value);

  /// <summary>The words of a name, folded and sorted, so that "Smith, Ann" and "ann smith" are one key; null under two words.</summary>
  internal static string? Key(string? name)
  {
    var words = WordsOf(name);
    if (words.Length < 2) return null;
    Array.Sort(words, StringComparer.Ordinal);
    return string.Join(' ', words);
  }

  /// <summary>The folded words of a name, of any number.</summary>
  internal static HashSet<string> Words(string? name) => WordsOf(name).ToHashSet(StringComparer.Ordinal);

  private static string[] WordsOf(string? name)
  {
    if (string.IsNullOrWhiteSpace(name)) return [];
    var folded = new StringBuilder();
    foreach (var character in name.Normalize(NormalizationForm.FormD))
    {
      var category = CharUnicodeInfo.GetUnicodeCategory(character);
      if (category == UnicodeCategory.NonSpacingMark) continue;
      folded.Append(char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : ' ');
    }

    return folded.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
  }
}
