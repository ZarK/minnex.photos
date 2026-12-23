using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Place names read from a file's standard XMP and IPTC location fields and its XMP sidecars when metadata is extracted,
/// stored per revision in <c>file_place_names</c>, and merged with the app's offline names by the place stage.
/// </summary>
internal sealed record FilePlaceNames(
    string Country,
    string? CountryCode,
    string? County,
    string? Town,
    string? Local,
    string? Feature)
{
  public static LibrarySchemaPart SchemaPart { get; } = new("file_place_names", new[]
  {
    """
    -- The place names written in one revision's file or XMP sidecars. A row always holds a non-empty country.
    CREATE TABLE IF NOT EXISTS file_place_names (
        revision_id TEXT PRIMARY KEY,
        country TEXT NOT NULL CHECK (length(country) > 0),
        country_code TEXT CHECK (country_code IS NULL OR length(country_code) = 2),
        county TEXT,
        town TEXT,
        local TEXT,
        feature TEXT
    ) WITHOUT ROWID;
    """,
  }, RevisionTables: new[] { "file_place_names" });

  /// <summary>The place names of an evidence document as text, or null when no country name is present.</summary>
  public static FilePlaceNames? Of(string documentJson)
  {
    if (!documentJson.Contains("Country", StringComparison.Ordinal))
    {
      return null;
    }

    using var document = JsonDocument.Parse(documentJson);
    return Of(document.RootElement);
  }

  /// <summary>
  /// The place names of one evidence document. For each value, the first non-empty key wins in order:
  /// the XMP key of an XMP sidecar, the file's XMP key, then the file's IPTC key.
  /// </summary>
  public static FilePlaceNames? Of(JsonElement evidence)
  {
    JsonElement? mediaPrimary = null;
    if (evidence.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object
        && media.TryGetProperty(MetadataEvidenceBuilder.ExiftoolTool, out var exiftool)
        && EmbeddedPersonNames.FirstObject(exiftool) is { } output)
    {
      mediaPrimary = ExiftoolKeys.Primary(output);
    }

    var sidecars = new List<JsonElement>();
    if (evidence.TryGetProperty("sidecars", out var sidecarList) && sidecarList.ValueKind == JsonValueKind.Array)
    {
      foreach (var sidecar in sidecarList.EnumerateArray())
      {
        if (sidecar.ValueKind == JsonValueKind.Object
            && sidecar.TryGetProperty("type", out var type) && type.ValueEquals("xmp")
            && sidecar.TryGetProperty("output", out var sidecarOutput)
            && EmbeddedPersonNames.FirstObject(sidecarOutput) is { } value)
        {
          sidecars.Add(ExiftoolKeys.Primary(value));
        }
      }
    }

    string? Pick(string xmpKey, string? iptcKey)
    {
      foreach (var sidecar in sidecars)
      {
        if (Text(sidecar, xmpKey) is { } fromSidecar)
        {
          return fromSidecar;
        }
      }

      if (mediaPrimary is { } file)
      {
        if (Text(file, xmpKey) is { } fromXmp)
        {
          return fromXmp;
        }

        if (iptcKey is not null && Text(file, iptcKey) is { } fromIptc)
        {
          return fromIptc;
        }
      }

      return null;
    }

    var country = Pick("XMP-photoshop:Country", "IPTC:Country-PrimaryLocationName");
    if (country is null)
    {
      return null;
    }

    var rawCode = Pick("XMP-iptcCore:CountryCode", null);
    var countryCode = NormalizeCountryCode(rawCode);
    var county = Pick("XMP-photoshop:State", "IPTC:Province-State");
    var town = Pick("XMP-photoshop:City", "IPTC:City");
    var local = Pick("XMP-iptcCore:Location", "IPTC:Sub-location");
    var feature = PickFeature(sidecars, mediaPrimary);
    return new FilePlaceNames(country, countryCode, county, town, local, feature);
  }

  /// <summary>Replaces the stored place names of a revision on the caller's command and transaction.</summary>
  public static void Replace(SqliteCommand command, string revisionId, FilePlaceNames? names)
  {
    FaceRecords.Execute(command, "DELETE FROM file_place_names WHERE revision_id = $revision;", ("$revision", revisionId));
    if (names is null)
    {
      return;
    }

    var (country, countryCode, county, town, local, feature) = names;
    FaceRecords.Execute(
        command,
        """
        INSERT INTO file_place_names (revision_id, country, country_code, county, town, local, feature)
        VALUES ($revision, $country, $code, $county, $town, $local, $feature);
        """,
        ("$revision", revisionId),
        ("$country", country),
        ("$code", countryCode),
        ("$county", county),
        ("$town", town),
        ("$local", local),
        ("$feature", feature));
  }

  private static string? NormalizeCountryCode(string? value)
  {
    if (value is not { Length: 2 })
    {
      return null;
    }

    var upper = value.ToUpperInvariant();
    return char.IsAsciiLetterUpper(upper[0]) && char.IsAsciiLetterUpper(upper[1]) ? upper : null;
  }

  private static string? PickFeature(List<JsonElement> sidecars, JsonElement? mediaPrimary)
  {
    foreach (var sidecar in sidecars)
    {
      if (FeatureText(sidecar) is { } fromSidecar)
      {
        return fromSidecar;
      }
    }

    return mediaPrimary is { } file ? FeatureText(file) : null;
  }

  private static string? FeatureText(JsonElement output)
  {
    if (Text(output, "XMP-iptcExt:LocationCreatedLocationName") is { } flat)
    {
      return flat;
    }

    if (!output.TryGetProperty("XMP-iptcExt:LocationCreated", out var created))
    {
      return null;
    }

    if (created.ValueKind == JsonValueKind.Object)
    {
      return Text(created, "LocationName");
    }

    if (created.ValueKind == JsonValueKind.Array)
    {
      foreach (var item in created.EnumerateArray())
      {
        if (item.ValueKind == JsonValueKind.Object && Text(item, "LocationName") is { } name)
        {
          return name;
        }
      }
    }

    return null;
  }

  private static string? Text(JsonElement output, string key)
  {
    if (!output.TryGetProperty(key, out var value))
    {
      return null;
    }

    if (value.ValueKind == JsonValueKind.String)
    {
      return Trimmed(value.GetString());
    }

    if (value.ValueKind == JsonValueKind.Array)
    {
      foreach (var item in value.EnumerateArray())
      {
        if (item.ValueKind == JsonValueKind.String && Trimmed(item.GetString()) is { } text)
        {
          return text;
        }
      }
    }

    return null;
  }

  private static string? Trimmed(string? value) =>
      value?.Trim() is { Length: > 0 } text ? text : null;
}
