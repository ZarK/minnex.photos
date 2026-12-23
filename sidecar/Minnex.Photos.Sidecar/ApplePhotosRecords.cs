using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What Apple Photos knows about one revision's photo, as an export with osxphotos recorded it
/// (<see cref="OsxPhotosJson"/>): kept per revision, next to the evidence it came from, with the columns the
/// library asks about and the whole record (without the exporter's paths) for everything else. The views read it
/// through the minnex item's active file copies; every row says it comes from Apple Photos through osxphotos.
/// </summary>
internal static class ApplePhotosRecords
{
  public const string Table = "apple_photos_records";

  /// <summary>Where the values of a record come from, as every view names it.</summary>
  public const string Source = "Apple Photos";

  public static LibrarySchemaPart SchemaPart { get; } = new("apple-photos-records", new[]
  {
    """
    -- The osxphotos record of one revision: Apple Photos' own uuid and original file name, whether the photo is hidden there,
    -- the burst it belongs to (burst_id is the first uuid of the burst; burst_picked says the person picked this frame, and
    -- burst_default_pick that Apple Photos did), favourite, and the whole record as JSON.
    CREATE TABLE IF NOT EXISTS apple_photos_records (
            revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
            apple_uuid TEXT NOT NULL,
            original_filename TEXT,
            hidden INTEGER NOT NULL CHECK (hidden IN (0, 1)),
            burst_id TEXT,
            burst_picked INTEGER NOT NULL CHECK (burst_picked IN (0, 1)),
            burst_default_pick INTEGER NOT NULL CHECK (burst_default_pick IN (0, 1)),
            favorite INTEGER NOT NULL CHECK (favorite IN (0, 1)),
            record TEXT NOT NULL CHECK (json_valid(record))
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_apple_photos_records_uuid ON apple_photos_records(apple_uuid);",
    "CREATE INDEX IF NOT EXISTS idx_apple_photos_records_hidden ON apple_photos_records(revision_id) WHERE hidden = 1;",
    "CREATE INDEX IF NOT EXISTS idx_apple_photos_records_favorite ON apple_photos_records(revision_id) WHERE favorite = 1;",
    "CREATE INDEX IF NOT EXISTS idx_apple_photos_records_burst ON apple_photos_records(burst_id) WHERE burst_id IS NOT NULL;",
    """
    -- The osxphotos records of the photos the library shows, by minnex item: the record of each active file copy's current revision
    -- (a photo with several copies has several). Every reader of what Apple Photos said about a photo reads through this.
    CREATE VIEW IF NOT EXISTS item_apple_records AS
    SELECT c.minnex_item_id AS minnex_item_id, c.id AS file_copy_id, a.*
    FROM apple_photos_records AS a
    JOIN file_copies AS c ON c.active_revision_id = a.revision_id AND c.state <> 'replaced';
    """,
  }, Seed: command =>
  {
    LibrarySchema.EnsureView(
        command,
        "item_apple_records",
        "file_copy_revisions",
        """
        CREATE VIEW IF NOT EXISTS item_apple_records AS
        SELECT c.minnex_item_id AS minnex_item_id, c.id AS file_copy_id, a.*
        FROM apple_photos_records AS a
        JOIN file_copies AS c ON c.active_revision_id = a.revision_id AND c.state <> 'replaced';
        """);
  }, RevisionTables: new[] { Table });

  /// <summary>
  /// What moves the sight stamp when the photos hidden in Apple Photos change: a record that says hidden arrives, goes or
  /// changes, a file copy takes another revision or another photo while a record says hidden, or the setting that keeps
  /// them out of sight changes. Readers keep what they worked out from the veils until the stamp moves.
  /// </summary>
  public static LibrarySchemaPart SightPart { get; } = new("apple-photos-sight", new[]
  {
    """
    CREATE TRIGGER IF NOT EXISTS apple_photos_records_sight_added AFTER INSERT ON apple_photos_records
    WHEN new.hidden = 1
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS apple_photos_records_sight_removed AFTER DELETE ON apple_photos_records
    WHEN old.hidden = 1
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS apple_photos_records_sight_changed AFTER UPDATE OF hidden ON apple_photos_records
    WHEN old.hidden IS NOT new.hidden
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS apple_photos_records_sight_copy_moved AFTER UPDATE OF active_revision_id, minnex_item_id, state ON file_copies
    WHEN EXISTS (SELECT 1 FROM apple_photos_records WHERE hidden = 1 AND revision_id IN (old.active_revision_id, new.active_revision_id))
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS apple_photos_records_sight_setting_added AFTER INSERT ON library_settings
    WHEN new.key = '{IntentSettings.AppleHidden}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS apple_photos_records_sight_setting_changed AFTER UPDATE ON library_settings
    WHEN new.key = '{IntentSettings.AppleHidden}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS apple_photos_records_sight_setting_removed AFTER DELETE ON library_settings
    WHEN old.key = '{IntentSettings.AppleHidden}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
  });

