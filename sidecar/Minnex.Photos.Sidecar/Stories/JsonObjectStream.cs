using System.Text.Json;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Reads the objects of one JSON array from a stream one at a time, so a file of any size is never held whole:
/// the array at the top level, or the array value of one top-level property, or of that property of each object of
/// a top-level array (<c>[{"list": [...]}, ...]</c>). Every other value is passed over token by token without being
/// taken in, and the stream is not read past the end of the array.
/// </summary>
internal sealed class JsonObjectStream
{
  private const int FirstBufferBytes = 64 * 1024;

  private readonly Stream stream;
  private readonly string? property;
  private byte[] buffer = new byte[FirstBufferBytes];
  private int start;
  private int end;
  private bool finalBlock;
  private bool started;
  private JsonReaderState state;
  private Phase phase = Phase.Seeking;
  private bool rootArray;

  /// <param name="property">The top-level property whose value is the array; null for an array at the top level.</param>
  public JsonObjectStream(Stream stream, string? property)
  {
    ArgumentNullException.ThrowIfNull(stream);
    this.stream = stream;
    this.property = property;
    state = new JsonReaderState(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
  }

  private enum Phase
  {
    Seeking,
    PropertyFound,
    InArray,
    Done,
  }

  private enum Step
  {
    Found,
    NeedMore,
    Done,
  }

  /// <summary>The next object of the array; null after its last one, or when the file has no such array.</summary>
  public JsonDocument? Next()
  {
    if (!started)
    {
      started = true;
      do
      {
        Fill();
      }
      while (end - start < 3 && !finalBlock);

      if (end - start >= 3 && buffer[start] == 0xEF && buffer[start + 1] == 0xBB && buffer[start + 2] == 0xBF)
      {
        start += 3;
      }
    }

    while (phase != Phase.Done)
    {
      var reader = new Utf8JsonReader(buffer.AsSpan(start, end - start), finalBlock, state);
      var step = Advance(ref reader, out var document, out var consumed, out var resumeState);
      start += consumed;
      state = resumeState;
      switch (step)
      {
        case Step.Found:
          return document;
        case Step.Done:
          phase = Phase.Done;
          return null;
        default:
          if (finalBlock)
          {
            throw new JsonException("The JSON ends before its array does.");
          }

          Fill();
          break;
      }
    }

    return null;
  }

  /// <summary>
  /// Reads on from the saved state. On <see cref="Step.NeedMore"/> the consumed count and state are those of the last
  /// point the next attempt can start from: before an object that is not complete in the buffer yet.
  /// </summary>
  private Step Advance(ref Utf8JsonReader reader, out JsonDocument? document, out int consumed, out JsonReaderState resumeState)
  {
    document = null;
    while (true)
    {
      var before = (int)reader.BytesConsumed;
      var beforeState = reader.CurrentState;
      if (!reader.Read())
      {
        consumed = before;
        resumeState = beforeState;
        return Step.NeedMore;
      }

      switch (phase)
      {
        case Phase.Seeking when property is null:
          if (reader.TokenType != JsonTokenType.StartArray)
          {
            consumed = (int)reader.BytesConsumed;
            resumeState = reader.CurrentState;
            return Step.Done;
          }

          phase = Phase.InArray;
          break;

        case Phase.Seeking:
          // The root is an object, or an array of objects; its end without the property ends the search.
          if (reader.CurrentDepth == 0 && reader.TokenType == JsonTokenType.StartArray && !rootArray)
          {
            rootArray = true;
            break;
          }

          if (reader.CurrentDepth == 0 && reader.TokenType != JsonTokenType.StartObject)
          {
            consumed = (int)reader.BytesConsumed;
            resumeState = reader.CurrentState;
            return Step.Done;
          }

          if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == (rootArray ? 2 : 1) && reader.ValueTextEquals(property))
          {
            phase = Phase.PropertyFound;
          }

          break;

        case Phase.PropertyFound:
          if (reader.TokenType != JsonTokenType.StartArray)
          {
            consumed = (int)reader.BytesConsumed;
            resumeState = reader.CurrentState;
            return Step.Done;
          }

          phase = Phase.InArray;
          break;

        case Phase.InArray:
          if (reader.TokenType == JsonTokenType.EndArray)
          {
            if (rootArray && property is not null)
            {
              // The next object of the top-level array may hold the property again.
              phase = Phase.Seeking;
              break;
            }

            consumed = (int)reader.BytesConsumed;
            resumeState = reader.CurrentState;
            return Step.Done;
          }

          if (reader.TokenType != JsonTokenType.StartObject)
          {
            if (!reader.TrySkip())
            {
              consumed = before;
              resumeState = beforeState;
              return Step.NeedMore;
            }

            break;
          }

          if (!JsonDocument.TryParseValue(ref reader, out document))
          {
            consumed = before;
            resumeState = beforeState;
            return Step.NeedMore;
          }

          consumed = (int)reader.BytesConsumed;
          resumeState = reader.CurrentState;
          return Step.Found;
      }
    }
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
