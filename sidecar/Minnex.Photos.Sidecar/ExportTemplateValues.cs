using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The first album that holds a photo, as template fields read it: raw album name and slash-joined album folder path.</summary>
internal sealed record ExportTemplateAlbum(string Name, string Folder);

/// <summary>
/// Built once per template export before planning when a template uses <c>{counter}</c>: maps each exported ordinal to
/// its 1-based position in the export with a consistent zero-padded width (at least 3 digits, widening automatically for
/// 1,000+ photos) so preview pages, file details, and the export job always render identical numbers.
/// </summary>
internal sealed class ExportTemplateCounters
{
  private readonly IReadOnlyDictionary<int, int> positions;

  public ExportTemplateCounters(IReadOnlyList<int> ordinals)
  {
    Width = WidthFor(ordinals.Count);
    var map = new Dictionary<int, int>(ordinals.Count);
    for (var i = 0; i < ordinals.Count; i++)
    {
      map.TryAdd(ordinals[i], i + 1);
    }

    positions = map;
  }

  public int Width { get; }

  public static int WidthFor(int count) => Math.Max(3, Math.Max(1, count).ToString(CultureInfo.InvariantCulture).Length);

  public static bool NeedsCounters(IReadOnlySet<string> used) => used.Contains("counter");

  public bool TryGet(int ordinal, out int number) => positions.TryGetValue(ordinal, out number);
}

/// <summary>
/// Built once per template export before planning when a template uses <c>{album}</c> or <c>{album_folder}</c>:
/// records each exported ordinal's first matching album (in the given scope order for an <c>albums</c> scope, or in
/// album-list order for a <c>view</c> or <c>photos</c> scope).
/// </summary>
internal sealed class ExportTemplateAlbums
{
  private readonly IReadOnlyDictionary<int, ExportTemplateAlbum> firstOf;

  public ExportTemplateAlbums(IReadOnlyDictionary<int, ExportTemplateAlbum> firstOf)
  {
    this.firstOf = firstOf;
  }

  public static bool NeedsAlbums(IReadOnlySet<string> used) => used.Contains("album") || used.Contains("album_folder");

  public bool TryGet(int ordinal, out ExportTemplateAlbum album) => firstOf.TryGetValue(ordinal, out album!);

  public static async Task<ExportTemplateAlbums> ReadAsync(
      ExportSettings settings,
      LibraryQueries queries,
      string databasePath,
      IReadOnlyList<int> ordinals,
      CancellationToken cancellationToken)
  {
    IReadOnlyList<ExportAlbum> tree;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      tree = ExportAlbums.Tree(connection);
    }

    IReadOnlyList<ExportAlbum> ordered;
    if (settings.Albums is { } scopeAlbums)
    {
      var byId = tree.ToDictionary(album => album.Id, StringComparer.Ordinal);
      ordered = scopeAlbums.Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
    }
    else
    {
      ordered = tree;
    }

    var remaining = new HashSet<int>(ordinals);
    var firstOf = new Dictionary<int, ExportTemplateAlbum>(ordinals.Count);
    foreach (var album in ordered)
    {
      if (remaining.Count == 0)
      {
        break;
      }

      cancellationToken.ThrowIfCancellationRequested();
      var query = JsonSerializer.SerializeToElement(new { scope = new { albumId = album.Id } });
      var members = await queries.ResultOrdinalsAsync(query, ExportScope.SensitiveAndExcludedLifted, cancellationToken).ConfigureAwait(false);
      var folder = album.FolderNames.Count == 0 ? string.Empty : string.Join('/', album.FolderNames);
      ExportTemplateAlbum? entry = null;
      foreach (var ordinal in members)
      {
        if (remaining.Remove(ordinal))
        {
          firstOf[ordinal] = entry ??= new ExportTemplateAlbum(album.Name, folder);
        }
      }
    }

    return new ExportTemplateAlbums(firstOf);
  }
}

