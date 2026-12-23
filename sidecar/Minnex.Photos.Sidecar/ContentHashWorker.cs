using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Minnex.Photos.Sidecar;

public sealed record ContentHashOptions(int ChunkSize = ContentHashOptions.DefaultChunkSize)
{
  public const int DefaultChunkSize = 1024 * 1024;
  public const int MaximumChunkSize = 64 * 1024 * 1024;

  public ContentHashOptions Validate()
  {
    if (ChunkSize is <= 0 or > MaximumChunkSize)
    {
      throw new ArgumentOutOfRangeException(
              nameof(ChunkSize),
              $"Fingerprint chunk size must be between 1 and {MaximumChunkSize} bytes.");
    }

    return this;
  }
}

public interface IContentReadStreamFactory
{
  Stream OpenRead(string filePath);
}

public sealed class FileContentReadStreamFactory : IContentReadStreamFactory
{
  public Stream OpenRead(string filePath) => new FileStream(
          filePath,
          FileMode.Open,
          FileAccess.Read,
          FileShare.Read,
          bufferSize: 4096,
          FileOptions.SequentialScan);
}

public enum ContentHashOutcome
{
  Complete,
  Partial,
  Failed,
}

/// <param name="TrailingZeroBytes">The zero bytes at the end of the bytes hashed, counted while hashing.</param>
public sealed record ContentHashResult(
        ContentHashOutcome Outcome,
        byte[]? ContentHash,
        string? ContentHashHex,
        long? FastHash,
        long BytesHashed,
        bool Cancelled = false,
        string? Message = null,
        long TrailingZeroBytes = 0)
{
  public static ContentHashResult Failed(string message, bool cancelled = false) =>
          new(ContentHashOutcome.Failed, null, null, null, 0, Cancelled: cancelled, Message: message);
}

/// <summary>
/// Computes byte identity from one bounded streaming read. SHA-256 and seed-zero
/// xxHash64 consume the same bytes, so partial results describe an exact prefix.
/// </summary>
public sealed class ContentHashWorker
{
  private readonly ContentHashOptions options;
  private readonly IContentReadStreamFactory streamFactory;

  public ContentHashWorker(
          ContentHashOptions? options = null,
          IContentReadStreamFactory? streamFactory = null)
  {
    this.options = (options ?? new ContentHashOptions()).Validate();
    this.streamFactory = streamFactory ?? new FileContentReadStreamFactory();
  }

  public ContentHashResult Compute(
          string filePath,
          CancellationToken cancellationToken = default,
          Func<bool>? cancellationRequested = null)
  {
    if (string.IsNullOrWhiteSpace(filePath))
    {
      throw new ArgumentException("Content hash file path must be non-empty.", nameof(filePath));
    }

    Stream stream;
    try
    {
      stream = streamFactory.OpenRead(filePath);
    }
    catch (Exception ex) when (IsReadFailure(ex))
    {
      return ContentHashResult.Failed($"Could not open '{filePath}' for content hashing: {ex.Message}");
    }

    using (stream)
    using (var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
    {
      var fastHash = new XxHash64Accumulator();
      var buffer = ArrayPool<byte>.Shared.Rent(options.ChunkSize);
      long bytesHashed = 0;
      long trailingZeros = 0;
      try
      {
        while (true)
        {
          if (IsCancellationRequested(cancellationToken, cancellationRequested))
          {
            if (bytesHashed == 0)
            {
              return ContentHashResult.Failed(
                      "Content hashing was cancelled before any bytes were read.",
                      cancelled: true);
            }

            return FinalizeResult(
                    ContentHashOutcome.Partial,
                    sha256,
                    fastHash,
                    bytesHashed,
                    trailingZeros,
                    cancelled: true,
                    $"Content hashing was cancelled after {bytesHashed} byte(s).");
          }

          int bytesRead;
          try
          {
            bytesRead = stream.Read(buffer, 0, options.ChunkSize);
          }
          catch (Exception ex) when (IsReadFailure(ex))
          {
            if (bytesHashed == 0)
            {
              return ContentHashResult.Failed($"Could not read '{filePath}' for content hashing: {ex.Message}");
            }

            return FinalizeResult(
                    ContentHashOutcome.Partial,
                    sha256,
                    fastHash,
                    bytesHashed,
                    trailingZeros,
                    cancelled: false,
                    $"Content hashing stopped at byte offset {bytesHashed} after reading {bytesHashed} byte(s): {ex.Message}");
          }

          if (bytesRead == 0)
          {
            return FinalizeResult(ContentHashOutcome.Complete, sha256, fastHash, bytesHashed, trailingZeros);
          }

          var chunk = buffer.AsSpan(0, bytesRead);
          sha256.AppendData(chunk);
          fastHash.Append(chunk);
          bytesHashed = checked(bytesHashed + bytesRead);
          var lastNonZero = chunk.LastIndexOfAnyExcept((byte)0);
          trailingZeros = lastNonZero < 0 ? trailingZeros + bytesRead : bytesRead - 1 - lastNonZero;
        }
      }
      finally
      {
        ArrayPool<byte>.Shared.Return(buffer);
      }
    }
  }

  private static bool IsCancellationRequested(CancellationToken token, Func<bool>? probe)
  {
    if (token.IsCancellationRequested)
    {
      return true;
    }

    try
    {
      return probe?.Invoke() == true;
    }
    catch (OperationCanceledException)
    {
      return true;
    }
  }

  private static bool IsReadFailure(Exception exception) =>
          exception is IOException
                  or UnauthorizedAccessException
                  or ArgumentException
                  or NotSupportedException
                  or System.Security.SecurityException;

  private static ContentHashResult FinalizeResult(
          ContentHashOutcome outcome,
          IncrementalHash sha256,
          XxHash64Accumulator fastHash,
          long bytesHashed,
          long trailingZeros,
          bool cancelled = false,
          string? message = null)
  {
    var contentHash = sha256.GetHashAndReset();
    return new ContentHashResult(
            outcome,
            contentHash,
            FingerprintHashCodec.ContentHashToHex(contentHash),
            unchecked((long)fastHash.GetCurrentHash()),
            bytesHashed,
            cancelled,
            message,
            trailingZeros);
  }
}

/// <summary>
/// Incremental xxHash64 with the canonical seed of zero. Keeping the small
/// implementation in-process pins byte identity without adding a package or
/// native runtime dependency.
/// </summary>
internal sealed class XxHash64Accumulator
{
  private const ulong Prime1 = 11400714785074694791UL;
  private const ulong Prime2 = 14029467366897019727UL;
  private const ulong Prime3 = 1609587929392839161UL;
  private const ulong Prime4 = 9650029242287828579UL;
  private const ulong Prime5 = 2870177450012600261UL;
  private readonly byte[] remainder = new byte[32];
  private ulong totalLength;
  private int remainderLength;
  private ulong v1 = unchecked(Prime1 + Prime2);
  private ulong v2 = Prime2;
  private ulong v3;
  private ulong v4 = unchecked(0UL - Prime1);

