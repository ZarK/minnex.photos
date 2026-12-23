using System.Globalization;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Reads a command's payload. Every read that fails throws <see cref="IntentValidationException"/>
/// naming the field, for example <c>payload.location.lat</c>. A property that is absent differs
/// from a property that is null: null clears a value, absent leaves it as it is.
/// </summary>
internal readonly struct IntentPayload
{
  private readonly JsonElement element;
  private readonly string path;

  public IntentPayload(JsonElement element, string path = "payload")
  {
    this.element = element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? default : element;
    this.path = path;
    if (this.element.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
    {
      throw new IntentValidationException(path, "The payload must be a JSON object.");
    }
  }

  public string Path => path;

  /// <summary>True when the property is present, also when it is null.</summary>
  public bool Has(string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out _);

  public bool IsNull(string name) => Get(name) is { ValueKind: JsonValueKind.Null };

  public string Field(string name) => $"{path}.{name}";

  public string RequiredString(string name, int maxLength = int.MaxValue, bool trim = true) =>
      OptionalString(name, maxLength, trim) ?? throw new IntentValidationException(Field(name), $"{name} is required.");

  /// <summary>The string, trimmed; null when absent or null. An empty string stays empty.</summary>
  public string? OptionalString(string name, int maxLength = int.MaxValue, bool trim = true)
  {
    if (Get(name) is not { } value || value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    if (value.ValueKind != JsonValueKind.String)
    {
      throw new IntentValidationException(Field(name), $"{name} must be a string.");
    }

    var text = value.GetString()!;
    if (trim)
    {
      text = text.Trim();
    }

    if (text.Length > maxLength)
    {
      throw new IntentValidationException(Field(name), $"{name} can be at most {maxLength.ToString(CultureInfo.InvariantCulture)} characters.");
    }

    return text;
  }

  /// <summary>A non-empty string from a fixed list.</summary>
  public string RequiredChoice(string name, IReadOnlyCollection<string> choices) =>
      OptionalChoice(name, choices) ?? throw new IntentValidationException(Field(name), $"{name} is required: one of {string.Join(", ", choices)}.");

  public string? OptionalChoice(string name, IReadOnlyCollection<string> choices)
  {
    var value = OptionalString(name);
    if (value is null)
    {
      return null;
    }

    return choices.Contains(value)
        ? value
        : throw new IntentValidationException(Field(name), $"{name} must be one of {string.Join(", ", choices)}.");
  }

  public long RequiredInteger(string name, long min, long max) =>
      OptionalInteger(name, min, max) ?? throw new IntentValidationException(Field(name), $"{name} is required.");

  public long? OptionalInteger(string name, long min, long max)
  {
    if (Get(name) is not { } value || value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
    {
      throw new IntentValidationException(Field(name), $"{name} must be a whole number.");
    }

    return number >= min && number <= max
        ? number
        : throw new IntentValidationException(Field(name), $"{name} must be from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
  }

  public double? OptionalNumber(string name, double min, double max)
  {
    if (Get(name) is not { } value || value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
    {
      throw new IntentValidationException(Field(name), $"{name} must be a number.");
    }

    return number >= min && number <= max
        ? number
        : throw new IntentValidationException(Field(name), $"{name} must be from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
  }

  public bool RequiredBoolean(string name) =>
      OptionalBoolean(name) ?? throw new IntentValidationException(Field(name), $"{name} is required.");

  public bool? OptionalBoolean(string name)
  {
    if (Get(name) is not { } value || value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    return value.ValueKind switch
    {
      JsonValueKind.True => true,
      JsonValueKind.False => false,
      _ => throw new IntentValidationException(Field(name), $"{name} must be true or false."),
    };
  }

  /// <summary>A nested object, or null when absent or null.</summary>
  public IntentPayload? OptionalObject(string name)
  {
    if (Get(name) is not { } value || value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    return value.ValueKind == JsonValueKind.Object
        ? new IntentPayload(value, Field(name))
        : throw new IntentValidationException(Field(name), $"{name} must be an object.");
  }

  public JsonElement? OptionalElement(string name) => Get(name) is { ValueKind: not JsonValueKind.Null } value ? value : null;

  /// <summary>The objects of an array, each read with its own path (<c>payload.members[2]</c>); null when absent.</summary>
  public IReadOnlyList<IntentPayload>? OptionalObjects(string name, int maxCount = 10_000)
  {
    var array = OptionalArray(name, maxCount);
    if (array is null)
    {
      return null;
    }

    var items = new List<IntentPayload>();
    var index = 0;
    foreach (var item in array.Value.EnumerateArray())
    {
      var itemPath = $"{Field(name)}[{index.ToString(CultureInfo.InvariantCulture)}]";
      items.Add(item.ValueKind == JsonValueKind.Object
          ? new IntentPayload(item, itemPath)
          : throw new IntentValidationException(itemPath, $"Each entry of {name} must be an object."));
      index++;
    }

    return items;
  }

  /// <summary>The strings of an array, trimmed, each non-empty; null when absent.</summary>
  public IReadOnlyList<string>? OptionalStrings(string name, int maxCount = 100_000, int maxLength = int.MaxValue)
  {
    var array = OptionalArray(name, maxCount);
    if (array is null)
    {
      return null;
    }

    var values = new List<string>();
    var index = 0;
    foreach (var item in array.Value.EnumerateArray())
    {
      var itemPath = $"{Field(name)}[{index.ToString(CultureInfo.InvariantCulture)}]";
      var text = item.ValueKind == JsonValueKind.String ? item.GetString()!.Trim() : null;
      if (string.IsNullOrEmpty(text))
      {
        throw new IntentValidationException(itemPath, $"Each entry of {name} must be a non-empty string.");
      }

      if (text.Length > maxLength)
      {
        throw new IntentValidationException(itemPath, $"Each entry of {name} can be at most {maxLength.ToString(CultureInfo.InvariantCulture)} characters.");
      }

      values.Add(text);
      index++;
    }

    return values;
  }

  /// <summary>A position { lat, lon }: latitude −90 to 90, longitude −180 to 180, and not exactly 0, 0.</summary>
  public (double Lat, double Lon)? OptionalLocation(string name)
  {
    if (OptionalObject(name) is not { } location)
    {
      return null;
    }

    var lat = location.OptionalNumber("lat", -90, 90) ?? throw new IntentValidationException(location.Field("lat"), "lat is required.");
    var lon = location.OptionalNumber("lon", -180, 180) ?? throw new IntentValidationException(location.Field("lon"), "lon is required.");
    if (lat == 0 && lon == 0)
    {
      throw new IntentValidationException(Field(name), "A position of exactly 0, 0 is not a place.");
    }

    return (lat, lon);
  }

  public (double Lat, double Lon) RequiredLocation(string name) =>
      OptionalLocation(name) ?? throw new IntentValidationException(Field(name), $"{name} is required.");

  /// <summary>Rejects properties this command does not know, so a misspelt field never passes silently.</summary>
  public void AllowOnly(params string[] names)
  {
    if (element.ValueKind != JsonValueKind.Object)
    {
      return;
    }

    foreach (var property in element.EnumerateObject())
    {
      if (!names.Contains(property.Name, StringComparer.Ordinal))
      {
        throw new IntentValidationException(Field(property.Name), $"{property.Name} is not a field of this command.");
      }
    }
  }

  private JsonElement? OptionalArray(string name, int maxCount)
  {
    if (Get(name) is not { } value || value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    if (value.ValueKind != JsonValueKind.Array)
    {
      throw new IntentValidationException(Field(name), $"{name} must be an array.");
    }

    return value.GetArrayLength() <= maxCount
        ? value
        : throw new IntentValidationException(Field(name), $"{name} can hold at most {maxCount.ToString(CultureInfo.InvariantCulture)} entries.");
  }

  private JsonElement? Get(string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;
}
