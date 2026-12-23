using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>Handles one object of a scanned array; the reader stands on its start and must be left on its end.</summary>
internal delegate void JsonObjectHandler(string? arrayName, ref Utf8JsonReader reader);

/// <summary>
/// Reads the objects of the arrays of a JSON document from a stream one at a time: the array at the top level,
/// or the arrays of the named top-level properties, in the order they come. Only one object is ever held (with
/// the bytes around it), so a file of any size streams. Each object is complete in the buffer when its handler
/// runs, so the handler can read it with <see cref="Utf8JsonReader"/> or <see cref="JsonDocument.ParseValue"/>.
/// Values of other properties are passed over token by token.
/// </summary>
internal sealed class JsonArrayScanner
{
  private const int FirstBufferBytes = 1 << 20;

  private readonly Stream stream;
  private readonly IReadOnlySet<string> arrays;
  private readonly JsonObjectHandler handler;
  private readonly CancellationToken cancellation;
  private byte[] buffer = new byte[FirstBufferBytes];
  private int start;
  private int end;
  private bool finalBlock;
  private JsonReaderState state = new(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
  private Phase phase = Phase.Root;
  private string? currentArray;

  private JsonArrayScanner(Stream stream, IReadOnlySet<string> arrays, JsonObjectHandler handler, CancellationToken cancellation)
  {
    this.stream = stream;
    this.arrays = arrays;
    this.handler = handler;
    this.cancellation = cancellation;
  }

  private enum Phase
  {
    Root,
    RootObject,
    InArray,
    Done,
  }

  /// <param name="arrays">The top-level properties whose arrays are read; an array at the top level is always read (its name is null).</param>
  public static void Scan(Stream stream, IReadOnlySet<string> arrays, JsonObjectHandler handler, CancellationToken cancellation = default)
  {
    ArgumentNullException.ThrowIfNull(stream);
    ArgumentNullException.ThrowIfNull(arrays);
    ArgumentNullException.ThrowIfNull(handler);
    new JsonArrayScanner(stream, arrays, handler, cancellation).Run();
  }

  private void Run()
  {
    do
    {
      Fill();
    }
    while (end - start < 3 && !finalBlock);

    if (end - start >= 3 && buffer[start] == 0xEF && buffer[start + 1] == 0xBB && buffer[start + 2] == 0xBF)
    {
      start += 3;
    }

    var objects = 0;
    while (true)
    {
      var reader = new Utf8JsonReader(buffer.AsSpan(start, end - start), finalBlock, state);
      Advance(ref reader, ref objects);
      if (phase == Phase.Done)
      {
        return;
      }

      if (finalBlock)
      {
        throw new JsonException("The JSON ends before its arrays do.");
      }

      Fill();
    }
  }

  /// <summary>
  /// Reads on from the saved point until the document's end, or until the bytes in the buffer end; then the
  /// saved point is the last one a read can start again from: before a token, an object or a value to pass over
  /// that is not whole in the buffer yet.
  /// </summary>
  private void Advance(ref Utf8JsonReader reader, ref int objects)
  {
    while (true)
    {
      var before = (int)reader.BytesConsumed;
      var beforeState = reader.CurrentState;
      if (!reader.Read())
      {
        Keep(before, beforeState);
        return;
      }

      switch (phase)
      {
        case Phase.Root:
          if (reader.TokenType == JsonTokenType.StartArray)
          {
            phase = Phase.InArray;
            currentArray = null;
          }
          else if (reader.TokenType == JsonTokenType.StartObject)
          {
            phase = Phase.RootObject;
          }
          else
          {
            phase = Phase.Done;
            return;
          }

          break;

        case Phase.RootObject:
          if (reader.TokenType == JsonTokenType.EndObject)
          {
            phase = Phase.Done;
            return;
          }

          if (reader.TokenType == JsonTokenType.PropertyName)
          {
            var name = reader.GetString()!;
            if (arrays.Contains(name))
            {
              var lookahead = reader;
              if (!lookahead.Read())
              {
                Keep(before, beforeState);
                return;
              }

              if (lookahead.TokenType == JsonTokenType.StartArray)
              {
                reader.Read();
                currentArray = name;
                phase = Phase.InArray;
                break;
              }
            }

            // Another property's value (or a named one that holds no array) is passed over whole, or read again
            // from its name once more bytes are in.
            if (!reader.TrySkip())
            {
              Keep(before, beforeState);
              return;
            }
          }

          break;

        case Phase.InArray:
          if (reader.TokenType == JsonTokenType.EndArray)
          {
            phase = currentArray is null ? Phase.Done : Phase.RootObject;
            if (phase == Phase.Done)
            {
              return;
            }

            break;
          }

          if (reader.TokenType != JsonTokenType.StartObject)
          {
            if (!reader.TrySkip())
            {
              Keep(before, beforeState);
              return;
            }

            break;
          }

          var probe = reader;
          if (!probe.TrySkip())
          {
            Keep(before, beforeState);
            return;
          }

          var depth = reader.CurrentDepth;
          handler(currentArray, ref reader);
          if (reader.TokenType != JsonTokenType.EndObject || reader.CurrentDepth != depth)
          {
            throw new InvalidOperationException("A handler must read its whole object.");
          }

          if ((++objects & 0xFFF) == 0)
          {
            cancellation.ThrowIfCancellationRequested();
          }

          break;
      }
    }
  }

  private void Keep(int consumed, JsonReaderState resumeState)
  {
    start += consumed;
    state = resumeState;
  }

  /// <summary>Keeps the bytes not yet read, grows the buffer when one value fills it, and reads more of the stream.</summary>
  private void Fill()
  {
    if (start > 0)
    {
      Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
      end -= start;
      start = 0;
    }

    if (end == buffer.Length)
    {
      Array.Resize(ref buffer, buffer.Length * 2);
    }

    var read = stream.Read(buffer, end, buffer.Length - end);
    end += read;
    finalBlock = read == 0;
  }
}

/// <summary>Values of the location exports: times, numbers written as numbers or text, and positions written as text.</summary>
internal static class LocationJson
{
  /// <summary>
  /// An ISO 8601 time (<c>2022-01-12T17:18:24.190Z</c>, <c>2024-04-03T08:13:57.000+02:00</c>, <c>+0200</c>, no
  /// zone read as UTC) as Unix seconds (the fraction dropped) and the offset it states (null for none or Z).
  /// </summary>
  public static bool TryParseTime(ReadOnlySpan<byte> text, out long unixSeconds, out int? offsetMinutes)
  {
    unixSeconds = 0;
    offsetMinutes = null;
    if (text.Length >= 19 && text[4] == '-' && text[7] == '-' && (text[10] == 'T' || text[10] == ' ') && text[13] == ':' && text[16] == ':'
        && Digits(text[..4], out var year) && Digits(text.Slice(5, 2), out var month) && Digits(text.Slice(8, 2), out var day)
        && Digits(text.Slice(11, 2), out var hour) && Digits(text.Slice(14, 2), out var minute) && Digits(text.Slice(17, 2), out var second)
        && year >= 1 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) && hour <= 23 && minute <= 59 && second <= 60)
    {
      var rest = text[19..];
      if (rest.Length > 0 && rest[0] == '.')
      {
        var digits = 1;
        while (digits < rest.Length && rest[digits] >= '0' && rest[digits] <= '9')
        {
          digits++;
        }

        rest = rest[digits..];
      }

      int? offset;
      if (rest.Length == 0)
      {
        offset = null;
      }
      else if (rest.Length == 1 && (rest[0] == 'Z' || rest[0] == 'z'))
      {
        offset = 0;
      }
      else if (rest.Length is 6 or 5 && (rest[0] == '+' || rest[0] == '-')
          && Digits(rest.Slice(1, 2), out var offsetHours)
          && Digits(rest.Length == 6 ? rest.Slice(4, 2) : rest.Slice(3, 2), out var offsetMinutesPart)
          && (rest.Length == 5 || rest[3] == ':'))
      {
        offset = (rest[0] == '-' ? -1 : 1) * ((offsetHours * 60) + offsetMinutesPart);
      }
      else
      {
        return FallbackParse(text, out unixSeconds, out offsetMinutes);
      }

      var local = new DateTime(year, month, day, hour, minute, Math.Min(second, 59), DateTimeKind.Unspecified);
      unixSeconds = (long)(local - DateTime.UnixEpoch).TotalSeconds - ((offset ?? 0) * 60L);
      offsetMinutes = offset is 0 && (rest.Length == 1) ? null : offset;
      return true;
    }

