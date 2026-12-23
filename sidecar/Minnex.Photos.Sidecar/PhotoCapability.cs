using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Photos.Sidecar;

/// <summary>The six canonical capability permission groups across MCP, HTTP API, CLI, and Settings.</summary>
internal static class PhotoPermissionGroup
{
  public const string Read = "read";
  public const string Import = "import";
  public const string Organize = "organize";
  public const string People = "people";
  public const string Export = "export";
  public const string Admin = "admin";

  public static IReadOnlyList<string> All { get; } = new[]
  {
    Read,
    Import,
    Organize,
    People,
    Export,
    Admin,
  };

  public static IReadOnlyList<string> DefaultMcp { get; } = new[] { Read };

  public static IReadOnlyList<string> DefaultApi { get; } = All;

  public static bool IsValid(string? group) =>
      group is not null && All.Contains(group, StringComparer.Ordinal);

  /// <summary>Returns the valid permission groups from <paramref name="groups"/> in canonical order, each at most once.</summary>
  public static IReadOnlyList<string> Normalize(IEnumerable<string> groups)
  {
    var chosen = groups.Where(IsValid).ToHashSet(StringComparer.Ordinal);
    return All.Where(chosen.Contains).ToArray();
  }

  /// <summary>Parses a comma-separated <c>--allow &lt;groups&gt;</c> value (or <c>all</c>).</summary>
  public static bool TryParseAllowFlag(string? raw, out IReadOnlyList<string> groups, out string? error)
  {
    var validList = string.Join(", ", All);
    if (string.IsNullOrWhiteSpace(raw))
    {
      groups = Array.Empty<string>();
      error = $"--allow requires a comma-separated list of permission groups ({validList}) or 'all'.";
      return false;
    }

    var chosen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var part in raw.Split(','))
    {
      var token = part.Trim();
      if (token.Length == 0)
      {
        groups = Array.Empty<string>();
        error = $"--allow contains an empty group name. Valid permission groups are: {validList} (or 'all').";
        return false;
      }

      if (string.Equals(token, "all", StringComparison.Ordinal))
      {
        foreach (var group in All)
        {
          chosen.Add(group);
        }

        continue;
      }

      if (!IsValid(token))
      {
        groups = Array.Empty<string>();
        error = $"Unknown permission group '{token}'. Valid permission groups are: {validList} (or 'all').";
        return false;
      }

      chosen.Add(token);
    }

    groups = All.Where(chosen.Contains).ToArray();
    error = null;
    return true;
  }
}

