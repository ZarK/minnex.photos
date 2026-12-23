using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>
/// The JSON Schema of the Studio photo tools (minnex.core schemas/studio/photos.json, with the error body of
/// schemas/surfaces/error.json it names), read from the minnex.core checkout at test time, so that the Studio test double
/// answers and takes only what the contract allows. It checks the keywords those schemas use: <c>$ref</c>, <c>type</c>,
/// <c>required</c>, <c>properties</c>, <c>additionalProperties</c>, <c>items</c>, <c>enum</c>, <c>const</c>,
/// <c>pattern</c>, <c>minLength</c>, <c>minimum</c>, <c>maximum</c>, <c>allOf</c>, <c>oneOf</c>, <c>if</c>/<c>then</c>
/// and <c>not</c>; <c>format</c> and <c>default</c> say nothing to check. A checkout without the schema fails the tests
/// that need it, with where it was looked for: they are not skipped in silence.
/// </summary>
internal sealed class StudioContractSchema
{
  private readonly JsonObject photos;
  private readonly JsonObject error;

  private StudioContractSchema(JsonObject photos, JsonObject error)
  {
    this.photos = photos;
    this.error = error;
  }

  private static readonly Lazy<StudioContractSchema> Loaded = new(Load);

  /// <summary>The schema, read once.</summary>
  /// <exception cref="InvalidOperationException">minnex.core is not found: set MINNEX_CORE_DIR to its checkout.</exception>
  public static StudioContractSchema Contract => Loaded.Value;

  private static StudioContractSchema Load()
  {
    var looked = new List<string>();
    var roots = new List<string>();
    if (Environment.GetEnvironmentVariable("MINNEX_CORE_DIR") is { Length: > 0 } configured)
    {
      roots.Add(configured);
    }

    for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
    {
      roots.Add(Path.Combine(folder.FullName, "minnex.core"));
    }

    foreach (var root in roots)
    {
      var photos = Path.Combine(root, "schemas", "studio", "photos.json");
      var error = Path.Combine(root, "schemas", "surfaces", "error.json");
      looked.Add(photos);
      if (File.Exists(photos) && File.Exists(error))
      {
        return new StudioContractSchema((JsonObject)JsonNode.Parse(File.ReadAllText(photos))!, (JsonObject)JsonNode.Parse(File.ReadAllText(error))!);
      }
    }

    throw new InvalidOperationException("THE STUDIO CONTRACT SCHEMA IS MISSING: the Studio tests check the test double against minnex.core schemas/studio/photos.json and cannot run without it. Set MINNEX_CORE_DIR to the minnex.core checkout. Looked in: " + string.Join("; ", looked));
  }

  /// <summary>What is wrong with <paramref name="value"/> by the definition <paramref name="name"/> of photos.json (<c>status</c>, <c>submit</c>, <c>jobEnvelope</c>, ...); empty when nothing is.</summary>
  public IReadOnlyList<string> Check(string name, JsonNode? value)
  {
    var errors = new List<string>();
    Validate(photos, Resolve(photos, $"#/$defs/{name}"), Parsed(value), "$", errors);
    return errors;
  }

  /// <summary>What is wrong with an error body by schemas/surfaces/error.json.</summary>
  public IReadOnlyList<string> CheckError(JsonNode? value)
  {
    var errors = new List<string>();
    Validate(error, error, Parsed(value), "$", errors);
    return errors;
  }

  /// <summary>The value as a reader of the wire gets it: numbers made in code read as numbers of any kind.</summary>
  private static JsonNode? Parsed(JsonNode? value) => value is null ? null : JsonNode.Parse(value.ToJsonString());

  private (JsonObject Document, JsonNode Schema) Ref(JsonObject document, string reference)
  {
    if (reference.StartsWith("../surfaces/error.json", StringComparison.Ordinal))
    {
      var fragment = reference["../surfaces/error.json".Length..];
      return (error, fragment.Length == 0 ? error : Resolve(error, fragment));
    }

    return (document, Resolve(document, reference));
  }

  private static JsonNode Resolve(JsonObject document, string pointer)
  {
    if (!pointer.StartsWith("#/", StringComparison.Ordinal))
    {
      throw new InvalidOperationException($"The schema names a reference the test cannot follow: {pointer}");
    }

    JsonNode node = document;
    foreach (var part in pointer[2..].Split('/'))
    {
      node = node[part] ?? throw new InvalidOperationException($"The schema has no {pointer}.");
    }

    return node;
  }

  private bool Valid(JsonObject document, JsonNode schema, JsonNode? value)
  {
    var errors = new List<string>();
    Validate(document, schema, value, "$", errors);
    return errors.Count == 0;
  }