    return FallbackParse(text, out unixSeconds, out offsetMinutes);
  }

  public static bool TryParseTime(string? text, out long unixSeconds, out int? offsetMinutes)
  {
    unixSeconds = 0;
    offsetMinutes = null;
    return text is not null && TryParseTime(System.Text.Encoding.UTF8.GetBytes(text.Trim()), out unixSeconds, out offsetMinutes);
  }

  private static bool FallbackParse(ReadOnlySpan<byte> text, out long unixSeconds, out int? offsetMinutes)
  {
    unixSeconds = 0;
    offsetMinutes = null;
    var value = System.Text.Encoding.UTF8.GetString(text).Trim();
    if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
    {
      return false;
    }

    unixSeconds = parsed.ToUnixTimeSeconds();
    var utcZone = value.EndsWith('Z') || value.EndsWith('z');
    offsetMinutes = !utcZone && HasOffset(value) ? (int)Math.Round(parsed.Offset.TotalMinutes) : null;

    return true;
  }

  private static bool HasOffset(string value)
  {
    var time = value.IndexOf('T', StringComparison.Ordinal);
    if (time < 0)
    {
      time = value.IndexOf(' ', StringComparison.Ordinal);
    }

    return time >= 0 && value.AsSpan(time).IndexOfAny('+', '-') >= 0;
  }

