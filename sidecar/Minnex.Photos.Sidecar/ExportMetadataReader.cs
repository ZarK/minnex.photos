using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The position an export writes for a minnex item, with where it came from.</summary>
/// <param name="Source"><c>gps</c>, <c>user</c> or <c>route</c> for a position of the photo's own; <c>area</c> for the centre of a rough place.</param>
/// <param name="Altitude">The altitude of the GPS of the files; null for any other source.</param>
internal sealed record ExportPosition(double Latitude, double Longitude, double? Altitude, string Source);

/// <summary>The place names an export writes for a minnex item: every stored place level and any named feature at its position.</summary>
internal sealed record ExportPlaceNames(string Country, string? CountryCode, string? County, string? Town, string? Local, string? Feature);

/// <summary>The merged metadata of one minnex item that an export writes into its files.</summary>
/// <param name="Precision">The precision of the effective capture time; <c>unknown</c> without one.</param>
internal sealed record ExportItemMetadata(
    string MinnexItemId,
    string? Title,
    string? Description,
    IReadOnlyList<string> Keywords,
    string? CapturedAtLocal,
    int? OffsetMinutes,
    string Precision,
    string? Subsecond,
    ExportPosition? Position,
    string? CameraMake,
    string? CameraModel,
    string? LensModel,
    double? Aperture,
    double? ExposureTime,
    int? Iso,
    double? FocalLength,
    bool? FlashFired,
    ExportPlaceNames? Place = null)
{
  /// <summary>The AI keywords of this minnex item (curated concepts, open tags, and Apple labels, without rejected labels).</summary>
  public IReadOnlyList<string> AiKeywords { get; init; } = [];
}

/// <summary>
/// Reads the merged metadata of minnex items as one record each, from the stored rows only: the title and caption the user
/// wrote over those of the files, the keywords of the files and those the user added, the effective capture time, the
/// camera values, and the position of the photo's own or the centre of its rough place. It computes no value.
/// </summary>
internal static class ExportMetadataReader
{
  private const int ChunkSize = 2_000;

  private const string ItemSql = """
      SELECT mi.id, title.value, mi.title, caption.value, mi.description, mi.keywords,
             effective.captured_at_local, effective.captured_at_offset, effective.captured_at_precision, effective.subsecond,
             mi.altitude, mi.camera_make, mi.camera_model, mi.lens_model, mi.aperture, mi.exposure_time, mi.iso, mi.focal_length, mi.flash_fired
      FROM json_each($ids) AS wanted
      INNER JOIN minnex_items AS mi ON mi.id = wanted.value AND mi.state = 'active'
      LEFT JOIN item_text_intent AS title ON title.minnex_item_id = mi.id AND title.field = 'title'
      LEFT JOIN item_text_intent AS caption ON caption.minnex_item_id = mi.id AND caption.field = 'caption'
      LEFT JOIN effective_values AS effective ON effective.minnex_item_id = mi.id;
      """;

  private const string UserKeywordSql = """
      SELECT minnex_item_id, keyword FROM media_keywords
      WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND source = 'user' AND removed_by_user = 0
      ORDER BY minnex_item_id, keyword_key, keyword;
      """;

  private const string PlaceSql = """
      SELECT ip.minnex_item_id, p.level, p.country, p.country_code, p.county, p.town, p."local", ip.feature_name
      FROM json_each($ids) AS wanted
      INNER JOIN item_places AS ip ON ip.minnex_item_id = wanted.value AND ip.own_position = 1
      LEFT JOIN places AS p ON p.id = ip.place_id;
      """;

  /// <summary>The records of the active minnex items among <paramref name="minnexItemIds"/>, by id.</summary>
  public static Dictionary<string, ExportItemMetadata> Read(
      SqliteConnection connection,
      IReadOnlyCollection<string> minnexItemIds,
      IPlaceInferenceSources? sources,
      ImageReadingVocabularies? vocabularies = null)
  {
    var result = new Dictionary<string, ExportItemMetadata>(minnexItemIds.Count, StringComparer.Ordinal);
    foreach (var chunk in minnexItemIds.Distinct(StringComparer.Ordinal).Chunk(ChunkSize))
    {
      var ids = JsonSerializer.Serialize(chunk);
      var rows = ReadItems(connection, ids);
      if (rows.Count == 0)
      {
        continue;
      }

      var added = ReadUserKeywords(connection, ids);
      var placeNames = ReadPlaceNames(connection, ids);
      var found = rows.Keys.ToArray();
      var aiKeywords = vocabularies is null ? null : AiKeywordLabels.Of(connection, vocabularies, found);
      var places = PlaceInputReader.Read(connection, found, sources);
      var areas = RoughPlaces.Of(connection, found);
      foreach (var (id, row) in rows)
      {
        var keywords = Keywords(row.FileKeywords, added.TryGetValue(id, out var user) ? user : []);
        var position = Position(places.TryGetValue(id, out var inputs) ? inputs : null, areas.TryGetValue(id, out var area) ? area : null, row.Altitude);
        var place = position is null || position.Source == "area" ? null : placeNames.GetValueOrDefault(id);
        var ai = aiKeywords is not null && aiKeywords.TryGetValue(id, out var labels) ? labels : [];
        result[id] = row.Item with { Keywords = keywords, Position = position, Place = place, AiKeywords = ai };
      }
    }

    return result;
  }

