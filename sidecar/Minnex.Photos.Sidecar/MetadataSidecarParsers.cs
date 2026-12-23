using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Xml;

namespace Minnex.Photos.Sidecar;

public sealed record SidecarParseResult(
        IReadOnlyList<RawMetadataFieldWrite> Fields,
        IReadOnlyList<RawMetadataWarningWrite> Warnings,
        string? FatalError = null)
{
  public static SidecarParseResult Failure(string fatalError) =>
          new(Array.Empty<RawMetadataFieldWrite>(), Array.Empty<RawMetadataWarningWrite>(), fatalError);
}

/// <summary>
/// Native parser for Google Takeout companion JSON. Callers verify the Takeout
/// schema signature before parsing; unrelated JSON files are never routed here.
/// </summary>
public static class TakeoutJsonParser
{
  public const string AdapterName = "takeout_parser";
  public const string SourceCategory = "takeout";

  /// <summary>Every (normalized name, source) this parser can produce.</summary>
  public static IReadOnlyList<(string Field, string Source)> Sources { get; } = new[]
  {
        ("timestamp", "takeout:photoTakenTime.timestamp"),
        ("upload_timestamp", "takeout:creationTime.timestamp"),
        ("latitude", "takeout:geoDataExif.latitude"),
        ("longitude", "takeout:geoDataExif.longitude"),
        ("latitude", "takeout:geoData.latitude"),
        ("longitude", "takeout:geoData.longitude"),
        ("description", "takeout:description"),
        ("title", "takeout:title"),
        ("takeout_url", "takeout:url"),
        ("people_tags", "takeout:people.name"),
    };

  public static SidecarParseResult Parse(string sidecarPath, JsonElement root)
  {
    var fields = new List<RawMetadataFieldWrite>();
    var warnings = new List<RawMetadataWarningWrite>();
    AddUnixTimestamp(fields, warnings, sidecarPath, root, "photoTakenTime", "timestamp", 0.85);
    AddUnixTimestamp(fields, warnings, sidecarPath, root, "creationTime", "upload_timestamp", 0.5);
    AddCoordinates(fields, sidecarPath, root, "geoDataExif", 0.8);
    AddCoordinates(fields, sidecarPath, root, "geoData", 0.85);
    AddString(fields, sidecarPath, root, "description", "description", 0.8);
    AddString(fields, sidecarPath, root, "title", "title", 0.8);
    AddString(fields, sidecarPath, root, "url", "takeout_url", 0.8);
    AddPeopleTags(fields, sidecarPath, root);
    return new SidecarParseResult(fields, warnings);
  }

