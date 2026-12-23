using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>Kinds of identity events in a minnex item's history.</summary>
public static class MinnexItemEventKinds
{
  public const string Merged = "merged";
  public const string Split = "split";
  public const string Moved = "moved";
  public const string Changed = "changed";
  public const string Replaced = "replaced";
  public const string Damaged = "damaged";
  public const string FoundAgain = "found_again";
  public const string Missing = "missing";
  public const string DisplacedValue = "displaced_value";
}

/// <summary>Revision states and the ids of revisions.</summary>
public static class FileCopyRevisions
{
  public const string IdPrefix = "file_copy_revision_";
  public const string Pending = "pending";
  public const string Active = "active";
  public const string Superseded = "superseded";
  public const string Damaged = "damaged";
}

/// <summary>
/// The writes every identity change shares: minnex items with their counters and shown revision,
/// and history events. They run on the caller's command inside the caller's write transaction.
/// </summary>
public static class MinnexItems
{
  public const string IdPrefix = "minnex_item_";

  /// <summary>Creates the minnex item of a new file copy; the copy is its canonical copy.</summary>
  public static void Insert(SqliteCommand command, string minnexItemId, string canonicalFileCopyId, string? shownRevisionId, string displayName, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO minnex_items (id, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at)
        VALUES ($id, $canonicalFileCopyId, $shownRevisionId, $displayName, $now, $now);
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$canonicalFileCopyId", canonicalFileCopyId);
    command.Parameters.AddWithValue("$shownRevisionId", (object?)shownRevisionId ?? DBNull.Value);
    command.Parameters.AddWithValue("$displayName", displayName);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>Writes one history event of a minnex item.</summary>
  public static void AddEvent(SqliteCommand command, string minnexItemId, string? fileCopyId, string kind, object? detail, string at)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO minnex_item_events (minnex_item_id, file_copy_id, kind, detail, at)
        VALUES ($minnexItemId, $fileCopyId, $kind, $detail, $at);
        """;
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    command.Parameters.AddWithValue("$fileCopyId", (object?)fileCopyId ?? DBNull.Value);
    command.Parameters.AddWithValue("$kind", kind);
    command.Parameters.AddWithValue("$detail", detail is null ? DBNull.Value : JsonSerializer.Serialize(detail));
    command.Parameters.AddWithValue("$at", at);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// Recomputes what a minnex item derives from its file copies: the file copy count, whether all
  /// of them are missing or replaced, and the revision it shows:
  /// the canonical copy's active revision while that copy is present and not damaged, else the
  /// oldest present copy that is not damaged, else the revision it showed last while one of its
  /// file copies still has it, else the active revision of its canonical copy, then of its oldest
  /// file copy that has one, and only with none of those the revision it showed last. A file that joined
  /// a photo by its bytes never had its own previews made: when it becomes the file shown, the
  /// previews of a file of the same bytes in the minnex item, the one shown before first, move to it
  /// with that file's picture hash, as the pixels are the same. A minnex item left with no such
  /// file shows a revision without previews until its pixel products are made again. The aspect
  /// ratio follows a new shown revision that has tiers.
  /// </summary>
  public static void Refresh(SqliteCommand command, string minnexItemId, string now)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT canonical_file_copy_id, shown_revision_id FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    string canonical;
    string? previous;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        command.Parameters.Clear();
        return;
      }

      canonical = reader.GetString(0);
      previous = reader.IsDBNull(1) ? null : reader.GetString(1);
    }

    command.CommandText = """
        SELECT c.active_revision_id
        FROM file_copies AS c
        WHERE c.minnex_item_id = $id AND c.state = 'present' AND c.active_revision_id IS NOT NULL
          AND NOT EXISTS (
              SELECT 1 FROM file_copy_revisions AS newest
              WHERE newest.file_copy_id = c.id AND newest.state = 'damaged'
                AND newest.seq = (SELECT MAX(r.seq) FROM file_copy_revisions AS r WHERE r.file_copy_id = c.id))
        ORDER BY c.id = $canonical DESC, c.first_seen_at, c.id
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$canonical", canonical);
    var shown = command.ExecuteScalar() as string;
    if (shown is null)
    {
      command.CommandText = """
          SELECT COALESCE(
              (SELECT r.id FROM file_copy_revisions AS r JOIN file_copies AS c ON c.id = r.file_copy_id WHERE r.id = $previous AND c.minnex_item_id = $id),
              (SELECT active_revision_id FROM file_copies WHERE minnex_item_id = $id AND active_revision_id IS NOT NULL ORDER BY id = $canonical DESC, first_seen_at, id LIMIT 1));
          """;
      command.Parameters.AddWithValue("$previous", (object?)previous ?? DBNull.Value);
      shown = command.ExecuteScalar() as string;
    }

    command.Parameters.Clear();
    if (shown is not null && shown != previous)
    {
      MovePreviewsOfSameBytes(command, minnexItemId, shown, previous);
    }

    command.CommandText = """
        UPDATE minnex_items
        SET file_copy_count = MAX(1, (SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id)),
            all_copies_missing = CASE WHEN EXISTS (SELECT 1 FROM file_copies WHERE minnex_item_id = $id AND state = 'present') THEN 0 ELSE 1 END,
            shown_revision_id = $shown,
            aspect_ratio = CASE WHEN $shownChanged = 1
                THEN COALESCE(
                    (SELECT CAST(width AS REAL) / height FROM thumbnail_artifacts WHERE revision_id = $shown AND size_tier = 'large'),
                    (SELECT CAST(width AS REAL) / height FROM thumbnail_artifacts WHERE revision_id = $shown AND size_tier = 'medium'),
                    aspect_ratio)
                ELSE aspect_ratio END,
            updated_at = $now
        WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$shown", (object?)(shown ?? previous) ?? DBNull.Value);
    command.Parameters.AddWithValue("$shownChanged", shown is not null && shown != previous ? 1 : 0);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// Gives the newly shown revision of a minnex item the previews of a file of the same bytes in it when it has none of
  /// its own: the revision shown before when it is one, else the first found. The tiers it lacks move to it under its
  /// own ids, and the picture hash is copied, so the shown revision has current tiers without a decode.
  /// </summary>
  private static void MovePreviewsOfSameBytes(SqliteCommand command, string minnexItemId, string shown, string? previous)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM thumbnail_artifacts WHERE revision_id = $shown AND size_tier <> 'display');";
    command.Parameters.AddWithValue("$shown", shown);
    var hasPreviews = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    command.Parameters.Clear();
    if (hasPreviews)
    {
      return;
    }

    // The revision shown before first: one read, where the file copies of a photo with many copies of its bytes are many.
    command.CommandText = """
        SELECT g.revision_id
        FROM fingerprints AS f
        JOIN fingerprints AS g ON g.revision_id = $previous AND g.content_hash = f.content_hash AND g.hash_status = 'complete'
        WHERE f.revision_id = $shown AND f.hash_status = 'complete'
          AND EXISTS (SELECT 1 FROM file_copies WHERE active_revision_id = g.revision_id AND minnex_item_id = $id)
          AND EXISTS (SELECT 1 FROM thumbnail_artifacts WHERE revision_id = g.revision_id AND size_tier <> 'display')
        UNION ALL
        SELECT * FROM (
            SELECT g.revision_id
            FROM fingerprints AS f
            JOIN file_copies AS c ON c.minnex_item_id = $id AND c.active_revision_id IS NOT NULL AND c.active_revision_id <> $shown
            JOIN fingerprints AS g ON g.revision_id = c.active_revision_id AND g.content_hash = f.content_hash AND g.hash_status = 'complete'
            WHERE f.revision_id = $shown AND f.hash_status = 'complete'
              AND EXISTS (SELECT 1 FROM thumbnail_artifacts WHERE revision_id = g.revision_id AND size_tier <> 'display')
            ORDER BY c.first_seen_at, c.id)
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$shown", shown);
    command.Parameters.AddWithValue("$previous", (object?)previous ?? DBNull.Value);
    var donor = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    if (donor is null)
    {
      return;
    }

    command.CommandText = """
        UPDATE thumbnail_artifacts SET revision_id = $shown, id = $shown || '_' || size_tier
        WHERE revision_id = $donor AND size_tier NOT IN (SELECT size_tier FROM thumbnail_artifacts WHERE revision_id = $shown);
        INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, decode_path, artifact_class, source_size, source_mtime, hashed_at)
        SELECT $shown, dhash, phash, hash_version, decode_path, artifact_class, source_size, source_mtime, hashed_at
        FROM perceptual_hashes WHERE revision_id = $donor
        ON CONFLICT (revision_id) DO NOTHING;
        """;
    command.Parameters.AddWithValue("$shown", shown);
    command.Parameters.AddWithValue("$donor", donor);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The minnex item an id names: itself, or the minnex item an alias resolves to; null when neither exists.</summary>
  public static string? ResolveId(SqliteConnection connection, string minnexItemId, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT id FROM minnex_items WHERE id = $id
        UNION ALL
        SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() as string;
  }

  internal static string FormatTimestamp(DateTimeOffset value) =>
      value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