/// <summary>
/// Reads the stored values of the template fields used by an export for a batch of ordinals, querying only the tables
/// those fields need and keeping stored characters unchanged.
/// </summary>
internal static class ExportTemplateValues
{
  private static readonly string[] DateFields = { "year", "month", "day", "date", "time" };

  private static readonly string[] ItemFields =
  {
    "year", "month", "day", "date", "time",
    "keyword", "camera_make", "camera_model", "lens",
    "file_name", "file_ext", "folder", "source_folder",
    "title", "format", "kind", "width", "height", "duration",
  };

  private static readonly string[] PlaceFields =
  {
    "place_country", "place_country_code", "place_county", "place_town", "place_local", "place",
    "place_feature", "place_feature_kind",
  };

  /// <summary>All field names used by either template.</summary>
  public static IReadOnlySet<string> Used(ExportTemplate folders, ExportTemplate fileName)
  {
    var used = new HashSet<string>(folders.Used, StringComparer.Ordinal);
    used.UnionWith(fileName.Used);
    return used;
  }

  /// <summary>Reads the used field values for <paramref name="ordinals"/>, one read per required table.</summary>
  public static IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> Read(
      SqliteConnection connection,
      IReadOnlyList<int> ordinals,
      IReadOnlySet<string> used,
      ExportTemplateAlbums? albums,
      ExportTemplateCounters? counters = null)
  {
    var result = new Dictionary<int, Dictionary<string, string>>(ordinals.Count);
    if (ordinals.Count == 0 || used.Count == 0)
    {
      return result.ToDictionary(entry => entry.Key, entry => (IReadOnlyDictionary<string, string>)entry.Value);
    }

    var ordinalsJson = JsonSerializer.Serialize(ordinals);

    if (AnyUsed(used, ItemFields))
    {
      ReadItems(connection, ordinalsJson, used, result);
    }

    if (AnyUsed(used, PlaceFields) && TileParts.Has(connection, "item_places"))
    {
      ReadPlaces(connection, ordinalsJson, used, result);
    }

    if (used.Contains("person") && TileParts.Has(connection, "persons"))
    {
      ReadPersons(connection, ordinalsJson, result);
    }

    if (albums is not null && ExportTemplateAlbums.NeedsAlbums(used))
    {
      var wantAlbum = used.Contains("album");
      var wantFolder = used.Contains("album_folder");
      foreach (var ordinal in ordinals)
      {
        if (!albums.TryGet(ordinal, out var album))
        {
          continue;
        }

        if (wantAlbum)
        {
          Set(result, ordinal, "album", album.Name);
        }

        if (wantFolder)
        {
          Set(result, ordinal, "album_folder", album.Folder);
        }
      }
    }

    if (ExportTemplateCounters.NeedsCounters(used))
    {
      var width = counters?.Width ?? ExportTemplateCounters.WidthFor(ordinals.Count);
      for (var i = 0; i < ordinals.Count; i++)
      {
        var ordinal = ordinals[i];
        var number = counters is not null && counters.TryGet(ordinal, out var found) ? found : i + 1;
        Set(result, ordinal, "counter", number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0'));
      }
    }

    return result.ToDictionary(entry => entry.Key, entry => (IReadOnlyDictionary<string, string>)entry.Value);
  }

  private static void ReadItems(
      SqliteConnection connection,
      string ordinalsJson,
      IReadOnlySet<string> used,
      Dictionary<int, Dictionary<string, string>> result)
  {
    var wantDates = AnyUsed(used, DateFields);
    var wantVisualCopy = used.Contains("file_ext") || used.Contains("format") || used.Contains("kind");
    var wantSourceFolder = used.Contains("source_folder");
    var hasEffective = wantSourceFolder && TileParts.Has(connection, "effective_values");

    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.ordinal, m.captured_at, m.captured_at_precision, m.keywords,
               m.camera_make, m.camera_model, m.lens_model,
               m.file_name, m.folder, m.title, m.width, m.height, m.duration_seconds,
               {(wantVisualCopy ? "vc.relative_path, vc.file_format" : "NULL, NULL")},
               {(wantSourceFolder ? "sf.name" : "NULL")}
        FROM json_each($ordinals) AS wanted
        JOIN minnex_items AS m ON m.ordinal = wanted.value AND m.state = 'active'
        {(wantVisualCopy ? "LEFT JOIN file_copies AS vc ON vc.id = m.canonical_file_copy_id" : string.Empty)}
        {(hasEffective ? "LEFT JOIN effective_values AS ev ON ev.minnex_item_id = m.id" : string.Empty)}
        {(wantSourceFolder ? $"LEFT JOIN file_copies AS fc ON fc.id = {(hasEffective ? "COALESCE(json_extract(ev.provenance, '$.folder.fileCopyId'), m.canonical_file_copy_id)" : "m.canonical_file_copy_id")}" : string.Empty)}
        {(wantSourceFolder ? "LEFT JOIN source_folders AS sf ON sf.id = fc.source_folder_id" : string.Empty)};
        """;
    command.Parameters.AddWithValue("$ordinals", ordinalsJson);

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var ordinal = reader.GetInt32(0);

      if (wantDates)
      {
        ApplyDate(result, ordinal, Text(reader, 1), Text(reader, 2), used);
      }

      if (used.Contains("keyword") && Text(reader, 3) is { } rawKeywords)
      {
        Set(result, ordinal, "keyword", FormatKeywords(rawKeywords));
      }

      if (used.Contains("camera_make"))
      {
        Set(result, ordinal, "camera_make", Text(reader, 4));
      }

      if (used.Contains("camera_model"))
      {
        Set(result, ordinal, "camera_model", Text(reader, 5));
      }

      if (used.Contains("lens"))
      {
        Set(result, ordinal, "lens", Text(reader, 6));
      }

      if (used.Contains("file_name"))
      {
        Set(result, ordinal, "file_name", Text(reader, 7));
      }

      if (used.Contains("folder"))
      {
        Set(result, ordinal, "folder", Text(reader, 8));
      }

      if (used.Contains("title"))
      {
        Set(result, ordinal, "title", Text(reader, 9));
      }

      if (used.Contains("width") && !reader.IsDBNull(10))
      {
        Set(result, ordinal, "width", reader.GetInt64(10).ToString(CultureInfo.InvariantCulture));
      }

      if (used.Contains("height") && !reader.IsDBNull(11))
      {
        Set(result, ordinal, "height", reader.GetInt64(11).ToString(CultureInfo.InvariantCulture));
      }

      if (used.Contains("duration") && !reader.IsDBNull(12))
      {
        var whole = (long)Math.Round(reader.GetDouble(12), MidpointRounding.AwayFromZero);
        Set(result, ordinal, "duration", whole.ToString(CultureInfo.InvariantCulture));
      }

      if (used.Contains("file_ext") && Text(reader, 13) is { } relativePath)
      {
        Set(result, ordinal, "file_ext", ExportPlanner.ExtensionOf(relativePath).TrimStart('.'));
      }

      if ((used.Contains("format") || used.Contains("kind")) && Text(reader, 14) is { Length: > 0 } fileFormat)
      {
        var (family, kind) = CaptureProfiles.FormatOf(fileFormat);
        if (used.Contains("format"))
        {
          Set(result, ordinal, "format", family);
        }

        if (used.Contains("kind"))
        {
          Set(result, ordinal, "kind", kind);
        }
      }

      if (wantSourceFolder)
      {
        Set(result, ordinal, "source_folder", Text(reader, 15));
      }
    }
  }

  private static void ReadPlaces(
      SqliteConnection connection,
      string ordinalsJson,
      IReadOnlySet<string> used,
      Dictionary<int, Dictionary<string, string>> result)
  {
    var hasPlaces = TileParts.Has(connection, "places");
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.ordinal,
               {(hasPlaces ? """p.country, p.country_code, p.county, p.town, p."local", p.name""" : "NULL, NULL, NULL, NULL, NULL, NULL")},
               ip.feature_name, ip.feature_kind
        FROM json_each($ordinals) AS wanted
        JOIN minnex_items AS m ON m.ordinal = wanted.value AND m.state = 'active'
        JOIN item_places AS ip ON ip.minnex_item_id = m.id
        {(hasPlaces ? "LEFT JOIN places AS p ON p.id = ip.place_id" : string.Empty)};
        """;
    command.Parameters.AddWithValue("$ordinals", ordinalsJson);

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var ordinal = reader.GetInt32(0);
      if (used.Contains("place_country"))
      {
        Set(result, ordinal, "place_country", Text(reader, 1));
      }

      if (used.Contains("place_country_code"))
      {
        Set(result, ordinal, "place_country_code", Text(reader, 2));
      }

      if (used.Contains("place_county"))
      {
        Set(result, ordinal, "place_county", Text(reader, 3));
      }

      if (used.Contains("place_town"))
      {
        Set(result, ordinal, "place_town", Text(reader, 4));
      }

      if (used.Contains("place_local"))
      {
        Set(result, ordinal, "place_local", Text(reader, 5));
      }

      if (used.Contains("place"))
      {
        Set(result, ordinal, "place", Text(reader, 6));
      }

      if (used.Contains("place_feature"))
      {
        Set(result, ordinal, "place_feature", Text(reader, 7));
      }

      if (used.Contains("place_feature_kind"))
      {
        Set(result, ordinal, "place_feature_kind", Text(reader, 8));
      }
    }
  }

