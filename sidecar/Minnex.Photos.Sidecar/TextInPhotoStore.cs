using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What the text reader found in one minnex item: the non-empty lines joined by line breaks, or
/// none; the text angle; the error of a reading that could not be made (<c>too large</c> or a
/// message); and its provenance: the engine with its version and language, the stage version, the
/// revision it read (the one the minnex item showed), the stored tier of that revision and the
/// tier's content version.
/// </summary>
public sealed record TextInPhotoReading(
    string MinnexItemId,
    string? Text,
    double? Angle,
    string? Error,
    string Engine,
    string EngineVersion,
    string Languages,
    int StageVersion,
    string SourceRevisionId,
    string SourceTier,
    string? SourceTierSha256,
    string ReadAt);

/// <summary>
/// Stores text readings and keeps the three full-text indexes of text search in step with them.
/// Every index holds the search form of a text (<see cref="TextInPhotoSearchForm"/>) under the
/// reading's row id:
/// <list type="bullet">
/// <item><c>text_in_photos_substrings</c>, a trigram index: which texts contain a string of 3 or more characters;</item>
/// <item><c>text_in_photos_words</c>, a word index whose words are runs of letters and digits: which texts hold a whole word or phrase;</item>
/// <item><c>text_in_photos_pairs</c>, one token per distinct pair of adjacent characters: which texts contain a 2-character string, which a trigram index cannot answer.</item>
/// </list>
/// A reading without text has a row and no index entries, so "no text" is a state apart from "not read".
/// </summary>
public static class TextInPhotoStore
{
  public const string TooLargeError = "too large";

  /// <summary>The reading table, its indexes and the trigger that removes a reading's index entries with it.</summary>
  public static LibrarySchemaPart SchemaPart { get; } = new("text_in_photos", new[]
  {
    """
    -- A minnex item's reading goes with the minnex item, also when a merge retires it.
    CREATE TABLE IF NOT EXISTS text_in_photos (
            id INTEGER PRIMARY KEY,
            minnex_item_id TEXT NOT NULL UNIQUE REFERENCES minnex_items(id) ON DELETE CASCADE,
            ocr_text TEXT CHECK (ocr_text IS NULL OR length(ocr_text) > 0),
            ocr_angle REAL,
            ocr_error TEXT,
            engine TEXT NOT NULL,
            engine_version TEXT NOT NULL,
            languages TEXT NOT NULL,
            stage_version INTEGER NOT NULL CHECK (stage_version >= 1),
            source_revision_id TEXT NOT NULL,             -- The revision whose tier was read; not a reference
            source_tier TEXT NOT NULL,
            source_tier_sha256 TEXT CHECK (source_tier_sha256 IS NULL OR length(source_tier_sha256) = 64),
            read_at TEXT NOT NULL
    );
    """,
    // Maps the row ids the indexes return to items without reading the texts.
    "CREATE INDEX IF NOT EXISTS text_in_photos_items ON text_in_photos(id, minnex_item_id);",
    "CREATE VIRTUAL TABLE IF NOT EXISTS text_in_photos_substrings USING fts5(search_text, content='', contentless_delete=1, tokenize='trigram case_sensitive 1');",
    "CREATE VIRTUAL TABLE IF NOT EXISTS text_in_photos_words USING fts5(search_text, content='', contentless_delete=1, tokenize=\"unicode61 remove_diacritics 0 categories 'L* N*'\");",
    "CREATE VIRTUAL TABLE IF NOT EXISTS text_in_photos_pairs USING fts5(pairs, content='', contentless_delete=1, detail='none', tokenize='unicode61');",
    """
    CREATE TRIGGER IF NOT EXISTS text_in_photos_removed AFTER DELETE ON text_in_photos
    BEGIN
            DELETE FROM text_in_photos_substrings WHERE rowid = old.id;
            DELETE FROM text_in_photos_words WHERE rowid = old.id;
            DELETE FROM text_in_photos_pairs WHERE rowid = old.id;
    END;
    """,
  });

  /// <summary>
  /// Replaces the reading of an item and its index entries. It runs inside the engine write
  /// transaction with the given command, is idempotent and does no slow work.
  /// </summary>
  public static void Upsert(SqliteCommand command, TextInPhotoReading reading)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(reading);
    ArgumentException.ThrowIfNullOrWhiteSpace(reading.MinnexItemId);
    ArgumentException.ThrowIfNullOrWhiteSpace(reading.SourceRevisionId);
    var text = string.IsNullOrEmpty(reading.Text) ? null : reading.Text;
    var angle = reading.Angle is { } value && double.IsFinite(value) ? value : (double?)null;