  public void Append(ReadOnlySpan<byte> bytes)
  {
    totalLength = checked(totalLength + (ulong)bytes.Length);
    if (remainderLength + bytes.Length < 32)
    {
      bytes.CopyTo(remainder.AsSpan(remainderLength));
      remainderLength += bytes.Length;
      return;
    }

    if (remainderLength > 0)
    {
      var required = 32 - remainderLength;
      bytes[..required].CopyTo(remainder.AsSpan(remainderLength));
      ProcessStripe(remainder);
      bytes = bytes[required..];
      remainderLength = 0;
    }

    while (bytes.Length >= 32)
    {
      ProcessStripe(bytes[..32]);
      bytes = bytes[32..];
    }

    bytes.CopyTo(remainder);
    remainderLength = bytes.Length;
  }

  public ulong GetCurrentHash()
  {
    var hash = totalLength >= 32
            ? RotateLeft(v1, 1) + RotateLeft(v2, 7) + RotateLeft(v3, 12) + RotateLeft(v4, 18)
            : Prime5;
    if (totalLength >= 32)
    {
      hash = MergeRound(hash, v1);
      hash = MergeRound(hash, v2);
      hash = MergeRound(hash, v3);
      hash = MergeRound(hash, v4);
    }

    hash = unchecked(hash + totalLength);
    var remaining = remainder.AsSpan(0, remainderLength);
    while (remaining.Length >= 8)
    {
      var lane = Round(0, BinaryPrimitives.ReadUInt64LittleEndian(remaining));
      hash ^= lane;
      hash = unchecked(RotateLeft(hash, 27) * Prime1 + Prime4);
      remaining = remaining[8..];
    }

    if (remaining.Length >= 4)
    {
      hash ^= unchecked((ulong)BinaryPrimitives.ReadUInt32LittleEndian(remaining) * Prime1);
      hash = unchecked(RotateLeft(hash, 23) * Prime2 + Prime3);
      remaining = remaining[4..];
    }

    foreach (var value in remaining)
    {
      hash ^= unchecked(value * Prime5);
      hash = unchecked(RotateLeft(hash, 11) * Prime1);
    }

    hash ^= hash >> 33;
    hash = unchecked(hash * Prime2);
    hash ^= hash >> 29;
    hash = unchecked(hash * Prime3);
    hash ^= hash >> 32;
    return hash;
  }

  private void ProcessStripe(ReadOnlySpan<byte> stripe)
  {
    v1 = Round(v1, BinaryPrimitives.ReadUInt64LittleEndian(stripe));
    v2 = Round(v2, BinaryPrimitives.ReadUInt64LittleEndian(stripe[8..]));
    v3 = Round(v3, BinaryPrimitives.ReadUInt64LittleEndian(stripe[16..]));
    v4 = Round(v4, BinaryPrimitives.ReadUInt64LittleEndian(stripe[24..]));
  }

  private static ulong Round(ulong accumulator, ulong lane) =>
          unchecked(RotateLeft(accumulator + lane * Prime2, 31) * Prime1);

  private static ulong MergeRound(ulong accumulator, ulong lane) =>
          unchecked((accumulator ^ Round(0, lane)) * Prime1 + Prime4);

  private static ulong RotateLeft(ulong value, int bits) =>
          (value << bits) | (value >> (64 - bits));
}
