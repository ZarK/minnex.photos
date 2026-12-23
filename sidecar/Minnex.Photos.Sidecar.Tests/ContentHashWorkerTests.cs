using System.Security.Cryptography;
using Minnex.Photos.Sidecar;

internal static class ContentHashWorkerTests
{
  public static void Run()
  {
    UsesOneMebibyteDefaultAndRejectsUnboundedChunks();
    ComputesKnownEmptyAndCorpusVectors();
    ReadsLargeSourcesInFixedBoundedChunks();
    HashesTenThousandBoundedStreams();
    IdenticalBytesMatchAndLastByteChangesIdentity();
    PreservesPartialHashesForReadFailures();
    PreservesPartialHashesWhenCancelledBetweenChunks();
    CancellingBeforeTheFirstChunkCreatesNoHashIdentity();
    FailsOpenErrorsWithoutHashShapedOutput();
    LeavesSourceBytesAndFileLifetimeUntouched();
  }

  private static void UsesOneMebibyteDefaultAndRejectsUnboundedChunks()
  {
    Require(new ContentHashOptions().ChunkSize == 1024 * 1024, "Content hashing should default to one MiB chunks.");
    RequireThrows<ArgumentOutOfRangeException>(
            () => new ContentHashOptions(0).Validate(),
            "Zero-byte fingerprint chunks must be rejected.");
    RequireThrows<ArgumentOutOfRangeException>(
            () => new ContentHashOptions(ContentHashOptions.MaximumChunkSize + 1).Validate(),
            "Fingerprint chunks above the explicit memory bound must be rejected.");
  }

