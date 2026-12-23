using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One minnex item whose text holds the query, with its match score.</summary>
public sealed record TextInPhotoMatch(string MinnexItemId, double Score);

/// <summary>
/// Search by the text in the photos (<c>search.textInPhotos</c>) and the count of the "written in
/// the photo" suggestion. A query is trimmed and lower-cased; a query shorter than 2 characters
/// matches nothing. An item matches when its text contains the query, a run of white space in the
/// query matching any run of white space. A match as a whole word scores <see cref="WholeWordScore"/>:
/// the query is bounded by the start or end of the text or by a character that is not a letter or a
/// digit. Any other match is inside a longer word and scores <see cref="InsideWordScore"/>.
/// <para>
/// Every answer comes from the full-text indexes of <see cref="TextInPhotoStore"/>, never from a scan
/// of the texts: the trigram index or the pair index finds the items that contain the query, and the
/// word index finds the whole-word matches of a query made of one word. Only a query with spaces or
/// other characters that are not letters or digits reads texts, and only of the items that contain it
/// and, by the word index, hold its words in order, to test where the query stands.
/// </para>
/// </summary>
public static class TextInPhotoSearch
{
  public const double WholeWordScore = 1;
  public const double InsideWordScore = 0.6;
  public const int MinimumQueryLength = 2;

  /// <summary>The lowest score of the "Best matches" group; whole-word matches are in it.</summary>
  public const double BestMatchesFloor = 0.9;

  /// <summary>The lowest score of the "Good matches" group; matches inside a word are in it.</summary>
  public const double GoodMatchesFloor = 0.5;

  /// <summary>Every item whose text holds the query, whole-word matches first.</summary>
  public static IReadOnlyList<TextInPhotoMatch> Search(SqliteConnection connection, string query, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(query);
    var needle = Needle(query);
    if (needle is null)
    {
      return Array.Empty<TextInPhotoMatch>();
    }

    var whole = new List<TextInPhotoMatch>();
    var inside = new List<TextInPhotoMatch>();
    var source = ContainingSource(needle);
    var oneWord = IsOneWord(needle);
    var words = oneWord ? Phrase(needle) : WordPhrase(needle);
    // The word index answers a one-word query exactly: its words are runs of letters and digits.
    // For any other query it names the items that hold the query's words in order, and only
    // their texts are read, to test where the query stands.
    var holdsWords = words is null ? "1" : $"{source}.rowid IN (SELECT rowid FROM text_in_photos_words WHERE text_in_photos_words MATCH $words)";
    var text = oneWord ? "NULL" : $"CASE WHEN {holdsWords} THEN (SELECT ocr_text FROM text_in_photos AS reading_text WHERE reading_text.id = {source}.rowid) END";
    using var command = connection.CreateCommand();
    // The containment index drives the query; the narrow item index maps its row ids to items.
    command.CommandText = $"""
                        SELECT reading.minnex_item_id, {holdsWords}, {text}
                        FROM {source}
                        CROSS JOIN text_in_photos AS reading INDEXED BY text_in_photos_items ON reading.id = {source}.rowid
                        WHERE {source} MATCH $contains;
                        """;
    if (words is not null)
    {
      command.Parameters.AddWithValue("$words", words);
    }

    command.Parameters.AddWithValue("$contains", ContainingQuery(needle));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      var match = reader.GetInt64(1) == 1 && (oneWord || HasWholeWord(TextInPhotoSearchForm.Of(reader.GetString(2)), needle));
      (match ? whole : inside).Add(new TextInPhotoMatch(reader.GetString(0), match ? WholeWordScore : InsideWordScore));
    }

