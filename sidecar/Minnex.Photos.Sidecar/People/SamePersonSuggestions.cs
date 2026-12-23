using System.Globalization;
using System.Text;

namespace Minnex.Photos.Sidecar.People;

/// <summary>One person as the same-person suggestions read them: names, who made the record, and how many photos.</summary>
/// <param name="Person">The person's number in the learning state.</param>
/// <param name="Name">The person's name.</param>
/// <param name="OtherNames">The person's other names; a name a merge left behind is one of them.</param>
/// <param name="ByUser">The user made the record (not a name read from the files).</param>
/// <param name="PhotoCount">The photos the person is in that the surfaces can show.</param>
public sealed record SamePersonRecord(int Person, string Name, IReadOnlyList<string> OtherNames, bool ByUser, int PhotoCount);

/// <summary>
/// What the same-person suggestions weigh beside the names: how alike two persons' average faces are, the photos
/// both are faced in, links and earlier answers, and faces the user named one way where a file names them another.
/// </summary>
public sealed class SamePersonEvidence
{
  /// <summary>The cosine of the two persons' average faces; null when either has no reference face.</summary>
  public Func<int, int, float?> FaceLikeness { get; init; } = (_, _) => null;

  /// <summary>The minnex items both persons are faced in, by item number.</summary>
  public Func<int, int, IReadOnlyList<int>> Together { get; init; } = (_, _) => Array.Empty<int>();

  /// <summary>Whether a relationship links the two (a link says they are two people).</summary>
  public Func<int, int, bool> Linked { get; init; } = (_, _) => false;

  /// <summary>Whether the user said the two are not the same person.</summary>
  public Func<int, int, bool> Rejected { get; init; } = (_, _) => false;

  /// <summary>By (named, filed): faces the user named as one person that a face region of the file names as the other.</summary>
  public IReadOnlyDictionary<(int Named, int Filed), IReadOnlyList<int>> SameFaces { get; init; } = new Dictionary<(int, int), IReadOnlyList<int>>();
}

/// <summary>One reason a pair may or may not be one person, in words, with the faces or photos that show it.</summary>
public sealed record SamePersonReason(string Dimension, string Words, IReadOnlyList<int>? Faces = null, IReadOnlyList<int>? Items = null);

/// <summary>
/// Two records that may be one person. <see cref="Keep"/> is the record that stays when they are merged (the one the
/// user made, else the one with more photos); <see cref="KeepName"/> the name it keeps.
/// </summary>
public sealed record SamePersonPair(int Keep, int Other, string KeepName, double Score, IReadOnlyList<SamePersonReason> Agree, IReadOnlyList<SamePersonReason> Disagree);

/// <summary>How two names relate.</summary>
public enum SameNameKind
{
  None,

  /// <summary>The same name, letter case apart.</summary>
  Same,

  /// <summary>The same letters, apart from hyphens, spaces or accents.</summary>
  Variant,

  /// <summary>Every word of the shorter name is in the longer one, which has more.</summary>
  Fuller,

  /// <summary>As many words, each the same or a letter or two apart.</summary>
  Spelling,

  /// <summary>A fuller form of the other, with a word a letter or two apart.</summary>
  FullerSpelling,

  /// <summary>The same first name, another surname.</summary>
  FirstName,
}

/// <summary>How two names relate, and whether the shorter one is a single word (a first name only).</summary>
public readonly record struct SameNameMatch(SameNameKind Kind, int Letters, bool ShortIsOneWord, bool FirstIsLonger);

/// <summary>
/// The persons who may be in the library twice ("Same person?"): records whose names are variants of one name and
/// whose faces do not say otherwise. Names are compared once they are reduced to plain letters, so a hyphen, a
/// missing space or an accent makes no difference. A pair is never offered when a relationship links the two, when
/// they are in three photos together (or in one of every twenty photos of the one with fewer), or when the user said
/// they are not the same. The faces decide pairs whose names alone say little: one name being only a first name, or
/// two names sharing only the first name.
/// </summary>
public static class SamePersonSuggestions
{
  /// <summary>At or above: the average faces look very alike.</summary>
  public const float VeryAlike = 0.75f;