  private static bool Digits(ReadOnlySpan<byte> text, out int value) =>
      Utf8Parser.TryParse(text, out value, out var consumed) && consumed == text.Length && text[0] != '-' && text[0] != '+';

  /// <summary>The current value as a whole number: a JSON number, or a text of digits (the exports use both).</summary>
  public static long? Integer(ref Utf8JsonReader reader)
  {
    if (reader.TokenType == JsonTokenType.Number)
    {
      if (reader.TryGetInt64(out var whole))
      {
        return whole;
      }

      return reader.TryGetDouble(out var real) && double.IsFinite(real) && Math.Abs(real) < 9e18 ? (long)Math.Round(real) : null;
    }

    if (reader.TokenType == JsonTokenType.String)
    {
      var span = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan;
      if (Utf8Parser.TryParse(span, out long parsed, out var consumed) && consumed == span.Length)
      {
        return parsed;
      }

      return Utf8Parser.TryParse(span, out double real, out consumed) && consumed == span.Length && double.IsFinite(real) ? (long)Math.Round(real) : null;
    }

    return null;
  }

  /// <summary>The current value as a number: a JSON number, or a number written as text.</summary>
  public static double? Number(ref Utf8JsonReader reader)
  {
    if (reader.TokenType == JsonTokenType.Number)
    {
      return reader.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
    }

    if (reader.TokenType == JsonTokenType.String)
    {
      var span = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan;
      return Utf8Parser.TryParse(span, out double value, out var consumed) && consumed == span.Length && double.IsFinite(value) ? value : null;
    }

    return null;
  }

  /// <summary>A number of a JSON element: a number, or a number written as text.</summary>
  public static double? Number(JsonElement element, string name)
  {
    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
    {
      return null;
    }

    return value.ValueKind switch
    {
      JsonValueKind.Number when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
      JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) => number,
      _ => null,
    };
  }

  public static string? Text(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
          ? text
          : null;

  public static JsonElement Child(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

  /// <summary>
  /// A position written as text: "59.9123456°, 10.7654321°" (Android), "geo:59.912345,10.765432" (iOS), or
  /// "59.91, 10.76"; null for anything else or a position outside the earth.
  /// </summary>
  public static GeoPoint? Position(string? text)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      return null;
    }

    var parts = text.Replace("geo:", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("°", string.Empty, StringComparison.Ordinal)
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length != 2
        || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
        || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude)
        || !double.IsFinite(latitude) || !double.IsFinite(longitude) || Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180)
    {
      return null;
    }

    return new GeoPoint(latitude, longitude);
  }

  /// <summary>A time of a JSON element: an ISO text, or milliseconds since 1970 as a number or text.</summary>
  public static bool TryTime(JsonElement element, string name, out long unixSeconds, out int? offsetMinutes)
  {
    unixSeconds = 0;
    offsetMinutes = null;
    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
    {
      return false;
    }

    if (value.ValueKind == JsonValueKind.String && TryParseTime(value.GetString(), out unixSeconds, out offsetMinutes))
    {
      return true;
    }

    return false;
  }

  /// <summary>Milliseconds since 1970, as a number or a text, as Unix seconds; null for none or a time out of range.</summary>
  public static long? Milliseconds(JsonElement element, string name)
  {
    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
    {
      return null;
    }

    long? milliseconds = value.ValueKind switch
    {
      JsonValueKind.Number when value.TryGetInt64(out var number) => number,
      JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
      _ => null,
    };
    return milliseconds is { } ms && (long)Math.Floor(ms / 1000.0) is var seconds and >= LocationPoint.MinimumUtc and <= LocationPoint.MaximumUtc ? seconds : null;
  }

  /// <summary>Degrees × 1e7 as Google writes them; a value past the range is read as the 32-bit wrap it is (2^32 taken off or added).</summary>
  public static double? E7(long? value, bool latitude)
  {
    if (value is not { } raw)
    {
      return null;
    }

    var limit = latitude ? 900_000_000L : 1_800_000_000L;
    if (raw > limit)
    {
      raw -= 4_294_967_296L;
    }
    else if (raw < -limit)
    {
      raw += 4_294_967_296L;
    }

    return Math.Abs(raw) <= limit ? raw / 1e7 : null;
  }
}