  private static void AddUnixTimestamp(
          List<RawMetadataFieldWrite> fields,
          List<RawMetadataWarningWrite> warnings,
          string sidecarPath,
          JsonElement root,
          string propertyName,
          string normalizedName,
          double confidence)
  {
    if (!root.TryGetProperty(propertyName, out var container)
            || container.ValueKind != JsonValueKind.Object
            || !container.TryGetProperty("timestamp", out var timestamp))
    {
      return;
    }

    var rawValue = timestamp.ValueKind switch
    {
      JsonValueKind.String => timestamp.GetString(),
      JsonValueKind.Number => timestamp.GetRawText(),
      _ => null,
    };
    if (string.IsNullOrWhiteSpace(rawValue))
    {
      return;
    }

    var source = $"takeout:{propertyName}.timestamp";
    string? normalizedValue = null;
    if (long.TryParse(rawValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds)
            && unixSeconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds()
            && unixSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
    {
      normalizedValue = DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
              .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }
    else
    {
      warnings.Add(new RawMetadataWarningWrite(
              "invalid_datetime_value",
              "warning",
              $"Value '{rawValue}' from {source} could not be normalized as a Unix timestamp.",
              source,
              SourceCategory,
              AdapterName,
              sidecarPath));
    }

    fields.Add(new RawMetadataFieldWrite(
            normalizedName,
            normalizedValue,
            "datetime",
            rawValue,
            source,
            SourceCategory,
            AdapterName,
            sidecarPath,
            normalizedValue is null ? 0.0 : confidence,
            "sidecar"));
  }

  private static void AddCoordinates(
          List<RawMetadataFieldWrite> fields,
          string sidecarPath,
          JsonElement root,
          string propertyName,
          double confidence)
  {
    if (!root.TryGetProperty(propertyName, out var geo) || geo.ValueKind != JsonValueKind.Object)
    {
      return;
    }

    if (!TryReadDouble(geo, "latitude", out var latitude, out var rawLatitude)
            || !TryReadDouble(geo, "longitude", out var longitude, out var rawLongitude))
    {
      return;
    }

    // Takeout emits all-zero geo blocks when no location is known.
    if (latitude == 0.0 && longitude == 0.0)
    {
      return;
    }

    fields.Add(CoordinateField(sidecarPath, "latitude", latitude, rawLatitude, $"takeout:{propertyName}.latitude", confidence));
    fields.Add(CoordinateField(sidecarPath, "longitude", longitude, rawLongitude, $"takeout:{propertyName}.longitude", confidence));
  }

  private static RawMetadataFieldWrite CoordinateField(string sidecarPath, string normalizedName, double value, string rawValue, string source, double confidence) =>
          new(
                  normalizedName,
                  value.ToString("R", CultureInfo.InvariantCulture),
                  "coordinate",
                  rawValue,
                  source,
                  SourceCategory,
                  AdapterName,
                  sidecarPath,
                  confidence,
                  "sidecar");

  private static void AddString(
          List<RawMetadataFieldWrite> fields,
          string sidecarPath,
          JsonElement root,
          string propertyName,
          string normalizedName,
          double confidence)
  {
    if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { } text
            || string.IsNullOrWhiteSpace(text))
    {
      return;
    }

    fields.Add(new RawMetadataFieldWrite(
            normalizedName,
            text.Trim(),
            "string",
            text,
            $"takeout:{propertyName}",
            SourceCategory,
            AdapterName,
            sidecarPath,
            confidence,
            "sidecar"));
  }

  private static void AddPeopleTags(List<RawMetadataFieldWrite> fields, string sidecarPath, JsonElement root)
  {
    if (!root.TryGetProperty("people", out var people) || people.ValueKind != JsonValueKind.Array)
    {
      return;
    }

    foreach (var person in people.EnumerateArray())
    {
      if (person.ValueKind != JsonValueKind.Object
              || !person.TryGetProperty("name", out var name)
              || name.ValueKind != JsonValueKind.String
              || name.GetString() is not { } personName
              || string.IsNullOrWhiteSpace(personName))
      {
        continue;
      }

      fields.Add(new RawMetadataFieldWrite(
              "people_tags",
              personName.Trim(),
              "string",
              personName,
              "takeout:people.name",
              SourceCategory,
              AdapterName,
              sidecarPath,
              0.8,
              "sidecar"));
    }
  }

  private static bool TryReadDouble(JsonElement container, string propertyName, out double value, out string rawValue)
  {
    value = 0;
    rawValue = string.Empty;
    if (!container.TryGetProperty(propertyName, out var element))
    {
      return false;
    }

    if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value))
    {
      rawValue = element.GetRawText();
      return true;
    }

    if (element.ValueKind == JsonValueKind.String
            && double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
    {
      rawValue = element.GetString()!;
      return true;
    }

    return false;
  }
}

public sealed record ApplePlistEntries(IReadOnlyList<KeyValuePair<string, string>> Entries, string? FatalError = null);

/// <summary>
/// Native parser for Apple Photos plist and AAE adjustment sidecars. XML
/// plists parse through the platform XML reader; binary plists are detected
/// and reported as a warning without failing the item. Reading and mapping are
/// separate steps: evidence stores the key and value pairs, and the mapping reads
/// them. A source is the category and the key in lower case
/// (<c>apple_plist:capturedate</c>), whatever case the file uses.
/// </summary>
public static class ApplePlistParser
{
  public const string AdapterName = "plist_parser";

