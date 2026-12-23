using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Key names of exiftool output read with copy numbers (<c>-G1:4</c>). A tag that occurs more than
/// once in a file keeps every occurrence: exiftool names one of them <c>Group:Tag</c> and each other
/// <c>Group:CopyN:Tag</c>, where N counts the occurrences of the tag name in the whole file. Readers
/// of named tags read the primary occurrence of each <c>Group:Tag</c>: the one without a copy
/// number, or else the one with the lowest number. That is the value exiftool returns for the
/// key when duplicates are left out, so output without copy numbers reads the same.
/// </summary>
public static class ExiftoolKeys
{
  private const string CopyPrefix = "Copy";

  /// <summary>
  /// The key without its copy number, and the copy number (0 for a key without one):
  /// <c>IFD0:Copy2:Make</c> gives <c>IFD0:Make</c> and 2.
  /// </summary>
  public static string WithoutCopy(string key, out int copy)
  {
    ArgumentNullException.ThrowIfNull(key);
    copy = 0;
    var first = key.IndexOf(':', StringComparison.Ordinal);
    if (first <= 0)
    {
      return key;
    }

    var second = key.IndexOf(':', first + 1);
    var start = first + 1;
    if (second <= start + CopyPrefix.Length
            || string.CompareOrdinal(key, start, CopyPrefix, 0, CopyPrefix.Length) != 0
            || !int.TryParse(key.AsSpan(start + CopyPrefix.Length, second - start - CopyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number <= 0)
    {
      return key;
    }

    copy = number;
    return string.Concat(key.AsSpan(0, first + 1), key.AsSpan(second + 1));
  }

  /// <summary>
  /// The primary occurrence of every key of an exiftool object, named without its copy number, in
  /// the order of each key's first occurrence. An object without copy numbers is returned as it is.
  /// </summary>
  public static JsonElement Primary(JsonElement output)
  {
    if (output.ValueKind != JsonValueKind.Object || !output.EnumerateObject().Any(property => HasCopy(property.Name)))
    {
      return output;
    }

    var order = new List<string>();
    var chosen = new Dictionary<string, (int Copy, JsonElement Value)>(StringComparer.Ordinal);
    foreach (var property in output.EnumerateObject())
    {
      var key = WithoutCopy(property.Name, out var copy);
      if (!chosen.TryGetValue(key, out var existing))
      {
        order.Add(key);
        chosen[key] = (copy, property.Value);
      }
      else if (copy < existing.Copy)
      {
        chosen[key] = (copy, property.Value);
      }
    }

    var buffer = new ArrayBufferWriter<byte>(4096);
    using (var writer = new Utf8JsonWriter(buffer))
    {
      writer.WriteStartObject();
      foreach (var key in order)
      {
        writer.WritePropertyName(key);
        chosen[key].Value.WriteTo(writer);
      }

      writer.WriteEndObject();
    }

    using var primary = JsonDocument.Parse(buffer.WrittenMemory);
    return primary.RootElement.Clone();
  }

  /// <summary>The primary occurrence of one key of an exiftool object.</summary>
  public static bool TryGetPrimary(JsonElement output, string key, out JsonElement value)
  {
    ArgumentNullException.ThrowIfNull(key);
    value = default;
    if (output.ValueKind != JsonValueKind.Object)
    {
      return false;
    }

    var best = int.MaxValue;
    foreach (var property in output.EnumerateObject())
    {
      if (string.Equals(WithoutCopy(property.Name, out var copy), key, StringComparison.Ordinal) && copy < best)
      {
        best = copy;
        value = property.Value;
      }
    }

    return best != int.MaxValue;
  }

  private static bool HasCopy(string key)
  {
    WithoutCopy(key, out var copy);
    return copy > 0;
  }
}
