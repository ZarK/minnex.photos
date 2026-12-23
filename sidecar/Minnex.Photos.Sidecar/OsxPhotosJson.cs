using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The <c>&lt;file&gt;.osxphotos.json</c> file that an export of Apple Photos with osxphotos writes next to each
/// photo: what Apple Photos knows about the photo. It is recognised by its <c>schema</c> field, not by its name
/// alone. This reads the fields that the metadata fusion uses as candidates (when it was taken, where, its title,
/// description and the person's own keywords, its rating); the rest is kept for the views by
/// <see cref="ApplePhotosRecords"/>.
/// </summary>
public static class OsxPhotosJson
{
  public const string SidecarType = "osxphotos_json";
  public const string SourceCategory = "osxphotos";
  public const string AdapterName = "osxphotos_parser";

  /// <summary>The start of the <c>schema</c> field of every file this reads (the exporter writes <c>osxphotos-runner/full-sidecar/v1</c>).</summary>
  public const string SchemaPrefix = "osxphotos";

  /// <summary>The source an osxphotos face carries in <c>file_person_names</c>.</summary>
  public const string NameSource = "osxphotos";

  /// <summary>The source of a named face that Apple Photos marks as a pet's: the name is a pet's.</summary>
  public const string PetNameSource = "osxphotos:pet";

  /// <summary>Every (normalized name, source) this parser can produce.</summary>
  public static IReadOnlyList<(string Field, string Source)> Sources { get; } = new[]
  {
    ("timestamp", "osxphotos:date"),
    ("timestamp", "osxphotos:date_changed"),
    ("latitude", "osxphotos:latitude"),
    ("longitude", "osxphotos:longitude"),
    ("title", "osxphotos:title"),
    ("description", "osxphotos:description"),
    ("keywords", "osxphotos:keywords"),
    ("rating", "osxphotos:rating"),
  };

  /// <summary>Whether a parsed file is an osxphotos record: an object with a <c>schema</c> that names osxphotos.</summary>
  public static bool HasSignature(JsonElement root) =>
      root.ValueKind == JsonValueKind.Object
      && root.TryGetProperty("schema", out var schema)
      && schema.ValueKind == JsonValueKind.String
      && schema.GetString() is { } text
      && text.StartsWith(SchemaPrefix, StringComparison.OrdinalIgnoreCase);

  public static SidecarParseResult Parse(string sidecarPath, JsonElement root)
  {
    var fields = new List<RawMetadataFieldWrite>();
    var warnings = new List<RawMetadataWarningWrite>();
    AddDate(fields, warnings, sidecarPath, root);
    AddCoordinates(fields, sidecarPath, root);
    AddText(fields, sidecarPath, root, "title");
    AddText(fields, sidecarPath, root, "description");
    AddKeywords(fields, sidecarPath, root);
    if (Number(root, "rating") is { } rating and > 0 and <= 5)
    {
      fields.Add(Field("rating", rating.ToString(CultureInfo.InvariantCulture), "number", rating.ToString(CultureInfo.InvariantCulture), "osxphotos:rating", sidecarPath, 0.9));
    }

    return new SidecarParseResult(fields, warnings);
  }

  /// <summary>
  /// The date of the photo in Apple Photos. A date the person changed there ranks above the photo's own metadata; otherwise the
  /// photo's original date ranks below it. On the project's real test libraries the two dates of a record differ by whole hours
  /// (the time zone of the exporting computer) and by fractions of a second, and the original date is the one that matches the
  /// photo's own EXIF time. So a change is a difference that no time zone explains (not a multiple of 15 minutes, to the second),
  /// and without one the original date is used. A record without a date (Apple Photos then writes 1970) gives its original date.
  /// </summary>
  private static void AddDate(List<RawMetadataFieldWrite> fields, List<RawMetadataWarningWrite> warnings, string sidecarPath, JsonElement root)
  {
    var original = Date(root, "date_original");
    var raw = Text(root, "date");
    DateTimeOffset? date = null;
    if (raw is not null)
    {
      if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
      {
        warnings.Add(new RawMetadataWarningWrite("invalid_datetime_value", "warning", $"Value '{raw}' from osxphotos:date could not be normalized as a date.", "osxphotos:date", SourceCategory, AdapterName, sidecarPath));
      }
      else if (parsed.Year >= FirstRealYear)
      {
        date = parsed;
      }
    }

    var changed = original is { } first && date is { } second && !SameZoneClock(first, second);
    if (date is null || (original is not null && !changed))
    {
      date = original;
      raw = Text(root, "date_original");
    }

    if (date is not { } value || raw is null)
    {
      return;
    }

    fields.Add(Field(
        "timestamp",
        value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
        "datetime",
        raw,
        changed ? "osxphotos:date_changed" : "osxphotos:date",
        sidecarPath,
        changed ? 0.97 : 0.8));
  }