  /// <summary>At or above: the average faces look alike.</summary>
  public const float Alike = 0.55f;

  /// <summary>Below: the average faces do not look alike (above nearly every pair of two different people).</summary>
  public const float NotAlike = 0.35f;

  /// <summary>What two names that share only the first name need of the faces.</summary>
  public const float FirstNameAlike = 0.6f;

  /// <summary>Photos together that prove two people.</summary>
  public const int TogetherVeto = 3;

  /// <summary>The share of the smaller person's photos together that proves two people.</summary>
  public const double TogetherShareVeto = 0.05;

  /// <summary>The fewest letters a word needs before a letter apart counts as a spelling.</summary>
  public const int SpellingMinimumLetters = 5;

  /// <summary>The fewest letters a word needs before two letters apart count as a spelling.</summary>
  public const int TwoLettersMinimumLetters = 8;

  /// <summary>A block of persons sharing a word (or its first or last letters) larger than this is too common a word to pair by.</summary>
  public const int MostInBlock = 1_500;

  /// <summary>The pairs that may be one person, the strongest first.</summary>
  public static IReadOnlyList<SamePersonPair> Find(IReadOnlyList<SamePersonRecord> persons, SamePersonEvidence evidence)
  {
    var forms = persons.Select(person => person.OtherNames.Prepend(person.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Select(Words).Where(words => words.Length > 0).ToArray()).ToArray();
    var index = new Dictionary<int, int>();
    for (var at = 0; at < persons.Count; at++)
    {
      index[persons[at].Person] = at;
    }

    var candidates = new HashSet<(int, int)>();
    foreach (var block in Blocks(forms))
    {
      for (var i = 0; i < block.Count; i++)
      {
        for (var j = i + 1; j < block.Count; j++)
        {
          candidates.Add(Ordered(block[i], block[j]));
        }
      }
    }

    foreach (var (named, filed) in evidence.SameFaces.Keys)
    {
      if (named != filed && index.TryGetValue(named, out var a) && index.TryGetValue(filed, out var b))
      {
        candidates.Add(Ordered(a, b));
      }
    }

    var pairs = new List<SamePersonPair>();
    foreach (var (a, b) in candidates)
    {
      if (Score(persons[a], persons[b], forms[a], forms[b], evidence) is { } pair)
      {
        pairs.Add(pair);
      }
    }

    return pairs
        .OrderByDescending(pair => pair.Score)
        .ThenByDescending(pair => Math.Max(persons[index[pair.Keep]].PhotoCount, persons[index[pair.Other]].PhotoCount))
        .ThenBy(pair => Math.Min(pair.Keep, pair.Other))
        .ThenBy(pair => Math.Max(pair.Keep, pair.Other))
        .ToList();
  }

  /// <summary>A name as plain words: lower case, accents taken off (ø, æ and å as o, ae and a), hyphens and marks as spaces.</summary>
  public static string[] Words(string name)
  {
    var text = new StringBuilder(name.Length + 4);
    foreach (var letter in name.ToLowerInvariant())
    {
      text.Append(letter switch
      {
        'ø' => "o",
        'æ' => "ae",
        'œ' => "oe",
        'ß' => "ss",
        'đ' => "d",
        'ł' => "l",
        'þ' => "th",
        _ => letter.ToString(),
      });
    }

    var plain = new StringBuilder(text.Length);
    foreach (var letter in text.ToString().Normalize(NormalizationForm.FormKD))
    {
      var category = CharUnicodeInfo.GetUnicodeCategory(letter);
      if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
      {
        continue;
      }

      plain.Append(char.IsLetterOrDigit(letter) ? letter : ' ');
    }

    return plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
  }

  /// <summary>How two names relate, as plain words.</summary>
  public static SameNameMatch Compare(string[] a, string[] b)
  {
    if (a.Length == 0 || b.Length == 0)
    {
      return default;
    }

    if (string.Concat(a) == string.Concat(b))
    {
      return new SameNameMatch(SameNameKind.Variant, 0, false, a.Length > b.Length);
    }

    var firstIsLonger = a.Length > b.Length;
    var (shorter, longer) = firstIsLonger ? (b, a) : (a, b);
    var (matched, letters) = Match(shorter, longer);
    if (matched)
    {
      var fuller = longer.Length > shorter.Length;
      var kind = (fuller, letters > 0) switch
      {
        (true, false) => SameNameKind.Fuller,
        (true, true) => SameNameKind.FullerSpelling,
        (false, true) => SameNameKind.Spelling,
        _ => SameNameKind.Variant,
      };
      return new SameNameMatch(kind, letters, fuller && shorter.Length == 1, firstIsLonger);
    }

    return shorter.Length >= 2 && shorter[0] == longer[0]
        ? new SameNameMatch(SameNameKind.FirstName, 0, false, firstIsLonger)
        : default;
  }

  /// <summary>How many letters must change to turn one word into the other, up to <paramref name="most"/> + 1.</summary>
  public static int LettersApart(string a, string b, int most)
  {
    if (Math.Abs(a.Length - b.Length) > most)
    {
      return most + 1;
    }

    var previous = new int[b.Length + 1];
    var current = new int[b.Length + 1];
    for (var j = 0; j <= b.Length; j++)
    {
      previous[j] = j;
    }

    for (var i = 1; i <= a.Length; i++)
    {
      current[0] = i;
      var best = current[0];
      for (var j = 1; j <= b.Length; j++)
      {
        current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        best = Math.Min(best, current[j]);
      }

      if (best > most)
      {
        return most + 1;
      }

      (previous, current) = (current, previous);
    }

    return Math.Min(previous[b.Length], most + 1);
  }

  /// <summary>The record that stays and the name it keeps when two records are merged.</summary>
  public static (SamePersonRecord Keep, SamePersonRecord Other, string Name) Survivor(SamePersonRecord a, SamePersonRecord b)
  {
    var aFirst = a.ByUser != b.ByUser ? a.ByUser : a.PhotoCount != b.PhotoCount ? a.PhotoCount > b.PhotoCount : a.Person < b.Person;
    var (keep, other) = aFirst ? (a, b) : (b, a);
    var keepWords = Words(keep.Name);
    var otherWords = Words(other.Name);
    var match = Compare(keepWords, otherWords);
    string name;
    if (match.Kind is SameNameKind.Fuller or SameNameKind.FullerSpelling || (match.Kind == SameNameKind.Variant && keepWords.Length != otherWords.Length))
    {
      // The fuller name, or the one with its words apart.
      name = match.FirstIsLonger ? keep.Name : other.Name;
    }
    else if (keep.ByUser != other.ByUser)
    {
      name = keep.ByUser ? keep.Name : other.Name;
    }
    else
    {
      name = other.PhotoCount > keep.PhotoCount ? other.Name : keep.Name;
    }

    return (keep, other, name);
  }

  private static SamePersonPair? Score(SamePersonRecord a, SamePersonRecord b, string[][] aForms, string[][] bForms, SamePersonEvidence evidence)
  {
    if (evidence.Rejected(a.Person, b.Person) || evidence.Linked(a.Person, b.Person))
    {
      return null;
    }

    // The names first: most pairs that share a word are not related names, and nothing else is read for them.
    var name = SameText(a, b) ? new SameNameMatch(SameNameKind.Same, 0, false, false) : Best(aForms, bForms);
    var named = evidence.SameFaces.GetValueOrDefault((a.Person, b.Person)) ?? Array.Empty<int>();
    var filed = evidence.SameFaces.GetValueOrDefault((b.Person, a.Person)) ?? Array.Empty<int>();
    var sameFaces = named.Count + filed.Count;
    if (name.Kind == SameNameKind.None && sameFaces == 0)
    {
      return null;
    }

    var face = evidence.FaceLikeness(a.Person, b.Person);
    var facesAgree = face >= Alike;
    var allowed = name.Kind switch
    {
      // Faces that do not look alike outweigh a name, but not a face the files name as the other.
      _ when face < NotAlike && sameFaces == 0 => false,
      // Two names with no word in common are only offered when the files name the other on a face the user named.
      SameNameKind.None => sameFaces > 0 && (face >= Alike || (face is null && sameFaces >= 2)),
      SameNameKind.FirstName => face >= FirstNameAlike || sameFaces > 0,
      _ when name.ShortIsOneWord => facesAgree || sameFaces > 0,
      _ => true,
    };
    if (!allowed)
    {
      return null;
    }

    // Photos together are merged from both persons' lists only for pairs the names and faces leave open.
    var together = evidence.Together(a.Person, b.Person);
    var fewest = Math.Min(a.PhotoCount, b.PhotoCount);
    if (together.Count >= TogetherVeto || (together.Count > 0 && together.Count >= TogetherShareVeto * fewest))
    {
      return null;
    }

    var agree = new List<SamePersonReason>();
    var disagree = new List<SamePersonReason>();
    var score = name.Kind switch
    {
      SameNameKind.Same => 10.0,
      SameNameKind.Variant => 9.0,
      SameNameKind.Fuller => 7.0,
      SameNameKind.Spelling => 6.0,
      SameNameKind.FullerSpelling => 5.0,
      SameNameKind.FirstName => 3.0,
      _ => 2.0,
    };
    if (NameWords(name) is { } words)
    {
      agree.Add(new SamePersonReason("name", words));
    }
    else
    {
      disagree.Add(new SamePersonReason("name", "Different names"));
    }

    switch (face)
    {
      case null:
        disagree.Add(new SamePersonReason("face", "No faces to compare"));
        break;
      case >= VeryAlike:
        agree.Add(new SamePersonReason("face", "Faces look very alike"));
        score += 4;
        break;
      case >= Alike:
        agree.Add(new SamePersonReason("face", "Faces look alike"));
        score += 3;
        break;
      case >= NotAlike:
        score += 1;
        break;
      default:
        disagree.Add(new SamePersonReason("face", "Faces do not look alike"));
        break;
    }

    foreach (var (faces, user, file) in new[] { (named, a, b), (filed, b, a) })
    {
      if (faces.Count > 0)
      {
        agree.Add(new SamePersonReason("sameFace", $"{Count(faces.Count, "face", "faces")} you named {user.Name} {(faces.Count == 1 ? "is" : "are")} named {file.Name} in the files", Faces: faces));
      }
    }

    if (sameFaces > 0)
    {
      score += 4 + (Math.Min(sameFaces, 10) * 0.2);
    }

    if (together.Count > 0)
    {
      disagree.Add(new SamePersonReason("together", $"In {Count(together.Count, "photo", "photos")} together, perhaps a face named wrongly", Items: together));
      score -= 3;
    }
    else if (fewest > 0)
    {
      agree.Add(new SamePersonReason("together", "Never in the same photo"));
    }

    var (keep, other, keepName) = Survivor(a, b);
    return new SamePersonPair(keep.Person, other.Person, keepName, Math.Round(score, 2), agree, disagree);
  }

  private static string? NameWords(SameNameMatch match) => match.Kind switch
  {
    SameNameKind.Same => "Same name",
    SameNameKind.Variant => "Same name except hyphens, spaces or accents",
    SameNameKind.Fuller => "One name is a fuller form of the other",
    SameNameKind.Spelling => match.Letters == 1 ? "Names one letter apart" : "Names two letters apart",
    SameNameKind.FullerSpelling => match.Letters == 1 ? "One name is a fuller form of the other, one letter apart" : "One name is a fuller form of the other, two letters apart",
    SameNameKind.FirstName => "Same first name, different surname",
    _ => null,
  };

  /// <summary>The closest relation among every name of the two persons; a full-name relation beats a first name only.</summary>
  private static SameNameMatch Best(string[][] aForms, string[][] bForms)
  {
    SameNameMatch best = default;
    foreach (var a in aForms)
    {
      foreach (var b in bForms)
      {
        var match = Compare(a, b);
        if (match.Kind != SameNameKind.None && (best.Kind == SameNameKind.None || Rank(match) < Rank(best)))
        {
          best = match;
        }
      }
    }

    return best;
  }

  /// <summary>Whether two persons have exactly the same name, letter case and spaces around it apart.</summary>
  private static bool SameText(SamePersonRecord a, SamePersonRecord b) =>
      string.Equals(a.Name.Trim(), b.Name.Trim(), StringComparison.OrdinalIgnoreCase);

  private static int Rank(SameNameMatch match) => ((int)match.Kind * 4) + (match.ShortIsOneWord ? 2 : 0) + match.Letters;

  /// <summary>
  /// Every word of <paramref name="shorter"/> found in <paramref name="longer"/>, each word once: the same word first,
  /// else one a letter apart (two for long words). Answers whether all were found and the most letters apart.
  /// </summary>
  private static (bool Matched, int Letters) Match(string[] shorter, string[] longer)
  {
    var used = new bool[longer.Length];
    var open = new List<string>();
    foreach (var word in shorter)
    {
      var at = Array.FindIndex(longer, other => other == word);
      while (at >= 0 && used[at])
      {
        at = Array.FindIndex(longer, at + 1, other => other == word);
      }

      if (at >= 0)
      {
        used[at] = true;
      }
      else
      {
        open.Add(word);
      }
    }

    var letters = 0;
    foreach (var word in open)
    {
      var best = -1;
      var bestLetters = int.MaxValue;
      for (var at = 0; at < longer.Length; at++)
      {
        var other = longer[at];
        var most = Math.Min(word.Length, other.Length) >= TwoLettersMinimumLetters ? 2 : Math.Min(word.Length, other.Length) >= SpellingMinimumLetters ? 1 : 0;
        if (used[at] || most == 0)
        {
          continue;
        }

        var apart = LettersApart(word, other, most);
        if (apart <= most && apart < bestLetters)
        {
          best = at;
          bestLetters = apart;
        }
      }

      if (best < 0)
      {
        return (false, 0);
      }

      used[best] = true;
      letters = Math.Max(letters, bestLetters);
    }

    return (true, letters);
  }

  /// <summary>
  /// Persons that share a word of a name, all its letters run together, or (for longer words) a word's first or last
  /// three letters: only they are compared.
  /// </summary>
  private static IEnumerable<List<int>> Blocks(string[][][] forms)
  {
    var blocks = new Dictionary<string, List<int>>(StringComparer.Ordinal);
    for (var person = 0; person < forms.Length; person++)
    {
      var keys = new HashSet<string>(StringComparer.Ordinal);
      foreach (var words in forms[person])
      {
        keys.Add("c:" + string.Concat(words));
        foreach (var word in words)
        {
          keys.Add("w:" + word);
          if (word.Length >= SpellingMinimumLetters)
          {
            keys.Add("p:" + word[..3]);
            keys.Add("s:" + word[^3..]);
          }
        }
      }

      foreach (var key in keys)
      {
        (blocks.TryGetValue(key, out var list) ? list : blocks[key] = new List<int>()).Add(person);
      }
    }

    return blocks.Where(block => block.Value.Count > 1 && (block.Key[0] == 'c' || block.Value.Count <= MostInBlock)).Select(block => block.Value);
  }

  private static (int, int) Ordered(int a, int b) => a < b ? (a, b) : (b, a);

  private static string Count(int count, string one, string many) => $"{count.ToString("N0", CultureInfo.InvariantCulture)} {(count == 1 ? one : many)}";
}