/// <summary>One operation of the library (surfaces contract): the HTTP API, the MCP server and the CLI come from this definition.</summary>
internal sealed record PhotoCapability
{
  public const int MaxDescriptionLength = 600;
  private static readonly System.Text.RegularExpressions.Regex IdPattern =
      new("^photos\\.[a-z][a-z0-9]*\\.[a-z][a-z0-9]*$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
  private static readonly HashSet<string> IrregularPluralNouns = new(StringComparer.Ordinal) { "people", "tidy" };

  public static bool IsValidCapabilityId(string? id)
  {
    if (string.IsNullOrEmpty(id) || !IdPattern.IsMatch(id))
    {
      return false;
    }

    var noun = id.Split('.')[1];
    return noun.EndsWith('s') || IrregularPluralNouns.Contains(noun);
  }

  public PhotoCapability(
      string Id,
      string Title,
      string Description,
      JsonObject Properties,
      IReadOnlyList<string> RequiredNames,
      Func<JsonObject, CancellationToken, Task<JsonObject>> Run,
      string PermissionGroup,
      string Tag,
      JsonObject Output)
  {
    if (!IsValidCapabilityId(Id))
    {
      throw new ArgumentException($"Capability '{Id}' must match ^photos.[a-z][a-z0-9]*.[a-z][a-z0-9]*$ with a plural noun segment.", nameof(Id));
    }

    if (string.IsNullOrWhiteSpace(Description) || Description.Length > MaxDescriptionLength)
    {
      throw new ArgumentException($"Capability '{Id}' description must be 1 to {MaxDescriptionLength} characters (got {Description?.Length ?? 0}).", nameof(Description));
    }

    if (!PhotoPermissionGroup.IsValid(PermissionGroup))
    {
      throw new ArgumentException($"Capability '{Id}' has invalid permission group '{PermissionGroup}'.", nameof(PermissionGroup));
    }

    if (string.IsNullOrWhiteSpace(Tag))
    {
      throw new ArgumentException($"Capability '{Id}' must declare a non-empty domain tag.", nameof(Tag));
    }

    if (Output["type"]?.GetValue<string>() != "object" || Output["properties"] is not JsonObject)
    {
      throw new ArgumentException($"Capability '{Id}' must declare an object OutputSchema with properties.", nameof(Output));
    }

    this.Id = Id;
    this.Title = Title;
    this.Description = Description;
    this.Properties = Properties;
    this.RequiredNames = RequiredNames;
    this.Run = Run;
    this.PermissionGroup = PermissionGroup;
    this.Tag = Tag;
    this.Output = Output;
  }

  public string Id { get; }

  public string Title { get; }

  public string Description { get; }

  public JsonObject Properties { get; }

  public IReadOnlyList<string> RequiredNames { get; }

  public Func<JsonObject, CancellationToken, Task<JsonObject>> Run { get; }

  public string PermissionGroup { get; }

  public string Tag { get; }

  public JsonObject Output { get; }

  /// <summary>Whether it changes the library or host state; a write takes dryRun and idempotencyKey.</summary>
  public bool Write { get; init; }

  /// <summary>Whether this write deletes data, cancels irreversible work, or resets state.</summary>
  public bool Destructive { get; init; }

  /// <summary>Whether repeating the same call without an idempotencyKey leaves state unchanged.</summary>
  public bool Idempotent { get; init; }

  public bool ReadOnlyHint => !Write;

  public bool DestructiveHint => Write && Destructive;

  public bool IdempotentHint => !Write || Idempotent;

  public string Kind => Write ? "write" : "read";

  public string ToolName => Id.Replace('.', '_');

  public JsonObject InputSchema() => new()
  {
    ["type"] = "object",
    ["properties"] = Properties.DeepClone(),
    ["required"] = new JsonArray(RequiredNames.Select(name => (JsonNode)name).ToArray()),
    ["additionalProperties"] = false,
  };

  public JsonObject OutputSchema() => (JsonObject)Output.DeepClone();

  /// <summary>The MCP tool of this capability.</summary>
  public JsonObject Tool() => new()
  {
    ["name"] = ToolName,
    ["title"] = Title,
    ["description"] = Description,
    ["inputSchema"] = InputSchema(),
    ["annotations"] = new JsonObject
    {
      ["readOnlyHint"] = ReadOnlyHint,
      ["destructiveHint"] = DestructiveHint,
      ["idempotentHint"] = IdempotentHint,
      ["openWorldHint"] = false,
    },
  };

  /// <summary>Refuses an input with a field the capability does not have, without a required field, or of the wrong type.</summary>
  public void Check(JsonObject input)
  {
    foreach (var (name, value) in input)
    {
      if (Properties[name] is not JsonObject schema)
      {
        var known = Properties.Select(pair => pair.Key);
        throw new CapabilityProblem($"{name} is not a field of {Id}. The fields are: {string.Join(", ", known)}.", field: name);
      }

      if (value is null && AllowsNull(schema))
      {
        continue;
      }

      var type = PrimaryType(schema);
      var kind = value?.GetValueKind();
      var fits = type switch
      {
        "string" => kind == JsonValueKind.String,
        "integer" => kind == JsonValueKind.Number && IsWholeNumber(value as JsonValue),
        "number" => kind == JsonValueKind.Number,
        "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
        "array" => kind == JsonValueKind.Array,
        "object" => kind == JsonValueKind.Object,
        _ => true,
      };
      if (!fits)
      {
        throw new CapabilityProblem($"{name} must be of the type {type}.", field: name);
      }

      if (type == "string" && schema["enum"] is JsonArray allowed && !allowed.Any(item => item?.GetValueKind() == JsonValueKind.String && item.GetValue<string>() == value!.GetValue<string>()))
      {
        var choices = allowed.Where(item => item?.GetValueKind() == JsonValueKind.String).Select(item => item!.GetValue<string>()).ToArray();
        var message = choices.Length == 1
            ? $"{name} must be {choices[0]}."
            : $"{name} must be one of: {string.Join(", ", choices)}.";
        throw new CapabilityProblem(message, field: name);
      }

      if (type == "string" && schema["pattern"]?.GetValue<string>() is { } pattern && !System.Text.RegularExpressions.Regex.IsMatch(value!.GetValue<string>(), pattern))
      {
        throw new CapabilityProblem($"{name}: {schema["description"]?.GetValue<string>()}", field: name, hint: schema["description"]?.GetValue<string>());
      }
    }

    if (RequiredNames.FirstOrDefault(name => !input.ContainsKey(name) || (input[name] is null && !AllowsNull(Properties[name] as JsonObject))) is { } missing)
    {
      throw new CapabilityProblem($"{missing} is required.", field: missing);
    }
  }

  private static string? PrimaryType(JsonObject? schema) => schema?["type"] switch
  {
    JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
    JsonArray types => types
        .Select(item => item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null)
        .FirstOrDefault(item => item is not null and not "null"),
    _ => null,
  };

  private static bool AllowsNull(JsonObject? schema)
  {
    if (schema is null)
    {
      return false;
    }

    if (schema["type"] is null)
    {
      return true;
    }

    return schema["type"] is JsonArray types && types.Any(item => item?.GetValueKind() == JsonValueKind.String && item.GetValue<string>() == "null");
  }

  /// <summary>
  /// The input of a read from the query of a GET: the JSON in <c>input</c>, or one parameter for each field, read by the
  /// type of the field.
  /// </summary>
  public JsonObject InputOfQuery(IEnumerable<KeyValuePair<string, string?[]>> query)
  {
    var parameters = query.ToList();
    if (parameters.FirstOrDefault(pair => pair.Key == "input").Value is [{ } json])
    {
      return ParseInput(json);
    }

    var input = new JsonObject();
    foreach (var (name, values) in parameters)
    {
      var type = PrimaryType(Properties[name] as JsonObject);
      var text = values.LastOrDefault() ?? string.Empty;
      input[name] = type switch
      {
        "integer" when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
        "number" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real) => real,
        "boolean" when bool.TryParse(text, out var flag) => flag,
        "array" => new JsonArray(values.Select(value => (JsonNode?)value).ToArray()),
        "object" => TryParseObjectParameter(text) ?? (JsonNode)text,
        _ => text,
      };
    }

    return input;
  }