  /// <summary>Apple Photos writes the start of 1970 for a photo that has no date.</summary>
  private const int FirstRealYear = 1971;

  private static DateTimeOffset? Date(JsonElement root, string name) =>
      Text(root, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) && parsed.Year >= FirstRealYear ? parsed : null;

  /// <summary>The widest difference between two time zones: a difference of a day or more is an edit, not a zone.</summary>
  private const long WidestZoneGapSeconds = 14 * 3600;

  /// <summary>Whether two dates are the same moment apart from a time zone (a whole number of quarter hours, at most 14 hours) and fractions of a second.</summary>
  private static bool SameZoneClock(DateTimeOffset first, DateTimeOffset second)
  {
    // Within a second of a whole number of quarter hours: the exporter writes the two dates with different fractions of a second.
    var gap = (first.UtcTicks - second.UtcTicks) / (double)TimeSpan.TicksPerSecond;
    var zone = Math.Round(gap / (15 * 60)) * (15 * 60);
    return Math.Abs(gap - zone) < 1 && Math.Abs(zone) <= WidestZoneGapSeconds;
  }

  private static void AddCoordinates(List<RawMetadataFieldWrite> fields, string sidecarPath, JsonElement root)
  {
    if (Number(root, "latitude") is not { } latitude || Number(root, "longitude") is not { } longitude
        || latitude is < -90 or > 90 || longitude is < -180 or > 180 || (latitude == 0 && longitude == 0))
    {
      return;
    }

    fields.Add(Field("latitude", latitude.ToString("R", CultureInfo.InvariantCulture), "coordinate", latitude.ToString("R", CultureInfo.InvariantCulture), "osxphotos:latitude", sidecarPath, 0.8));
    fields.Add(Field("longitude", longitude.ToString("R", CultureInfo.InvariantCulture), "coordinate", longitude.ToString("R", CultureInfo.InvariantCulture), "osxphotos:longitude", sidecarPath, 0.8));
  }

  private static void AddText(List<RawMetadataFieldWrite> fields, string sidecarPath, JsonElement root, string name)
  {
    if (Text(root, name) is { } text)
    {
      fields.Add(Field(name, text.Trim(), "string", text, $"osxphotos:{name}", sidecarPath, 0.9));
    }
  }