  /// <summary>The columns and kept record of an osxphotos record (<see cref="OsxPhotosJson.Output"/>).</summary>
  internal sealed record Row(string AppleUuid, string? OriginalFilename, bool Hidden, string? BurstId, bool BurstPicked, bool BurstDefaultPick, bool Favorite, string Record);

  /// <summary>The row of one evidence document, or none when it holds no osxphotos record or the record names no photo.</summary>
  internal static Row? OfEvidence(JsonElement evidence) => OsxPhotosJson.Output(evidence) is { } record ? Of(record) : null;

  /// <summary>The row of one osxphotos record, or none when the record names no photo.</summary>
  internal static Row? Of(JsonElement record)
  {
    if (OsxPhotosJson.Text(record, "uuid") is not { } uuid)
    {
      return null;
    }

    var kept = OsxPhotosJson.Kept(record);
    return new Row(
        uuid,
        OsxPhotosJson.Text(record, "original_filename") ?? OsxPhotosJson.Text(record, "filename"),
        OsxPhotosJson.Flag(record, "hidden"),
        BurstId(record, uuid),
        OsxPhotosJson.Flag(record, "burst_selected"),
        OsxPhotosJson.Flag(record, "burst_default_pick"),
        OsxPhotosJson.Flag(record, "favorite"),
        kept.ToJsonString());
  }

  /// <summary>
  /// The burst of a frame: the lowest uuid among the frame and the frames its record lists, so every frame of one burst names
  /// the same one. None for a photo that is not in a burst.
  /// </summary>
  private static string? BurstId(JsonElement record, string uuid)
  {
    if (!OsxPhotosJson.Flag(record, "burst"))
    {
      return null;
    }

    var lowest = uuid;
    if (record.TryGetProperty("burst_photos", out var frames) && frames.ValueKind == JsonValueKind.Array)
    {
      foreach (var frame in frames.EnumerateArray())
      {
        var other = frame.ValueKind == JsonValueKind.String ? frame.GetString() : OsxPhotosJson.Text(frame, "uuid");
        if (other is not null && string.CompareOrdinal(other, lowest) < 0)
        {
          lowest = other;
        }
      }
    }

    return lowest;
  }

  /// <summary>Replaces the record of a revision on the caller's command and transaction.</summary>
  public static void Replace(SqliteCommand command, string revisionId, Row? row)
  {
    FaceRecords.Execute(command, "DELETE FROM apple_photos_records WHERE revision_id = $revision;", ("$revision", revisionId));
    if (row is null)
    {
      return;
    }

    FaceRecords.Execute(
        command,
        """
        INSERT INTO apple_photos_records (revision_id, apple_uuid, original_filename, hidden, burst_id, burst_picked, burst_default_pick, favorite, record)
        VALUES ($revision, $uuid, $name, $hidden, $burst, $picked, $default, $favorite, $record);
        """,
        ("$revision", revisionId),
        ("$uuid", row.AppleUuid),
        ("$name", row.OriginalFilename),
        ("$hidden", row.Hidden ? 1 : 0),
        ("$burst", row.BurstId),
        ("$picked", row.BurstPicked ? 1 : 0),
        ("$default", row.BurstDefaultPick ? 1 : 0),
        ("$favorite", row.Favorite ? 1 : 0),
        ("$record", row.Record));

    if (row.Favorite && ImportedFavorites.IsEnabled(command))
    {
      FaceRecords.Execute(
          command,
          """
          INSERT OR IGNORE INTO item_favorite_intent (minnex_item_id, change_id)
          SELECT c.minnex_item_id, $changeId
          FROM file_copy_revisions AS r
          JOIN file_copies AS c ON c.id = r.file_copy_id AND c.state <> 'replaced'
          WHERE r.id = $revision
            AND c.minnex_item_id IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM item_favorite_imports AS seen WHERE seen.minnex_item_id = c.minnex_item_id)
            AND NOT EXISTS (
              SELECT 1 FROM intent_changes AS ic
              WHERE ic.target_kind = 'minnex_item'
                AND ic.target_id = c.minnex_item_id
                AND ic.field = 'favorite'
            );
          INSERT OR IGNORE INTO item_favorite_imports (minnex_item_id)
          SELECT c.minnex_item_id
          FROM file_copy_revisions AS r
          JOIN file_copies AS c ON c.id = r.file_copy_id AND c.state <> 'replaced'
          WHERE r.id = $revision
            AND c.minnex_item_id IS NOT NULL;
          """,
          ("$revision", revisionId),
          ("$changeId", ImportedFavorites.ImportedChangeId));
    }
  }

  /// <summary>The kinds of media a record names, in the order the views list them.</summary>
  internal static readonly (string Key, string Label)[] Kinds =
  {
    ("screenshot", "Screenshot"),
    ("selfie", "Selfie"),
    ("panorama", "Panorama"),
    ("slow_mo", "Slow motion"),
    ("time_lapse", "Time-lapse"),
    ("live_photo", "Live Photo"),
    ("portrait", "Portrait"),
    ("hdr", "HDR"),
    ("screen_recording", "Screen recording"),
    ("spatial", "Spatial"),
  };
}
