using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Text vectors computed once per model and prompt list, kept as files. The key is a SHA-256 over
/// the model id, its pinned revision and every prompt text in order, so a changed vocabulary,
/// template or model makes a new file instead of reading stale vectors. A file that is short,
/// damaged or of another key is computed again. Writes go to a temporary file first and replace the
/// target in one move, so concurrent builders never read half a file. The vectors depend only on
/// the model and the prompts, so one cache serves every library on the machine.
/// </summary>
public sealed class TextVectorCache
{
  private const uint Magic = 0x4D585456; // "MXTV"
  private const int FormatVersion = 1;
  private const int HeaderBytes = 4 + 4 + 32 + 4 + 4;

  private readonly string directory;

  public TextVectorCache(string directory)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(directory);
    this.directory = directory;
  }

  /// <summary>
  /// The machine's text vectors: "text-vectors" in the cache folder of Minnex Photos (<see cref="LibraryLocation.CacheFolder"/>),
  /// or in <paramref name="cacheFolder"/>.
  /// </summary>
  public static string ResolveDirectory(string? cacheFolder = null) =>
      Path.Combine(cacheFolder ?? LibraryLocation.CacheFolder, "text-vectors");

  /// <summary>The key of <paramref name="texts"/> under <paramref name="model"/>'s id and pinned revision.</summary>
  public static string KeyOf(ImageTextModel model, IReadOnlyList<string> texts)
  {
    ArgumentNullException.ThrowIfNull(model);
    return KeyOf(model.Revision is null ? model.Id : $"{model.Id}@{model.Revision}", texts);
  }

  public static string KeyOf(string modelId, IReadOnlyList<string> texts)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    hash.AppendData(Encoding.UTF8.GetBytes(modelId));
    foreach (var text in texts)
    {
      hash.AppendData([0]);
      hash.AppendData(Encoding.UTF8.GetBytes(text));
    }

    return Convert.ToHexStringLower(hash.GetHashAndReset());
  }

  /// <summary>
  /// The vectors of <paramref name="texts"/> from the cache, or from the encoder when the cache has
  /// none; <paramref name="kind"/> only names the file.
  /// </summary>
  public async Task<VectorMatrix> GetOrEmbedAsync(IImageTextEncoder encoder, string kind, IReadOnlyList<string> texts, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(encoder);
    ArgumentNullException.ThrowIfNull(texts);
    var model = encoder.Model.Validate();
    var key = KeyOf(model, texts);
    var path = Path.Combine(directory, $"{Sanitize(kind)}-{key[..16]}.vec");
    var cached = TryRead(path, key, texts.Count, model.Dimension);
    if (cached is not null)
    {
      return cached;
    }

    var matrix = await EmbedAsync(encoder, texts, cancellationToken).ConfigureAwait(false);
    Write(path, key, matrix);
    return matrix;
  }

  public static async Task<VectorMatrix> EmbedAsync(IImageTextEncoder encoder, IReadOnlyList<string> texts, CancellationToken cancellationToken)
  {
    var dimension = encoder.Model.Dimension;
    var vectors = await encoder.EmbedAsync(texts, cancellationToken).ConfigureAwait(false);
    if (vectors.Count != texts.Count)
    {
      throw new InvalidOperationException($"The text encoder returned {vectors.Count} vectors for {texts.Count} texts.");
    }

    var values = new float[checked(texts.Count * dimension)];
    for (var row = 0; row < vectors.Count; row++)
    {
      var vector = vectors[row];
      if (vector.Length != dimension || vector.Any(value => !float.IsFinite(value)))
      {
        throw new InvalidOperationException($"The text encoder returned a vector of {vector.Length} values or a non-finite value for text {row}; the model dimension is {dimension}.");
      }

      var target = values.AsSpan(row * dimension, dimension);
      vector.CopyTo(target);
      ImageEmbeddingMath.NormalizeInPlace(target);
    }

    return new VectorMatrix(values, texts.Count, dimension);
  }

  private static VectorMatrix? TryRead(string path, string key, int rows, int dimension)
  {
    // Vectors are stored little-endian as the processor holds them; other processors compute them again.
    if (!BitConverter.IsLittleEndian || !File.Exists(path))
    {
      return null;
    }

    try
    {
      var bytes = File.ReadAllBytes(path);
      if (bytes.Length != HeaderBytes + ((long)rows * dimension * sizeof(float))
              || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic
              || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) != FormatVersion
              || !bytes.AsSpan(8, 32).SequenceEqual(Convert.FromHexString(key))
              || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(40)) != rows
              || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(44)) != dimension)
      {
        return null;
      }

      var values = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(HeaderBytes)).ToArray();
      return values.All(float.IsFinite) ? new VectorMatrix(values, rows, dimension) : null;
    }
    catch (IOException)
    {
      return null;
    }
  }

  private void Write(string path, string key, VectorMatrix matrix)
  {
    Directory.CreateDirectory(directory);
    var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
    try
    {
      using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        Span<byte> header = stackalloc byte[HeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], FormatVersion);
        Convert.FromHexString(key).CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], matrix.Rows);
        BinaryPrimitives.WriteInt32LittleEndian(header[44..], matrix.Dimension);
        stream.Write(header);
        stream.Write(MemoryMarshal.AsBytes(matrix.Values.AsSpan()));
      }

      File.Move(temporary, path, overwrite: true);
    }
    catch (IOException)
    {
      // The cache is an optimisation: a failed write leaves the vectors to be computed again next time.
      TryDelete(temporary);
    }
    catch (UnauthorizedAccessException)
    {
      TryDelete(temporary);
    }
  }

  private static void TryDelete(string path)
  {
    try
    {
      File.Delete(path);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
  }

  private static string Sanitize(string kind) =>
          string.Concat(kind.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '_'));
}