  private sealed record PlistKey(string Key, string NormalizedName, string ValueType);

  private static readonly PlistKey[] MappedKeys =
  {
        new("capturedate", "timestamp", "datetime"),
        new("creationdate", "timestamp", "datetime"),
        new("datecreated", "timestamp", "datetime"),
        new("adjustmenttimestamp", "edit_timestamp", "datetime"),
        new("latitude", "latitude", "coordinate"),
        new("longitude", "longitude", "coordinate"),
        new("orientation", "orientation", "number"),
        new("adjustmenteditorbundleid", "edit_editor", "string"),
    };

  private static readonly Dictionary<string, PlistKey> MappedKeysByName = MappedKeys.ToDictionary(key => key.Key, StringComparer.Ordinal);

  /// <summary>Every (normalized name, source) this parser can produce for one sidecar type.</summary>
  public static IEnumerable<(string Field, string Source)> Sources(string sidecarType)
  {
    var sourceCategory = SourceCategory(sidecarType);
    return MappedKeys.Select(key => (key.NormalizedName, $"{sourceCategory}:{key.Key}"));
  }

  public static string SourceCategory(string sidecarType) =>
          sidecarType == MetadataSidecarDetector.AppleAaeSidecarType ? "apple_aae" : "apple_plist";

  public static bool IsBinaryPlist(ReadOnlySpan<byte> content) =>
          content.Length >= 6
          && content[0] == (byte)'b'
          && content[1] == (byte)'p'
          && content[2] == (byte)'l'
          && content[3] == (byte)'i'
          && content[4] == (byte)'s'
          && content[5] == (byte)'t';

  public static SidecarParseResult Parse(string sidecarPath, string sidecarType, string xmlContent)
  {
    var read = ReadEntries(sidecarPath, xmlContent);
    return read.FatalError is null ? Map(sidecarPath, sidecarType, read.Entries) : SidecarParseResult.Failure(read.FatalError);
  }

  /// <summary>
  /// Reads the key and value pairs of an XML plist in document order; nested dictionaries are
  /// flattened. <paramref name="sidecarLabel"/> names the sidecar in failure messages.
  /// </summary>
  public static ApplePlistEntries ReadEntries(string sidecarLabel, string xmlContent)
  {
    XmlDocument document = new() { XmlResolver = null };
    try
    {
      using var reader = XmlReader.Create(new StringReader(xmlContent), new XmlReaderSettings
      {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
      });
      document.Load(reader);
    }
    catch (XmlException ex)
    {
      return new ApplePlistEntries(Array.Empty<KeyValuePair<string, string>>(), $"Apple plist sidecar '{sidecarLabel}' is not valid XML: {ex.Message}");
    }

    var topLevel = document.SelectSingleNode("/plist/dict");
    if (topLevel is null)
    {
      return new ApplePlistEntries(Array.Empty<KeyValuePair<string, string>>(), $"Apple plist sidecar '{sidecarLabel}' has no plist dictionary payload.");
    }

    return new ApplePlistEntries(ReadDictionary(topLevel).Select(entry => KeyValuePair.Create(entry.Key, entry.Value)).ToArray());
  }

  /// <summary>Maps key and value pairs to fields; <paramref name="sidecarLabel"/> is their source file.</summary>
  public static SidecarParseResult Map(string sidecarLabel, string sidecarType, IReadOnlyList<KeyValuePair<string, string>> entries)
  {
    var sourceCategory = SourceCategory(sidecarType);
    var fields = new List<RawMetadataFieldWrite>();
    foreach (var (key, value) in entries)
    {
      var lowerKey = key.ToLowerInvariant();
      if (string.IsNullOrWhiteSpace(value) || !MappedKeysByName.TryGetValue(lowerKey, out var mapped))
      {
        continue;
      }

      var source = $"{sourceCategory}:{lowerKey}";
      fields.Add(mapped.ValueType switch
      {
        "datetime" => DatetimeField(sidecarLabel, sourceCategory, mapped.NormalizedName, value, source, 0.85),
        "string" => new RawMetadataFieldWrite(mapped.NormalizedName, value.Trim(), "string", value, source, sourceCategory, AdapterName, sidecarLabel, 0.85, "sidecar"),
        _ => NumberField(sidecarLabel, sourceCategory, mapped.NormalizedName, mapped.ValueType, value, source),
      });
    }

    return new SidecarParseResult(fields, Array.Empty<RawMetadataWarningWrite>());
  }