  private static JsonObject? TryParseObjectParameter(string text)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      return null;
    }

    try
    {
      return JsonNode.Parse(text) as JsonObject;
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static bool IsWholeNumber(JsonValue? value) =>
      value is not null
      && (value.TryGetValue<int>(out _)
          || value.TryGetValue<long>(out _)
          || (value.TryGetValue<double>(out var real) && double.IsFinite(real) && real == Math.Truncate(real)));

  /// <summary>The JSON of an input, which must be an object.</summary>
  public static JsonObject ParseInput(string text)
  {
    try
    {
      return (string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)) as JsonObject
          ?? throw new CapabilityProblem("The input must be a JSON object.", "invalid_json");
    }
    catch (JsonException ex)
    {
      throw new CapabilityProblem($"The input is not JSON: {ex.Message}", "invalid_json");
    }
  }
}

/// <summary>A capability that cannot answer: every surface shows it as the one error body of the surfaces contract.</summary>
internal sealed class CapabilityProblem : Exception
{
  public CapabilityProblem(string message, string code = "invalid_input", string? field = null, string? hint = null)
      : base(message)
  {
    Code = code;
    Field = field;
    Hint = hint;
  }

  public string Code { get; }

  public string? Field { get; }

  public string? Hint { get; }

  public SurfaceException Surface() => new(Code, Message, Field, Hint);

  /// <summary>The problem of an error body from the engine.</summary>
  public static CapabilityProblem Of(JsonNode? body, string fallback) => new(
      body?["error"]?["message"]?.GetValue<string>() ?? fallback,
      body?["error"]?["code"]?.GetValue<string>() ?? "internal",
      body?["error"]?["field"]?.GetValue<string>(),
      body?["error"]?["hint"]?.GetValue<string>());
}