    whole.AddRange(inside);
    return whole;
  }

  /// <summary>
  /// <see cref="Search"/> with each match as the minnex item's dense ordinal, which the library
  /// query takes as its scope without reading item ids.
  /// </summary>
  public static IReadOnlyList<(int Ordinal, double Score)> SearchOrdinals(SqliteConnection connection, string query, CancellationToken cancellationToken = default) =>
      SearchOrdinals(connection, query, long.MinValue, long.MaxValue, cancellationToken);

  /// <summary>
  /// <see cref="SearchOrdinals(SqliteConnection, string, CancellationToken)"/> among the texts whose
  /// row ids lie from <paramref name="firstRowId"/> to <paramref name="lastRowId"/>: the indexes seek
  /// to the range, so ranges can be searched at once on connections of their own.
  /// </summary>
  public static IReadOnlyList<(int Ordinal, double Score)> SearchOrdinals(SqliteConnection connection, string query, long firstRowId, long lastRowId, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(query);
    var needle = Needle(query);
    if (needle is null)
    {
      return Array.Empty<(int, double)>();
    }

    var whole = new List<(int, double)>();
    var inside = new List<(int, double)>();
    var source = ContainingSource(needle);
    var oneWord = IsOneWord(needle);
    var words = oneWord ? Phrase(needle) : WordPhrase(needle);
    var holdsWords = words is null ? "1" : $"{source}.rowid IN (SELECT rowid FROM text_in_photos_words WHERE text_in_photos_words MATCH $words AND rowid BETWEEN $first AND $last)";
    var text = oneWord ? "NULL" : $"CASE WHEN {holdsWords} THEN (SELECT ocr_text FROM text_in_photos AS reading_text WHERE reading_text.id = {source}.rowid) END";
    using var command = connection.CreateCommand();
    command.CommandText = $"""
                        SELECT item.ordinal, {holdsWords}, {text}
                        FROM {source}
                        CROSS JOIN text_in_photos AS reading INDEXED BY text_in_photos_items ON reading.id = {source}.rowid
                        CROSS JOIN minnex_items AS item ON item.id = reading.minnex_item_id
                        WHERE {source} MATCH $contains AND {source}.rowid BETWEEN $first AND $last;
                        """;
    if (words is not null)
    {
      command.Parameters.AddWithValue("$words", words);
    }

    command.Parameters.AddWithValue("$contains", ContainingQuery(needle));
    command.Parameters.AddWithValue("$first", firstRowId);
    command.Parameters.AddWithValue("$last", lastRowId);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      var match = reader.GetInt64(1) == 1 && (oneWord || HasWholeWord(TextInPhotoSearchForm.Of(reader.GetString(2)), needle));
      (match ? whole : inside).Add((reader.GetInt32(0), match ? WholeWordScore : InsideWordScore));
    }

    whole.AddRange(inside);
    return whole;
  }

  /// <summary>The lowest and highest row id of the texts, or null when there are none.</summary>
  public static (long First, long Last)? RowIdSpan(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT min(id), max(id) FROM text_in_photos;";
    using var reader = command.ExecuteReader();
    return reader.Read() && !reader.IsDBNull(0) ? (reader.GetInt64(0), reader.GetInt64(1)) : null;
  }

  /// <summary>
  /// The number of items whose text holds the query: the count of the "written in the photo"
  /// suggestion before veiled items are left out.
  /// </summary>
  public static long Count(SqliteConnection connection, string query)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(query);
    var needle = Needle(query);
    if (needle is null)
    {
      return 0;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT count(*) FROM {ContainingSource(needle)} WHERE {ContainingSource(needle)} MATCH $contains;";
    command.Parameters.AddWithValue("$contains", ContainingQuery(needle));
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>The search form of a query, or null when it is shorter than <see cref="MinimumQueryLength"/>.</summary>
  internal static string? Needle(string query)
  {
    var trimmed = TextInPhotoSearchForm.Trim(query);
    return trimmed.Length < MinimumQueryLength ? null : TextInPhotoSearchForm.Of(trimmed);
  }

  /// <summary>
  /// True when <paramref name="needle"/> occurs in <paramref name="searchText"/> with no letter or
  /// digit right before or right after it. Both are search forms.
  /// </summary>
  internal static bool HasWholeWord(string searchText, string needle)
  {
    for (var at = searchText.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = searchText.IndexOf(needle, at + 1, StringComparison.Ordinal))
    {
      if (!IsWordCharacterBefore(searchText, at) && !IsWordCharacterAt(searchText, at + needle.Length))
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>True when every character is a letter or digit: the word index holds the query as one word.</summary>
  private static bool IsOneWord(string needle)
  {
    for (var index = 0; index < needle.Length; index += char.IsSurrogatePair(needle, index) ? 2 : 1)
    {
      if (!IsWordCharacterAt(needle, index))
      {
        return false;
      }
    }

    return true;
  }

  private static string ContainingSource(string needle) =>
          needle.Length == 2 ? "text_in_photos_pairs" : "text_in_photos_substrings";

  /// <summary>
  /// The containment query: the pair token of a 2-character query, else the query as one phrase of
  /// the trigram index, which matches exactly the texts that contain it.
  /// </summary>
  private static string ContainingQuery(string needle) =>
          needle.Length == 2 ? Phrase(TextInPhotoSearchForm.PairToken(needle[0], needle[1])) : Phrase(needle);

  /// <summary>The query's words, in order, as one phrase of the word index; null when it has no letter or digit.</summary>
  private static string? WordPhrase(string needle)
  {
    var words = new StringBuilder(needle.Length);
    for (var index = 0; index < needle.Length; index += char.IsSurrogatePair(needle, index) ? 2 : 1)
    {
      var length = char.IsSurrogatePair(needle, index) ? 2 : 1;
      words.Append(IsWordCharacterAt(needle, index) ? needle.AsSpan(index, length) : " ");
    }

    var phrase = words.ToString().Trim();
    return phrase.Length == 0 ? null : Phrase(phrase);
  }

  private static string Phrase(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

  private static bool IsWordCharacterBefore(string text, int index)
  {
    if (index <= 0)
    {
      return false;
    }

    var start = index >= 2 && char.IsSurrogatePair(text[index - 2], text[index - 1]) ? index - 2 : index - 1;
    return IsWordCharacterAt(text, start);
  }

  /// <summary>A letter or a number of any kind, as the <c>\p{L}</c> and <c>\p{N}</c> classes and the word index's categories define them.</summary>
  private static bool IsWordCharacterAt(string text, int index)
  {
    if (index >= text.Length || Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out _) != System.Buffers.OperationStatus.Done)
    {
      return false;
    }

    return Rune.GetUnicodeCategory(rune) switch
    {
      UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
              or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
              or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => true,
      _ => false,
    };
  }
}