  /// <summary>The key and value pairs as evidence stores them: a JSON array of [key, value] pairs.</summary>
  public static JsonElement ToPayload(IReadOnlyList<KeyValuePair<string, string>> entries)
  {
    var buffer = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      writer.WriteStartArray();
      foreach (var (key, value) in entries)
      {
        writer.WriteStartArray();
        writer.WriteStringValue(key);
        writer.WriteStringValue(value);
        writer.WriteEndArray();
      }

      writer.WriteEndArray();
    }

    using var document = JsonDocument.Parse(buffer.WrittenMemory);
    return document.RootElement.Clone();
  }

  /// <summary>Reads stored [key, value] pairs back; malformed entries are skipped.</summary>
  public static IReadOnlyList<KeyValuePair<string, string>> FromPayload(JsonElement payload)
  {
    var entries = new List<KeyValuePair<string, string>>();
    if (payload.ValueKind != JsonValueKind.Array)
    {
      return entries;
    }

    foreach (var pair in payload.EnumerateArray())
    {
      if (pair.ValueKind == JsonValueKind.Array
              && pair.GetArrayLength() == 2
              && pair[0].ValueKind == JsonValueKind.String
              && pair[1].ValueKind == JsonValueKind.String)
      {
        entries.Add(KeyValuePair.Create(pair[0].GetString()!, pair[1].GetString()!));
      }
    }

    return entries;
  }

  private static RawMetadataFieldWrite DatetimeField(string sidecarPath, string sourceCategory, string normalizedName, string rawValue, string source, double confidence)
  {
    string? normalizedValue = null;
    if (DateTimeOffset.TryParse(rawValue.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
    {
      normalizedValue = parsed.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    return new RawMetadataFieldWrite(
            normalizedName,
            normalizedValue,
            "datetime",
            rawValue,
            source,
            sourceCategory,
            AdapterName,
            sidecarPath,
            normalizedValue is null ? 0.0 : confidence,
            "sidecar");
  }

  private static RawMetadataFieldWrite NumberField(string sidecarPath, string sourceCategory, string normalizedName, string valueType, string rawValue, string source)
  {
    string? normalizedValue = null;
    if (double.TryParse(rawValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
    {
      normalizedValue = parsed.ToString("R", CultureInfo.InvariantCulture);
    }

    return new RawMetadataFieldWrite(
            normalizedName,
            normalizedValue,
            valueType,
            rawValue,
            source,
            sourceCategory,
            AdapterName,
            sidecarPath,
            normalizedValue is null ? 0.0 : 0.85,
            "sidecar");
  }

  private static IEnumerable<(string Key, string Value)> ReadDictionary(XmlNode dictionary)
  {
    string? pendingKey = null;
    foreach (XmlNode child in dictionary.ChildNodes)
    {
      if (child.NodeType != XmlNodeType.Element)
      {
        continue;
      }

      if (child.Name == "key")
      {
        pendingKey = child.InnerText;
        continue;
      }

      if (pendingKey is null)
      {
        continue;
      }

      if (child.Name == "dict")
      {
        foreach (var nested in ReadDictionary(child))
        {
          yield return nested;
        }
      }
      else if (child.Name is "string" or "date" or "integer" or "real")
      {
        yield return (pendingKey, child.InnerText);
      }
      else if (child.Name is "true" or "false")
      {
        yield return (pendingKey, child.Name);
      }

      pendingKey = null;
    }
  }
}