  /// <summary>Only the keywords the person set. Apple's own labels are another concept (<see cref="ApplePhotosRecords"/>).</summary>
  private static void AddKeywords(List<RawMetadataFieldWrite> fields, string sidecarPath, JsonElement root)
  {
    if (!root.TryGetProperty("keywords", out var keywords) || keywords.ValueKind != JsonValueKind.Array)
    {
      return;
    }

    foreach (var keyword in keywords.EnumerateArray())
    {
      if (keyword.ValueKind == JsonValueKind.String && keyword.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
      {
        fields.Add(Field("keywords", text.Trim(), "string", text, "osxphotos:keywords", sidecarPath, 0.9));
      }
    }
  }

  /// <summary>
  /// The people of the photo as names in files: a named face with its box (the centre and size as fractions of the picture,
  /// top down), and a name without a box (a person Apple Photos lists for the photo whose face has no box). An unnamed face
  /// (<c>_UNKNOWN_</c> or empty) is no name. A zero-size box is no box. A face Apple Photos marks as a pet's (<c>is_pet</c>,
  /// detection type 2) has the source <see cref="PetNameSource"/>.
  /// </summary>
  internal static IReadOnlyList<EmbeddedPersonName> Names(JsonElement root)
  {
    var names = new List<EmbeddedPersonName>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    if (root.TryGetProperty("face_info", out var faces) && faces.ValueKind == JsonValueKind.Array)
    {
      foreach (var face in faces.EnumerateArray())
      {
        if (face.ValueKind != JsonValueKind.Object || Text(face, "name") is not { } name || IsUnknown(name)
            || !face.TryGetProperty("mwg_rs_area", out var area) || area.ValueKind != JsonValueKind.Object
            || Number(area, "x") is not { } x || Number(area, "y") is not { } y
            || Number(area, "w") is not { } w || Number(area, "h") is not { } h || w <= 0 || h <= 0)
        {
          continue;
        }

        var pet = Flag(face, "is_pet") || (Number(face, "detection_type") is { } detection && detection == 2);
        names.Add(new EmbeddedPersonName(name.Trim(), pet ? PetNameSource : NameSource, new FaceBox(x, y, w, h)));
        seen.Add(EmbeddedPersonNames.Key(name));
      }
    }

    if (root.TryGetProperty("persons", out var persons) && persons.ValueKind == JsonValueKind.Array)
    {
      foreach (var person in persons.EnumerateArray())
      {
        if (person.ValueKind == JsonValueKind.String && person.GetString() is { } name && !IsUnknown(name) && seen.Add(EmbeddedPersonNames.Key(name)))
        {
          names.Add(new EmbeddedPersonName(name.Trim(), "osxphotos:person", null));
        }
      }
    }

    return names;
  }

  /// <summary>The names of the osxphotos files of an evidence document, as <see cref="Names"/> reads them from the first one.</summary>
  internal static IReadOnlyList<EmbeddedPersonName> NamesOf(JsonElement evidence)
  {
    if (Output(evidence) is { } record)
    {
      return Names(record);
    }

    return Array.Empty<EmbeddedPersonName>();
  }

  /// <summary>The first osxphotos file's record of an evidence document (<c>sidecars</c>), if there is one that was read.</summary>
  internal static JsonElement? Output(JsonElement evidence)
  {
    if (evidence.ValueKind != JsonValueKind.Object || !evidence.TryGetProperty("sidecars", out var sidecars) || sidecars.ValueKind != JsonValueKind.Array)
    {
      return null;
    }

    foreach (var sidecar in sidecars.EnumerateArray())
    {
      if (sidecar.ValueKind == JsonValueKind.Object && sidecar.TryGetProperty("type", out var type) && type.ValueEquals(SidecarType)
          && sidecar.TryGetProperty("status", out var status) && status.ValueEquals("read")
          && sidecar.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object)
      {
        return output;
      }
    }

    return null;
  }

  internal static bool IsUnknown(string name) => string.IsNullOrWhiteSpace(name) || name.Trim().Equals("_UNKNOWN_", StringComparison.Ordinal);

  /// <summary>
  /// The record as it is kept: without the paths of the exporter's computer (<c>path*</c>, <c>library</c>), and with the
  /// nested photos of a burst reduced to who they are. Everything else stays, so a later feature needs no new import.
  /// </summary>
  internal static JsonObject Kept(JsonElement root)
  {
    var kept = new JsonObject();
    foreach (var property in root.EnumerateObject())
    {
      if (property.Name.StartsWith("path", StringComparison.Ordinal) || property.Name == "library")
      {
        continue;
      }

      if (property.Name == "burst_photos" && property.Value.ValueKind == JsonValueKind.Array)
      {
        var frames = new JsonArray();
        foreach (var frame in property.Value.EnumerateArray())
        {
          if (frame.ValueKind == JsonValueKind.String)
          {
            frames.Add(JsonValue.Create(frame.GetString()));
          }
          else if (frame.ValueKind == JsonValueKind.Object && Text(frame, "uuid") is { } uuid)
          {
            frames.Add(new JsonObject
            {
              ["uuid"] = uuid,
              ["filename"] = Text(frame, "original_filename") ?? Text(frame, "filename"),
              ["burst_selected"] = Flag(frame, "burst_selected"),
              ["burst_default_pick"] = Flag(frame, "burst_default_pick"),
            });
          }
        }

        kept[property.Name] = frames;
        continue;
      }

      kept[property.Name] = JsonNode.Parse(property.Value.GetRawText());
    }

    return kept;
  }

  internal static string? Text(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
      && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

  internal static double? Number(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
      && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

  internal static bool Flag(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

  private static RawMetadataFieldWrite Field(string name, string value, string valueType, string raw, string source, string sidecarPath, double confidence) =>
      new(name, value, valueType, raw, source, SourceCategory, AdapterName, sidecarPath, confidence, "sidecar");
}