  private void Validate(JsonObject document, JsonNode schema, JsonNode? value, string at, List<string> errors)
  {
    if (schema is not JsonObject rule)
    {
      return;
    }

    if (rule["$ref"] is JsonValue reference)
    {
      var (next, target) = Ref(document, reference.GetValue<string>());
      Validate(next, target, value, at, errors);
    }

    if (rule["type"] is { } type && !TypeMatches(type, value))
    {
      errors.Add($"{at}: is {Kind(value)}, not {type.ToJsonString()}");
      return;
    }

    if (rule["enum"] is JsonArray options && !options.Any(option => JsonNode.DeepEquals(option, value)))
    {
      errors.Add($"{at}: {value?.ToJsonString() ?? "null"} is not one of {options.ToJsonString()}");
    }

    if (rule["const"] is { } constant && !JsonNode.DeepEquals(constant, value))
    {
      errors.Add($"{at}: is not {constant.ToJsonString()}");
    }

    if (value is JsonValue scalar)
    {
      if (scalar.GetValueKind() == JsonValueKind.String)
      {
        var text = scalar.GetValue<string>();
        if (rule["pattern"] is JsonValue pattern && !Regex.IsMatch(text, pattern.GetValue<string>(), RegexOptions.CultureInvariant))
        {
          errors.Add($"{at}: '{text}' does not match {pattern.GetValue<string>()}");
        }

        if (rule["minLength"] is JsonValue least && text.Length < least.GetValue<int>())
        {
          errors.Add($"{at}: is shorter than {least.GetValue<int>()}");
        }
      }

      if (scalar.GetValueKind() == JsonValueKind.Number)
      {
        var number = scalar.GetValue<double>();
        if (rule["minimum"] is JsonValue minimum && number < minimum.GetValue<double>())
        {
          errors.Add($"{at}: {number.ToString(CultureInfo.InvariantCulture)} is below {minimum.GetValue<double>().ToString(CultureInfo.InvariantCulture)}");
        }

        if (rule["maximum"] is JsonValue maximum && number > maximum.GetValue<double>())
        {
          errors.Add($"{at}: {number.ToString(CultureInfo.InvariantCulture)} is above {maximum.GetValue<double>().ToString(CultureInfo.InvariantCulture)}");
        }
      }
    }

    if (value is JsonObject obj)
    {
      foreach (var name in (rule["required"] as JsonArray ?? new JsonArray()).Select(item => item!.GetValue<string>()))
      {
        if (!obj.ContainsKey(name))
        {
          errors.Add($"{at}: has no {name}");
        }
      }

      var properties = rule["properties"] as JsonObject;
      foreach (var (name, child) in obj)
      {
        if (properties?[name] is { } property)
        {
          Validate(document, property, child, $"{at}.{name}", errors);
        }
        else if (rule["additionalProperties"] is JsonValue more && more.GetValueKind() == JsonValueKind.False)
        {
          errors.Add($"{at}: has {name}, which the contract does not have");
        }
      }
    }

    if (value is JsonArray array && rule["items"] is { } items)
    {
      for (var index = 0; index < array.Count; index++)
      {
        Validate(document, items, array[index], $"{at}[{index}]", errors);
      }
    }

    foreach (var part in rule["allOf"] as JsonArray ?? new JsonArray())
    {
      Validate(document, part!, value, at, errors);
    }

    if (rule["oneOf"] is JsonArray choices && choices.Count(choice => Valid(document, choice!, value)) != 1)
    {
      errors.Add($"{at}: is not exactly one of {choices.Count} shapes");
    }

    if (rule["if"] is { } condition && Valid(document, condition, value) && rule["then"] is { } then)
    {
      Validate(document, then, value, at, errors);
    }

    if (rule["not"] is { } not && Valid(document, not, value))
    {
      errors.Add($"{at}: is what the contract rules out ({not.ToJsonString()})");
    }
  }

  private static bool TypeMatches(JsonNode type, JsonNode? value) => type switch
  {
    JsonArray any => any.Any(item => TypeMatches(item!, value)),
    JsonValue one => one.GetValue<string>() switch
    {
      "object" => value is JsonObject,
      "array" => value is JsonArray,
      "null" => value is null,
      "string" => value is JsonValue text && text.GetValueKind() == JsonValueKind.String,
      "boolean" => value is JsonValue flag && flag.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
      "number" => value is JsonValue number && number.GetValueKind() == JsonValueKind.Number,
      "integer" => value is JsonValue whole && whole.GetValueKind() == JsonValueKind.Number && whole.TryGetValue<double>(out var n) && Math.Floor(n) == n,
      _ => false,
    },
    _ => false,
  };

  private static string Kind(JsonNode? value) => value switch
  {
    null => "null",
    JsonObject => "an object",
    JsonArray => "an array",
    JsonValue scalar => scalar.GetValueKind().ToString().ToLowerInvariant(),
    _ => "unknown",
  };
}