  private static Dictionary<string, ItemRow> ReadItems(SqliteConnection connection, string ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = ItemSql;
    command.Parameters.AddWithValue("$ids", ids);
    var rows = new Dictionary<string, ItemRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      var item = new ExportItemMetadata(
          id,
          Text(reader, 1, 2),
          Text(reader, 3, 4),
          [],
          NullableString(reader, 6),
          reader.IsDBNull(7) ? null : reader.GetInt32(7),
          NullableString(reader, 8) ?? "unknown",
          NullableString(reader, 9),
          null,
          NullableString(reader, 11),
          NullableString(reader, 12),
          NullableString(reader, 13),
          NullableDouble(reader, 14),
          NullableDouble(reader, 15),
          reader.IsDBNull(16) ? null : reader.GetInt32(16),
          NullableDouble(reader, 17),
          reader.IsDBNull(18) ? null : reader.GetInt64(18) == 1);
      rows[id] = new ItemRow(item, FileKeywords(NullableString(reader, 5)), NullableDouble(reader, 10));
    }

    return rows;
  }

  private static Dictionary<string, List<string>> ReadUserKeywords(SqliteConnection connection, string ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = UserKeywordSql;
    command.Parameters.AddWithValue("$ids", ids);
    var keywords = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!keywords.TryGetValue(id, out var list))
      {
        keywords[id] = list = [];
      }

      list.Add(reader.GetString(1));
    }

    return keywords;
  }

  /// <summary>The text the user wrote when there is a row of it, else the text of the files; an empty text is none.</summary>
  private static string? Text(SqliteDataReader reader, int intent, int merged)
  {
    var value = reader.IsDBNull(intent) ? NullableString(reader, merged) : reader.GetString(intent);
    return string.IsNullOrEmpty(value) ? null : value;
  }

  /// <summary>The text entries of the stored keyword list, in their stored order.</summary>
  private static List<string> FileKeywords(string? json)
  {
    var keywords = new List<string>();
    if (json is null)
    {
      return keywords;
    }

    using var document = JsonDocument.Parse(json);
    if (document.RootElement.ValueKind != JsonValueKind.Array)
    {
      return keywords;
    }

    foreach (var entry in document.RootElement.EnumerateArray())
    {
      if (entry.ValueKind == JsonValueKind.String)
      {
        keywords.Add(entry.GetString()!);
      }
    }

    return keywords;
  }

  /// <summary>The keywords of the files, then those the user added: trimmed, each once by its label key, the first one met.</summary>
  private static IReadOnlyList<string> Keywords(IEnumerable<string> fromFiles, IEnumerable<string> fromUser)
  {
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var keywords = new List<string>();
    foreach (var keyword in fromFiles.Concat(fromUser))
    {
      var trimmed = keyword.Trim();
      if (trimmed.Length > 0 && seen.Add(ImageReadingVocabularies.LabelKey(trimmed)))
      {
        keywords.Add(trimmed);
      }
    }

    return keywords;
  }

  /// <summary>
  /// A position of the photo's own (the user's point, a route position the user set, the GPS of the files), else the
  /// centre of its rough place; an inferred place gives none. The altitude goes only with the GPS of the files.
  /// </summary>
  private static ExportPosition? Position(PlaceItemInputs? inputs, RoughPlaces.Area? area, double? altitude)
  {
    if (inputs?.Location is { OwnPosition: true } own)
    {
      return new ExportPosition(own.Position.Latitude, own.Position.Longitude, own.Source == PlaceSources.Gps ? altitude : null, own.Source);
    }

    return area is null ? null : new ExportPosition(area.Latitude, area.Longitude, null, "area");
  }

  private static Dictionary<string, ExportPlaceNames> ReadPlaceNames(SqliteConnection connection, string ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = PlaceSql;
    command.Parameters.AddWithValue("$ids", ids);
    var places = new Dictionary<string, ExportPlaceNames>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (reader.IsDBNull(1))
      {
        continue;
      }

      var level = reader.GetString(1);
      if (level == PlaceLevels.UnnamedArea)
      {
        continue;
      }

      var country = Trimmed(reader, 2);
      if (country is null || country == PlaceNamer.UnnamedCountry)
      {
        continue;
      }

      var code = Trimmed(reader, 3);
      var countryCode = code is { Length: 2 } && char.IsAsciiLetterUpper(code[0]) && char.IsAsciiLetterUpper(code[1]) ? code : null;
      places[reader.GetString(0)] = new ExportPlaceNames(
          country,
          countryCode,
          Trimmed(reader, 4),
          Trimmed(reader, 5),
          Trimmed(reader, 6),
          Trimmed(reader, 7));
    }

    return places;
  }

  private static string? Trimmed(SqliteDataReader reader, int ordinal) =>
      reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal).Trim() is { Length: > 0 } text ? text : null;

  private static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  private static double? NullableDouble(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

  private sealed record ItemRow(ExportItemMetadata Item, List<string> FileKeywords, double? Altitude);
}