  private static void ReadPersons(
      SqliteConnection connection,
      string ordinalsJson,
      Dictionary<int, Dictionary<string, string>> result)
  {
    var byOrdinal = new Dictionary<int, Dictionary<string, (string Name, double X)>>();

    if (TileParts.Has(connection, "item_people"))
    {
      var withFaces = TileParts.Has(connection, "faces") && TileParts.Has(connection, "face_people");
      using var command = connection.CreateCommand();
      command.CommandText = $"""
          SELECT m.ordinal, p.id, p.name, {(withFaces ? "own.box_x" : "NULL")}
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value AND m.state = 'active'
          JOIN item_people AS ip ON ip.minnex_item_id = m.id
          JOIN persons AS p ON p.id = ip.person_id
          {(withFaces ? """
          LEFT JOIN (
            SELECT f.minnex_item_id, fp.owner_person_id, f.box_x,
                   ROW_NUMBER() OVER (PARTITION BY f.minnex_item_id, fp.owner_person_id ORDER BY f.box_w * f.box_h DESC) AS pick
            FROM faces AS f
            INNER JOIN face_people AS fp ON fp.face_id = f.id
            WHERE f.state = 'current' AND fp.owner_person_id IS NOT NULL
              AND f.minnex_item_id IN (SELECT m2.id FROM json_each($ordinals) AS w2 JOIN minnex_items AS m2 ON m2.ordinal = w2.value)
          ) AS own ON own.minnex_item_id = ip.minnex_item_id AND own.owner_person_id = p.id AND own.pick = 1
          """ : string.Empty)}
          WHERE p.name IS NOT NULL AND p.name <> ''
            AND COALESCE(p.hidden, 0) = 0 AND p.merged_into_person_id IS NULL AND COALESCE(p.state, 'active') = 'active';
          """;
      command.Parameters.AddWithValue("$ordinals", ordinalsJson);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        AddPerson(byOrdinal, reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? 2.0 : reader.GetDouble(3));
      }
    }

