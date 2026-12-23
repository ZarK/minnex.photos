using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Fingerprint storage: the exact byte identity of each revision. Does not group, fuse, or choose
/// winners among files. Open-error / failed items must not be written as success records; callers
/// omit the write, and a failed read never deletes a stored fingerprint.
/// </summary>
public sealed class FingerprintRepository
{
  public static LibrarySchemaPart SchemaPart { get; } = new("fingerprints", new[]
  {
    """
    -- content_hash is exact SHA-256 as a 32-byte big-endian BLOB; content_hash_hex is display-only.
    -- fast_hash (xxHash64) stores the full 64-bit pattern as SQLite signed INTEGER via two's-complement.
    CREATE TABLE IF NOT EXISTS fingerprints (
        revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
        content_hash BLOB NOT NULL CHECK (length(content_hash) = 32),
        content_hash_hex TEXT NOT NULL CHECK (length(content_hash_hex) = 64),
        fast_hash INTEGER NOT NULL,
        hash_status TEXT NOT NULL CHECK (hash_status IN ('complete', 'partial', 'failed')),
        bytes_hashed INTEGER NOT NULL CHECK (bytes_hashed >= 0),
        trailing_zero_bytes INTEGER NOT NULL DEFAULT 0 CHECK (trailing_zero_bytes >= 0),
        hashed_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_fingerprints_content_hash ON fingerprints(content_hash, revision_id);",
    "CREATE INDEX IF NOT EXISTS idx_fingerprints_fast_hash ON fingerprints(fast_hash);",
  }, RevisionTables: new[] { "fingerprints" });

  private readonly string databasePath;
  private readonly Func<DateTimeOffset> utcNow;

  public FingerprintRepository(string databasePath, Func<DateTimeOffset>? utcNow = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public FingerprintRow ReplaceFingerprint(string revisionId, FingerprintWrite write)
  {
    ArgumentNullException.ThrowIfNull(write);
    return ReplaceFingerprints(new[] { (revisionId, write) })[0];
  }

  /// <summary>
  /// Atomically replaces the fingerprint of each revision in a single transaction. Either every
  /// write commits or none do. Duplicate revision ids are rejected before any database write begins.
  /// </summary>
  public IReadOnlyList<FingerprintRow> ReplaceFingerprints(IReadOnlyList<(string RevisionId, FingerprintWrite Write)> items)
  {
    var prepared = PrepareWrites(items);
    if (prepared.Count == 0)
    {
      return Array.Empty<FingerprintRow>();
    }

    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var rows = ReplacePrepared(command, prepared);
    transaction.Commit();
    return rows;
  }

  /// <summary>
  /// Replaces the fingerprint of each revision with the given command, inside the caller's
  /// transaction. Duplicate revision ids are rejected before any write.
  /// </summary>
  public IReadOnlyList<FingerprintRow> ReplaceFingerprints(
          SqliteCommand command,
          IReadOnlyList<(string RevisionId, FingerprintWrite Write)> items)
  {
    ArgumentNullException.ThrowIfNull(command);
    return ReplacePrepared(command, PrepareWrites(items));
  }

  public FingerprintRow? FindByRevisionId(string revisionId)
  {
    ValidateNonBlank(revisionId, nameof(revisionId));
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return Find(connection, revisionId);
  }

  /// <summary>The fingerprint of a revision on the given connection; null when it has none.</summary>
  public static FingerprintRow? Find(SqliteConnection connection, string revisionId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
                        SELECT content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, trailing_zero_bytes, hashed_at
                        FROM fingerprints
                        WHERE revision_id = $revisionId;
                        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    return new FingerprintRow(
            revisionId,
            (byte[])reader[0],
            reader.GetString(1),
            reader.GetInt64(2),
            FingerprintStorageValues.ParseHashStatus(reader.GetString(3)),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetString(6));
  }

  public IReadOnlyList<string> FindRevisionIdsByContentHash(byte[] contentHash)
  {
    FingerprintHashCodec.ValidateContentHashBlob(contentHash);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
                        SELECT revision_id
                        FROM fingerprints
                        WHERE content_hash = $contentHash AND hash_status = 'complete'
                        ORDER BY revision_id;
                        """;
    command.Parameters.Add("$contentHash", SqliteType.Blob).Value = contentHash;
    return ReadIds(command);
  }

  public IReadOnlyList<string> FindPartialRevisionIdsByContentHash(byte[] contentHash, long bytesHashed)
  {
    FingerprintHashCodec.ValidateContentHashBlob(contentHash);
    if (bytesHashed <= 0)
    {
      throw new PipelineSchedulerException(
              PipelineErrorCode.ValidationError,
              "invalid_partial_hash_boundary",
              "Partial content-hash lookup requires a positive byte boundary.");
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
                        SELECT revision_id
                        FROM fingerprints
                        WHERE content_hash = $contentHash
                                AND hash_status = 'partial'
                                AND bytes_hashed = $bytesHashed
                        ORDER BY revision_id;
                        """;
    command.Parameters.Add("$contentHash", SqliteType.Blob).Value = contentHash;
    command.Parameters.AddWithValue("$bytesHashed", bytesHashed);
    return ReadIds(command);
  }

  private static IReadOnlyList<string> ReadIds(SqliteCommand command)
  {
    var results = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      results.Add(reader.GetString(0));
    }

    return results;
  }

  private List<PreparedFingerprintWrite> PrepareWrites(IReadOnlyList<(string RevisionId, FingerprintWrite Write)> items)
  {
    ArgumentNullException.ThrowIfNull(items);
    var prepared = new List<PreparedFingerprintWrite>(items.Count);
    var seenRevisionIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (revisionId, write) in items)
    {
      ValidateNonBlank(revisionId, nameof(revisionId));
      ArgumentNullException.ThrowIfNull(write);
      if (!seenRevisionIds.Add(revisionId))
      {
        throw new PipelineSchedulerException(
                PipelineErrorCode.ValidationError,
                "duplicate_revision_id",
                $"Batch contains duplicate revision_id '{revisionId}'.");
      }

      prepared.Add(PrepareWrite(revisionId, write));
    }

    return prepared;
  }

  private static List<FingerprintRow> ReplacePrepared(SqliteCommand command, IReadOnlyList<PreparedFingerprintWrite> prepared)
  {
    var rows = new List<FingerprintRow>(prepared.Count);
    foreach (var item in prepared)
    {
      rows.Add(ReplacePrepared(command, item));
    }

    return rows;
  }

  private PreparedFingerprintWrite PrepareWrite(string revisionId, FingerprintWrite write)
  {
    FingerprintWriteValidation.Validate(write);

    var contentHash = write.ContentHash.ToArray();
    var contentHashHex = write.ContentHashHex;
    FingerprintHashCodec.ValidateContentHashBlob(contentHash);
    FingerprintHashCodec.ValidateContentHashHex(contentHashHex);
    if (!string.Equals(FingerprintHashCodec.ContentHashToHex(contentHash), contentHashHex, StringComparison.Ordinal))
    {
      throw new PipelineSchedulerException(
              PipelineErrorCode.ValidationError,
              "fingerprint_content_hash_mismatch",
              FingerprintHashCodec.FormatContentHashMismatch(contentHash, contentHashHex));
    }

    return new PreparedFingerprintWrite(revisionId, contentHash, contentHashHex, write, FormatTimestamp(utcNow()));
  }

  private static FingerprintRow ReplacePrepared(SqliteCommand command, PreparedFingerprintWrite item)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM file_copy_revisions WHERE id = $revisionId;";
    command.Parameters.AddWithValue("$revisionId", item.RevisionId);
    if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "revision_not_found", $"Revision '{item.RevisionId}' was not found.");
    }

    command.Parameters.Clear();
    command.CommandText = """
                        INSERT INTO fingerprints (
                                revision_id, content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, trailing_zero_bytes, hashed_at)
                        VALUES (
                                $revisionId, $contentHash, $contentHashHex, $fastHash, $hashStatus, $bytesHashed, $trailingZeroBytes, $hashedAt)
                        ON CONFLICT (revision_id) DO UPDATE SET
                                content_hash = excluded.content_hash,
                                content_hash_hex = excluded.content_hash_hex,
                                fast_hash = excluded.fast_hash,
                                hash_status = excluded.hash_status,
                                bytes_hashed = excluded.bytes_hashed,
                                trailing_zero_bytes = excluded.trailing_zero_bytes,
                                hashed_at = excluded.hashed_at;
                        """;
    command.Parameters.AddWithValue("$revisionId", item.RevisionId);
    command.Parameters.Add("$contentHash", SqliteType.Blob).Value = item.ContentHash;
    command.Parameters.AddWithValue("$contentHashHex", item.ContentHashHex);
    command.Parameters.AddWithValue("$fastHash", item.Write.FastHash);
    command.Parameters.AddWithValue("$hashStatus", FingerprintStorageValues.FormatHashStatus(item.Write.HashStatus));
    command.Parameters.AddWithValue("$bytesHashed", item.Write.BytesHashed);
    command.Parameters.AddWithValue("$trailingZeroBytes", item.Write.TrailingZeroBytes);
    command.Parameters.AddWithValue("$hashedAt", item.HashedAt);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    return new FingerprintRow(
            item.RevisionId,
            item.ContentHash,
            item.ContentHashHex,
            item.Write.FastHash,
            item.Write.HashStatus,
            item.Write.BytesHashed,
            item.Write.TrailingZeroBytes,
            item.HashedAt);
  }

  private sealed record PreparedFingerprintWrite(
          string RevisionId,
          byte[] ContentHash,
          string ContentHashHex,
          FingerprintWrite Write,
          string HashedAt);

  private static void ValidateNonBlank(string value, string name)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_fingerprint_value", $"{name} must be non-empty.");
    }
  }

  private static string FormatTimestamp(DateTimeOffset value) =>
          value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
