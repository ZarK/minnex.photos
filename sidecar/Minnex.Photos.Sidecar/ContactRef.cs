using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The record of a person in another app: <c>{ app, kind, id }</c>, such as <c>{ app: "contacts", kind: "person", id }</c>
/// for a person of Minnex Contacts. It is stored whole with the person it was linked to, and answers about a person go by it.
/// </summary>
internal sealed record ContactRef(string App, string Kind, string Id)
{
  /// <summary>The most characters one part holds.</summary>
  public const int LongestPart = 200;

  private static readonly string[] Parts = { "app", "kind", "id" };

  /// <summary>The reference to a person of Minnex Contacts.</summary>
  public static ContactRef Person(string id) => new("contacts", "person", id);

  /// <summary>What a reference is stored under, and looked up by: <c>app:kind:id</c>. No part holds a colon, so the key splits back.</summary>
  [JsonIgnore]
  public string Key => $"{App}:{Kind}:{Id}";

  public JsonObject ToJson() => new() { ["app"] = App, ["kind"] = Kind, ["id"] = Id };

  /// <summary>Why a part cannot be one, or null when it can: every part is a non-empty text of at most <see cref="LongestPart"/> characters without a colon.</summary>
  public static string? Problem(string? part) =>
      string.IsNullOrEmpty(part) ? "cannot be empty"
          : part.Length > LongestPart ? $"can be at most {LongestPart} characters"
          : part.Contains(':', StringComparison.Ordinal) ? "cannot hold ':'"
          : null;

  /// <summary>The reference of three parts, trimmed; null when one of them cannot be a part (<see cref="Problem"/>).</summary>
  public static ContactRef? Of(string? app, string? kind, string? id)
  {
    var parts = new[] { app?.Trim(), kind?.Trim(), id?.Trim() };
    return parts.Any(part => Problem(part) is not null) ? null : new ContactRef(parts[0]!, parts[1]!, parts[2]!);
  }

  /// <summary>The reference an object holds; null when it is not an object of three usable parts.</summary>
  public static ContactRef? FromJson(JsonNode? node)
  {
    if (node is not JsonObject value)
    {
      return null;
    }

    string? Part(string name) => value[name] is JsonValue part && part.TryGetValue<string>(out var text) ? text : null;
    return Of(Part("app"), Part("kind"), Part("id"));
  }

  /// <summary>The reference a stored key <c>app:kind:id</c> names; null when it does not split into three usable parts.</summary>
  public static ContactRef? FromKey(string? key) =>
      key?.Split(':') is [var app, var kind, var id] && Of(app, kind, id) is { } contactRef && contactRef.Key == key ? contactRef : null;

  /// <summary>The reference a command's payload holds under <paramref name="name"/>; null when absent or null.</summary>
  public static ContactRef? FromPayload(IntentPayload payload, string name)
  {
    if (payload.OptionalObject(name) is not { } value)
    {
      return null;
    }

    value.AllowOnly(Parts);
    var parts = Parts.Select(part =>
    {
      var text = value.OptionalString(part) ?? throw new IntentValidationException(value.Field(part), $"{part} is required.");
      return Problem(text) is { } problem ? throw new IntentValidationException(value.Field(part), $"{part} {problem}.") : text;
    }).ToArray();
    return new ContactRef(parts[0], parts[1], parts[2]);
  }
}