    if (TileParts.Has(connection, "pet_photos"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT m.ordinal, p.id, p.name
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value AND m.state = 'active'
          JOIN pet_photos AS pp ON pp.minnex_item_id = m.id
          JOIN persons AS p ON p.id = pp.pet_id
          WHERE p.name IS NOT NULL AND p.name <> ''
            AND COALESCE(p.hidden, 0) = 0 AND p.merged_into_person_id IS NULL AND COALESCE(p.state, 'active') = 'active';
          """;
      command.Parameters.AddWithValue("$ordinals", ordinalsJson);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        AddPerson(byOrdinal, reader.GetInt32(0), reader.GetString(1), reader.GetString(2), 2.0);
      }
    }

    foreach (var (ordinal, people) in byOrdinal)
    {
      var joined = string.Join(", ", people.Values
          .OrderBy(person => person.X)
          .ThenBy(person => person.Name, StringComparer.Ordinal)
          .Select(person => person.Name));
      Set(result, ordinal, "person", joined);
    }
  }

  private static void AddPerson(
      Dictionary<int, Dictionary<string, (string Name, double X)>> byOrdinal,
      int ordinal,
      string personId,
      string name,
      double x)
  {
    if (!byOrdinal.TryGetValue(ordinal, out var people))
    {
      byOrdinal[ordinal] = people = new Dictionary<string, (string, double)>(StringComparer.Ordinal);
    }

    if (!people.TryGetValue(personId, out var existing) || x < existing.X)
    {
      people[personId] = (name, x);
    }
  }

  private static void ApplyDate(
      Dictionary<int, Dictionary<string, string>> result,
      int ordinal,
      string? capturedAt,
      string? precision,
      IReadOnlySet<string> used)
  {
    if (string.IsNullOrWhiteSpace(capturedAt) || precision is not ("datetime" or "date" or "month" or "season" or "year"))
    {
      return;
    }

    var local = ParseLocalTime(capturedAt);
    if (local is not { } time)
    {
      return;
    }

    if (used.Contains("year"))
    {
      Set(result, ordinal, "year", time.ToString("yyyy", CultureInfo.InvariantCulture));
    }

    if (precision is "datetime" or "date" or "month" && used.Contains("month"))
    {
      Set(result, ordinal, "month", time.ToString("MM", CultureInfo.InvariantCulture));
    }

    if (precision is "datetime" or "date")
    {
      if (used.Contains("day"))
      {
        Set(result, ordinal, "day", time.ToString("dd", CultureInfo.InvariantCulture));
      }

      if (used.Contains("date"))
      {
        Set(result, ordinal, "date", time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
      }
    }

    if (precision == "datetime" && used.Contains("time"))
    {
      Set(result, ordinal, "time", time.ToString("HHmmss", CultureInfo.InvariantCulture));
    }
  }

  private static DateTime? ParseLocalTime(string value) =>
      PlaceInputReader.ParseLocal(value, out _)
      ?? (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
          ? parsed.DateTime
          : null);

  private static string? FormatKeywords(string rawJson)
  {
    try
    {
      using var document = JsonDocument.Parse(rawJson);
      if (document.RootElement.ValueKind != JsonValueKind.Array)
      {
        return null;
      }

      var keywords = new List<string>();
      foreach (var entry in document.RootElement.EnumerateArray())
      {
        if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } word)
        {
          keywords.Add(word);
        }
      }

      return keywords.Count == 0 ? null : string.Join(", ", keywords);
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static bool AnyUsed(IReadOnlySet<string> used, string[] fields)
  {
    foreach (var field in fields)
    {
      if (used.Contains(field))
      {
        return true;
      }
    }

    return false;
  }

  private static void Set(Dictionary<int, Dictionary<string, string>> result, int ordinal, string field, string? value)
  {
    if (string.IsNullOrEmpty(value))
    {
      return;
    }

    if (!result.TryGetValue(ordinal, out var map))
    {
      result[ordinal] = map = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    map[field] = value;
  }

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
