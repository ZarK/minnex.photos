using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A minnex item's stored copy-detection descriptor: the int8 vector of the tier it read, or why the read failed.</summary>
internal sealed record StoredCopyDescriptor(
    string MinnexItemId,
    string State,
    string ModelId,
    int Dimension,
    sbyte[]? Descriptor,
    string? Problem,
    string SourceRevisionId,
    string SourceTier,
    string? SourceTierSha256,
    int StageVersion,
    string ReadAt)
{
  public bool IsRead => State == CopyDescriptorStore.ReadState;
}

/// <summary>
/// Schema and SQLite access for <c>copy_descriptors</c>: one int8 copy-detection descriptor per minnex item for the
/// revision it shows. Writes skip minnex items that no longer exist, such as an item retired by a merge while its tier
/// was read.
/// </summary>
internal static class CopyDescriptorStore
{
  public const string ReadState = "read";
  public const string FailedState = "failed";

  public static LibrarySchemaPart SchemaPart { get; } = new("copy_descriptors", new[]
  {
    """
    -- The int8 copy-detection descriptor of the revision a minnex item shows.
    CREATE TABLE IF NOT EXISTS copy_descriptors (
            id INTEGER PRIMARY KEY,
            minnex_item_id TEXT NOT NULL UNIQUE REFERENCES minnex_items(id) ON DELETE CASCADE,
            state TEXT NOT NULL CHECK (state IN ('read', 'failed')),
            model_id TEXT NOT NULL,
            dimension INTEGER NOT NULL CHECK (dimension > 0),
            descriptor BLOB CHECK (descriptor IS NULL OR length(descriptor) = dimension),
            problem TEXT,                                 -- Why a failed read has no descriptor
            source_revision_id TEXT NOT NULL,             -- The revision whose tier was read; not a reference
            source_tier TEXT NOT NULL,
            source_tier_sha256 TEXT CHECK (source_tier_sha256 IS NULL OR length(source_tier_sha256) = 64),
            stage_version INTEGER NOT NULL CHECK (stage_version >= 1),
            read_at TEXT NOT NULL,
            CHECK ((state = 'read') = (descriptor IS NOT NULL))
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_copy_descriptors_model ON copy_descriptors(model_id, state);",
  });

  public static StoredCopyDescriptor? Find(SqliteConnection connection, string minnexItemId, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(minnexItemId);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT minnex_item_id, state, model_id, dimension, descriptor, problem, source_revision_id, source_tier, source_tier_sha256, stage_version, read_at
        FROM copy_descriptors
        WHERE minnex_item_id = $minnexItemId;
        """;
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    return new StoredCopyDescriptor(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetInt32(3),
        reader.IsDBNull(4) ? null : ToSignedBytes((byte[])reader.GetValue(4)),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetString(6),
        reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.GetInt32(9),
        reader.GetString(10));
  }

  public static void Write(SqliteCommand command, StoredCopyDescriptor row)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(row);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO copy_descriptors (minnex_item_id, state, model_id, dimension, descriptor, problem, source_revision_id, source_tier, source_tier_sha256, stage_version, read_at)
        SELECT $minnexItemId, $state, $modelId, $dimension, $descriptor, $problem, $sourceRevisionId, $sourceTier, $sourceTierSha256, $stageVersion, $readAt
        WHERE EXISTS (SELECT 1 FROM minnex_items WHERE id = $minnexItemId)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            state = excluded.state,
            model_id = excluded.model_id,
            dimension = excluded.dimension,
            descriptor = excluded.descriptor,
            problem = excluded.problem,
            source_revision_id = excluded.source_revision_id,
            source_tier = excluded.source_tier,
            source_tier_sha256 = excluded.source_tier_sha256,
            stage_version = excluded.stage_version,
            read_at = excluded.read_at;
        """;
    command.Parameters.AddWithValue("$minnexItemId", row.MinnexItemId);
    command.Parameters.AddWithValue("$state", row.State);
    command.Parameters.AddWithValue("$modelId", row.ModelId);
    command.Parameters.AddWithValue("$dimension", row.Dimension);
    command.Parameters.Add("$descriptor", SqliteType.Blob).Value = row.Descriptor is null ? DBNull.Value : ToBytes(row.Descriptor);
    command.Parameters.AddWithValue("$problem", (object?)row.Problem ?? DBNull.Value);
    command.Parameters.AddWithValue("$sourceRevisionId", row.SourceRevisionId);
    command.Parameters.AddWithValue("$sourceTier", row.SourceTier);
    command.Parameters.AddWithValue("$sourceTierSha256", (object?)row.SourceTierSha256 ?? DBNull.Value);
    command.Parameters.AddWithValue("$stageVersion", row.StageVersion);
    command.Parameters.AddWithValue("$readAt", row.ReadAt);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  private static byte[] ToBytes(sbyte[] values) => MemoryMarshal.Cast<sbyte, byte>(values.AsSpan()).ToArray();

  private static sbyte[] ToSignedBytes(byte[] values) => MemoryMarshal.Cast<byte, sbyte>(values.AsSpan()).ToArray();
}