    // A minnex item merged into another while its text was read keeps no reading; the item it joined
    // reads the picture it shows.
    command.Parameters.Clear();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM minnex_items WHERE id = $minnexItemId);";
    command.Parameters.AddWithValue("$minnexItemId", reading.MinnexItemId);
    if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
    {
      command.Parameters.Clear();
      return;
    }

    command.Parameters.Clear();
    command.CommandText = """
                        INSERT INTO text_in_photos (
                                minnex_item_id, ocr_text, ocr_angle, ocr_error, engine, engine_version, languages,
                                stage_version, source_revision_id, source_tier, source_tier_sha256, read_at)
                        VALUES ($minnexItemId, $text, $angle, $error, $engine, $engineVersion, $languages,
                                $stageVersion, $sourceRevisionId, $sourceTier, $sourceTierSha256, $readAt)
                        ON CONFLICT (minnex_item_id) DO UPDATE SET
                                ocr_text = excluded.ocr_text,
                                ocr_angle = excluded.ocr_angle,
                                ocr_error = excluded.ocr_error,
                                engine = excluded.engine,
                                engine_version = excluded.engine_version,
                                languages = excluded.languages,
                                stage_version = excluded.stage_version,
                                source_revision_id = excluded.source_revision_id,
                                source_tier = excluded.source_tier,
                                source_tier_sha256 = excluded.source_tier_sha256,
                                read_at = excluded.read_at
                        RETURNING id;
                        """;
    command.Parameters.AddWithValue("$minnexItemId", reading.MinnexItemId);
    command.Parameters.AddWithValue("$text", (object?)text ?? DBNull.Value);
    command.Parameters.AddWithValue("$angle", (object?)angle ?? DBNull.Value);
    command.Parameters.AddWithValue("$error", (object?)reading.Error ?? DBNull.Value);
    command.Parameters.AddWithValue("$engine", reading.Engine);
    command.Parameters.AddWithValue("$engineVersion", reading.EngineVersion);
    command.Parameters.AddWithValue("$languages", reading.Languages);
    command.Parameters.AddWithValue("$stageVersion", reading.StageVersion);
    command.Parameters.AddWithValue("$sourceRevisionId", reading.SourceRevisionId);
    command.Parameters.AddWithValue("$sourceTier", reading.SourceTier);
    command.Parameters.AddWithValue("$sourceTierSha256", (object?)reading.SourceTierSha256 ?? DBNull.Value);
    command.Parameters.AddWithValue("$readAt", reading.ReadAt);
    var rowId = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);

    command.Parameters.Clear();
    command.CommandText = """
                        DELETE FROM text_in_photos_substrings WHERE rowid = $rowId;
                        DELETE FROM text_in_photos_words WHERE rowid = $rowId;
                        DELETE FROM text_in_photos_pairs WHERE rowid = $rowId;
                        """;
    command.Parameters.AddWithValue("$rowId", rowId);
    command.ExecuteNonQuery();
    if (text is null)
    {
      command.Parameters.Clear();
      return;
    }

    var searchText = TextInPhotoSearchForm.Of(text);
    command.Parameters.Clear();
    command.CommandText = """
                        INSERT INTO text_in_photos_substrings (rowid, search_text) VALUES ($rowId, $searchText);
                        INSERT INTO text_in_photos_words (rowid, search_text) VALUES ($rowId, $searchText);
                        INSERT INTO text_in_photos_pairs (rowid, pairs) VALUES ($rowId, $pairs);
                        """;
    command.Parameters.AddWithValue("$rowId", rowId);
    command.Parameters.AddWithValue("$searchText", searchText);
    command.Parameters.AddWithValue("$pairs", TextInPhotoSearchForm.PairTokens(searchText));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The reading of a minnex item, or null when the minnex item has not been read.</summary>
  public static TextInPhotoReading? Find(SqliteConnection connection, string minnexItemId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(minnexItemId);
    using var command = connection.CreateCommand();
    command.CommandText = """
                        SELECT ocr_text, ocr_angle, ocr_error, engine, engine_version, languages, stage_version,
                                source_revision_id, source_tier, source_tier_sha256, read_at
                        FROM text_in_photos
                        WHERE minnex_item_id = $minnexItemId;
                        """;
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    return new TextInPhotoReading(
            minnexItemId,
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetDouble(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt32(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.GetString(10));
  }
}

/// <summary>
/// The form in which texts and queries are compared: lower-cased (letter case is ignored,
/// diacritics are kept: "å" and "a" differ) and with every run of white space turned into one space,
/// so a space in a query matches a line break or several spaces in the text.
/// </summary>
public static class TextInPhotoSearchForm
{
  public static string Of(string text)
  {
    ArgumentNullException.ThrowIfNull(text);
    var trimmed = Trim(text);
    var builder = new StringBuilder(trimmed.Length);
    var inSpace = false;
    foreach (var character in trimmed)
    {
      if (IsSpace(character))
      {
        if (!inSpace)
        {
          builder.Append(' ');
        }

        inSpace = true;
        continue;
      }

      builder.Append(character);
      inSpace = false;
    }

    // The whole string, so letters outside the Basic Multilingual Plane are lower-cased too.
    return builder.ToString().ToLowerInvariant();
  }

  /// <summary>White space as search sees it: Unicode white space and the byte order mark.</summary>
  public static bool IsSpace(char character) => char.IsWhiteSpace(character) || character == '﻿';

  public static string Trim(string text)
  {
    var start = 0;
    var end = text.Length;
    while (start < end && IsSpace(text[start]))
    {
      start++;
    }

    while (end > start && IsSpace(text[end - 1]))
    {
      end--;
    }

    return text[start..end];
  }

  /// <summary>
  /// The distinct pairs of adjacent characters of a search form, each as one index token: the two
  /// UTF-16 code units in hexadecimal around an "x", for example "6fx67" for "og".
  /// </summary>
  public static string PairTokens(string searchText)
  {
    ArgumentNullException.ThrowIfNull(searchText);
    var seen = new HashSet<int>();
    var builder = new StringBuilder(searchText.Length * 6);
    for (var index = 0; index + 1 < searchText.Length; index++)
    {
      if (!seen.Add((searchText[index] << 16) | searchText[index + 1]))
      {
        continue;
      }

      if (builder.Length > 0)
      {
        builder.Append(' ');
      }

      AppendPairToken(builder, searchText[index], searchText[index + 1]);
    }

    return builder.ToString();
  }

  public static string PairToken(char first, char second)
  {
    var builder = new StringBuilder(10);
    AppendPairToken(builder, first, second);
    return builder.ToString();
  }

  private static void AppendPairToken(StringBuilder builder, char first, char second) =>
          builder.Append(((int)first).ToString("x", CultureInfo.InvariantCulture))
                  .Append('x')
                  .Append(((int)second).ToString("x", CultureInfo.InvariantCulture));
}