  private static void ComputesKnownEmptyAndCorpusVectors()
  {
    var empty = new ContentHashWorker(
            new ContentHashOptions(7),
            new DelegateStreamFactory(_ => new MemoryStream(Array.Empty<byte>(), writable: false)))
            .Compute("empty.bin");
    Require(empty.Outcome == ContentHashOutcome.Complete, "An empty readable file should hash completely.");
    Require(empty.BytesHashed == 0, "An empty file should record zero bytes hashed.");
    Require(empty.ContentHashHex == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "SHA-256 empty-vector serialization should be canonical lowercase hex.");
    Require(unchecked((ulong)empty.FastHash!.Value) == 0xef46db3751d8e999UL, "xxHash64 should use the canonical seed-zero empty vector.");

    var repositoryRoot = FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory);
    var corpusPath = Path.Combine(repositoryRoot, "testdata", "corpora", "standard", "photos", "coco_2017", "val2017", "000000540502.jpg");
    Require(File.Exists(corpusPath), $"Expected materialized corpus file at '{corpusPath}'.");
    var corpus = new ContentHashWorker(new ContentHashOptions(4096)).Compute(corpusPath);
    Require(corpus.ContentHashHex == FingerprintRepositoryTestSupport.StandardContentHashHex, "The real corpus JPEG should match its pinned SHA-256 manifest value.");
    Require(corpus.FastHash == FingerprintRepositoryTestSupport.StandardFastHashSigned, "The real corpus JPEG should match its pinned xxHash64 value.");
    Require(corpus.BytesHashed == FingerprintRepositoryTestSupport.StandardBytesHashed, "The real corpus JPEG should record its exact byte length.");
  }

  private static void ReadsLargeSourcesInFixedBoundedChunks()
  {
    const int chunkSize = 256 * 1024;
    var stream = new GeneratedStream(101L * 1024 * 1024 + 17);
    var result = new ContentHashWorker(
            new ContentHashOptions(chunkSize),
            new DelegateStreamFactory(_ => stream))
            .Compute("large.bin");
    Require(result.Outcome == ContentHashOutcome.Complete, "A source larger than 100 MiB should hash completely.");
    Require(result.BytesHashed == stream.Length, "Large-source hashing should process every byte.");
    Require(stream.MaximumReadRequest == chunkSize, "Large-source hashing must never request more than the configured chunk buffer.");
    Require(stream.ReadCount > 100, "The large source should be streamed across many bounded reads instead of loaded at once.");
  }

  private static void IdenticalBytesMatchAndLastByteChangesIdentity()
  {
    var original = Enumerable.Range(0, 8193).Select(index => (byte)(index * 31)).ToArray();
    var changed = original.ToArray();
    changed[^1] ^= 0x01;
    var worker = new ContentHashWorker(new ContentHashOptions(257));
    var firstPath = WriteTempFile(original);
    var copyPath = WriteTempFile(original);
    var changedPath = WriteTempFile(changed);
    try
    {
      var first = worker.Compute(firstPath);
      var copy = worker.Compute(copyPath);
      var different = worker.Compute(changedPath);
      Require(first.ContentHash!.SequenceEqual(copy.ContentHash!), "Byte-identical files should share SHA-256 identity.");
      Require(first.FastHash == copy.FastHash, "Byte-identical files should share fast-hash identity.");
      Require(!first.ContentHash.SequenceEqual(different.ContentHash!), "Changing only the last byte should change SHA-256 identity.");
      Require(first.FastHash != different.FastHash, "Changing only the last byte should change fast-hash identity.");
    }
    finally
    {
      File.Delete(firstPath);
      File.Delete(copyPath);
      File.Delete(changedPath);
    }
  }

  private static void HashesTenThousandBoundedStreams()
  {
    var factory = new DelegateStreamFactory(path =>
    {
      var value = int.Parse(Path.GetFileNameWithoutExtension(path), System.Globalization.CultureInfo.InvariantCulture);
      var bytes = new byte[64];
      BitConverter.TryWriteBytes(bytes, value);
      return new MemoryStream(bytes, writable: false);
    });
    var worker = new ContentHashWorker(new ContentHashOptions(16), factory);
    string? firstHash = null;
    string? lastHash = null;
    for (var index = 0; index < 10_000; index++)
    {
      var result = worker.Compute($"{index}.bin");
      Require(result.Outcome == ContentHashOutcome.Complete && result.BytesHashed == 64, "Each focused scale item should complete through bounded reads.");
      firstHash ??= result.ContentHashHex;
      lastHash = result.ContentHashHex;
    }

    Require(firstHash != lastHash, "The focused 10k stream set should retain per-item byte identity.");
  }

  private static void PreservesPartialHashesForReadFailures()
  {
    var bytes = Enumerable.Range(0, 128).Select(index => (byte)index).ToArray();
    var stream = new FailAfterReadStream(bytes, successfulBytes: 37);
    var result = new ContentHashWorker(
            new ContentHashOptions(64),
            new DelegateStreamFactory(_ => stream))
            .Compute("unstable.bin");
    var expectedHash = Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, 37))).ToLowerInvariant();
    Require(result.Outcome == ContentHashOutcome.Partial, "A mid-stream read fault should preserve a partial hash.");
    Require(result.BytesHashed == 37, "A partial hash should record the exact readable prefix length.");
    Require(result.ContentHashHex == expectedHash, "A partial SHA-256 should describe exactly the readable prefix.");
    Require(result.Message?.Contains("offset 37", StringComparison.Ordinal) == true, "Partial-read diagnostics should include the byte offset.");
  }

  private static void PreservesPartialHashesWhenCancelledBetweenChunks()
  {
    var cancellation = new CancellationTokenSource();
    var stream = new CancelAfterReadStream(new byte[100], cancellation);
    var result = new ContentHashWorker(
            new ContentHashOptions(32),
            new DelegateStreamFactory(_ => stream))
            .Compute("cancel.bin", cancellation.Token);
    Require(result.Outcome == ContentHashOutcome.Partial && result.Cancelled, "Cancellation between chunks should return a distinct partial result.");
    Require(result.BytesHashed == 32, "Cancellation should retain the chunk processed before the cancellation observation.");
  }

  private static void CancellingBeforeTheFirstChunkCreatesNoHashIdentity()
  {
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    var result = new ContentHashWorker(
            new ContentHashOptions(32),
            new DelegateStreamFactory(_ => new MemoryStream(new byte[100], writable: false)))
            .Compute("cancel-before-read.bin", cancellation.Token);

    Require(result.Outcome == ContentHashOutcome.Failed && result.Cancelled, "Cancellation before the first chunk should return a cancelled failure rather than a zero-byte partial hash.");
    Require(result.BytesHashed == 0, "Cancellation before reading should record that no bytes were hashed.");
    Require(result.ContentHash is null && result.ContentHashHex is null && result.FastHash is null, "Cancellation before reading must not create hash-shaped identity.");
  }

  private static void FailsOpenErrorsWithoutHashShapedOutput()
  {
    var result = new ContentHashWorker(
            streamFactory: new DelegateStreamFactory(_ => throw new UnauthorizedAccessException("permission denied")))
            .Compute("private.bin");
    Require(result.Outcome == ContentHashOutcome.Failed, "Open errors should fail content hashing.");
    Require(result.ContentHash is null && result.ContentHashHex is null && result.FastHash is null, "Open errors must not return malformed success-shaped hash values.");
    Require(result.Message?.Contains("permission denied", StringComparison.Ordinal) == true, "Open errors should retain the actionable filesystem reason.");
  }

  private static void LeavesSourceBytesAndFileLifetimeUntouched()
  {
    var bytes = new byte[] { 0x10, 0x20, 0x30, 0x40 };
    var path = WriteTempFile(bytes);
    var modifiedAt = File.GetLastWriteTimeUtc(path);
    try
    {
      var result = new ContentHashWorker(new ContentHashOptions(2)).Compute(path);
      Require(result.Outcome == ContentHashOutcome.Complete, "The source should hash successfully.");
      Require(File.ReadAllBytes(path).SequenceEqual(bytes), "Content hashing must not modify source bytes.");
      Require(File.GetLastWriteTimeUtc(path) == modifiedAt, "Content hashing must not modify source timestamps.");
      using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      Require(exclusive.Length == bytes.Length, "The source stream should be disposed when hashing returns.");
    }
    finally
    {
      File.Delete(path);
    }
  }

  private static string WriteTempFile(byte[] bytes)
  {
    var path = Path.Combine(Path.GetTempPath(), $"minnex-content-hash-{Guid.NewGuid():N}.bin");
    File.WriteAllBytes(path, bytes);
    return path;
  }

  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  private static TException RequireThrows<TException>(Action action, string message) where TException : Exception =>
          FingerprintRepositoryTestSupport.RequireThrows<TException>(action, message);

  private sealed class DelegateStreamFactory(Func<string, Stream> open) : IContentReadStreamFactory
  {
    public Stream OpenRead(string filePath) => open(filePath);
  }

  private sealed class FailAfterReadStream(byte[] bytes, int successfulBytes) : MemoryStream(bytes, writable: false)
  {
    private bool completedSuccessfulRead;

    public override int Read(byte[] buffer, int offset, int count)
    {
      if (completedSuccessfulRead)
      {
        throw new IOException("simulated network read failure");
      }

      completedSuccessfulRead = true;
      return base.Read(buffer, offset, Math.Min(count, successfulBytes));
    }
  }

  private sealed class CancelAfterReadStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes, writable: false)
  {
    public override int Read(byte[] buffer, int offset, int count)
    {
      var bytesRead = base.Read(buffer, offset, count);
      cancellation.Cancel();
      return bytesRead;
    }
  }

  private sealed class GeneratedStream(long length) : Stream
  {
    private long position;

    public int MaximumReadRequest { get; private set; }

    public int ReadCount { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
      get => position;
      set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
      MaximumReadRequest = Math.Max(MaximumReadRequest, count);
      ReadCount++;
      var remaining = length - position;
      if (remaining <= 0)
      {
        return 0;
      }

      var read = (int)Math.Min(count, remaining);
      for (var index = 0; index < read; index++)
      {
        buffer[offset + index] = (byte)((position + index) * 17);
      }
      position += read;
      return read;
    }

    public override void Flush() => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  }
}
