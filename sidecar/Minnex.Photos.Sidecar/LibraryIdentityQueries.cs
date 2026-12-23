using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>How a minnex item's pixels can be shown now.</summary>
public static class ShownStates
{
  public const string Present = "present";
  public const string OriginalMissing = "original_missing";
  public const string NotConnected = "not_connected";
  public const string InTheCloud = "in_the_cloud";
}

/// <summary>One minnex item of a library listing, with the file it shows.</summary>
/// <param name="Ordinal">The minnex item's dense number.</param>
/// <param name="TierVersion">When the shown revision's tiers were generated; null while it has none.</param>
public sealed record MinnexItemListing(
    long Ordinal,
    string MinnexItemId,
    string DisplayName,
    string? CapturedAt,
    string? CapturedAtPrecision,
    double? AspectRatio,
    int FileCopyCount,
    string ShownState,
    string? ShownRevisionId,
    string? ShownFileCopyId,
    string? RelativePath,
    string? FileFormat,
    long? FileSize,
    string? FileModifiedDate,
    string? TierVersion);

public sealed record MinnexItemPage(IReadOnlyList<MinnexItemListing> Items, int Limit, int Offset, int Total);

/// <summary>A minnex item with its state, values and the file copy it shows.</summary>
public sealed record MinnexItemDetail(
    MinnexItemListing Listing,
    string State,
    string? DeletedAt,
    string CanonicalFileCopyId,
    bool AllCopiesMissing,
    bool HasUserIntent,
    string ValuesFrom,
    IReadOnlyDictionary<string, object?> Values,
    string CreatedAt,
    string UpdatedAt);

/// <summary>The active revision of a file copy, as a listing shows it.</summary>
public sealed record RevisionSummary(string RevisionId, string State, long Size, string ModifiedTime, string? HashStatus, string? Problem);

/// <summary>One file copy of a minnex item.</summary>
public sealed record FileCopyListing(
    string FileCopyId,
    string SourceFolderId,
    string SourceFolderName,
    string RelativePath,
    string State,
    string Availability,
    string? CaptureRole,
    bool IsCanonical,
    bool IsShown,
    RevisionSummary? ActiveRevision);

public sealed record FileCopyPath(int Seq, string SourceFolderId, string RelativePath, string FirstSeenAt, string? LeftAt);

public sealed record FileCopyRevision(int Seq, string RevisionId, string State, long Size, string ModifiedTime, string? CreatedTime, string ObservedAt, string? HashStatus, string? Problem);

/// <summary>A file copy with its path history and revisions.</summary>
public sealed record FileCopyDetail(
    FileCopyListing Copy,
    string MinnexItemId,
    string FileFormat,
    string FirstSeenAt,
    string StateChangedAt,
    IReadOnlyList<FileCopyPath> PathHistory,
    IReadOnlyList<FileCopyRevision> Revisions);

/// <summary>One identity event of a minnex item's history.</summary>
public sealed record MinnexItemEventRow(long EventId, string Kind, string? FileCopyId, string? DetailJson, string At);

/// <summary>A source folder with its location on this host and what it holds.</summary>
public sealed record SourceFolderListing(
    string SourceFolderId,
    string Name,
    bool IgnoresCase,
    IReadOnlyList<string> ParentFolderNames,
    string? RootPath,
    string? VolumeId,
    string? FileSystem,
    string? IdReliability,
    string? LastCompleteScanAt,
    string Connection,
    int PresentCount,
    int MissingCount);

/// <summary>A file to stream for a minnex item or file copy, or why there is none.</summary>
public sealed record LibraryFileSource(string? FilePath, string? FileFormat, string? RevisionId, string? Error);

/// <summary>
/// The read side of the library identity records for the REST routes. Connection
/// states of source folders are checked once per request.
/// </summary>
public sealed class LibraryIdentityQueries
{
  public const int DefaultPageSize = 200;
  public const int MaximumPageSize = 500;

  // The capture time a listing shows is the effective one (the user's time, the wall clock where the
  // photo was taken); a minnex item not fused yet shows its merged time.
  private const string ListingColumns = """
      m.ordinal, m.id, m.display_name,
      CASE WHEN ev.minnex_item_id IS NULL THEN m.captured_at ELSE ev.captured_at_local END,
      CASE WHEN ev.minnex_item_id IS NULL THEN m.captured_at_precision ELSE ev.captured_at_precision END,
      m.aspect_ratio, m.file_copy_count,
      m.all_copies_missing, m.shown_revision_id, shown.id, shown.source_folder_id, shown.relative_path, shown.file_format,
      shown.availability, shown_revision.size, shown_revision.modified_time,
      (SELECT MIN(tier.generated_at) FROM thumbnail_artifacts AS tier WHERE tier.revision_id = m.shown_revision_id AND tier.size_tier <> 'display')
      """;

  private const string ListingJoins = """
      LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
      LEFT JOIN file_copies AS shown ON shown.id = shown_revision.file_copy_id
      LEFT JOIN effective_values AS ev ON ev.minnex_item_id = m.id
      """;

  private static readonly string[] ValueColumns =
  {
    "captured_at", "captured_at_precision", "captured_at_timezone", "latitude", "longitude", "altitude",
    "camera_make", "camera_model", "lens_model", "width", "height", "aspect_ratio", "duration_seconds",
    "orientation", "mime_type", "title", "description", "keywords",
    "aperture", "exposure_time", "iso", "focal_length", "flash_fired", "display_name", "file_name", "folder",
  };

  private readonly string databasePath;

  public LibraryIdentityQueries(string databasePath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
  }

  /// <summary>The library database these queries read.</summary>
  public string DatabasePath => databasePath;

  /// <summary>
  /// The default library, newest capture first: active minnex items that have a
  /// present file copy or carry user intent. <paramref name="includeMissing"/> adds the minnex items
  /// whose file copies are all missing. Deleted minnex items are never listed.
  /// </summary>
  public MinnexItemPage ListMinnexItems(int limit = DefaultPageSize, int offset = 0, bool includeMissing = false)
  {
    if (limit is <= 0 or > MaximumPageSize)
    {
      throw new ArgumentOutOfRangeException(nameof(limit), $"Library page size must be between 1 and {MaximumPageSize}.");
    }

    if (offset < 0)
    {
      throw new ArgumentOutOfRangeException(nameof(offset), "Library offset must not be negative.");
    }

    int total;
    List<RawListingRow> rawRows;
    IReadOnlyDictionary<string, SourceFolderLocationRow>? locations = null;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var transaction = connection.BeginTransaction())
    {
      var filter = includeMissing ? "m.state = 'active'" : "m.state = 'active' AND (m.all_copies_missing = 0 OR EXISTS (SELECT 1 FROM file_copies AS gone WHERE gone.minnex_item_id = m.id AND gone.state = 'missing') OR m.has_user_intent = 1)";
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = $"SELECT COUNT(*) FROM minnex_items AS m WHERE {filter};";
      total = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
      command.CommandText = $"""
          SELECT {ListingColumns}
          FROM minnex_items AS m
          {ListingJoins}
          WHERE {filter}
          ORDER BY m.captured_at IS NULL, m.captured_at DESC, m.ordinal DESC
          LIMIT $limit OFFSET $offset;
          """;
      command.Parameters.AddWithValue("$limit", limit);
      command.Parameters.AddWithValue("$offset", offset);
      rawRows = new List<RawListingRow>(Math.Min(limit, Math.Max(0, total)));
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          rawRows.Add(ReadRawListing(reader));
        }
      }

      if (rawRows.Any(row => !row.AllMissing && row.SourceFolderId is not null))
      {
        locations = SourceFolders.ListLocations(connection, LibraryHost.Id);
      }

      transaction.Commit();
    }

    var connections = new ConnectionCache(locations);
    var items = new List<MinnexItemListing>(rawRows.Count);
    foreach (var row in rawRows)
    {
      items.Add(ToListing(row, connections));
    }

    return new MinnexItemPage(items, limit, offset, total);
  }

  /// <summary>A minnex item by its id or an alias of it; null when neither exists.</summary>
  public MinnexItemDetail? GetMinnexItem(string minnexItemId)
  {
    RawListingRow rawListing;
    string state;
    string? deletedAt;
    string canonicalFileCopyId;
    bool hasUserIntent;
    string valuesFrom;
    string createdAt;
    string updatedAt;
    SortedDictionary<string, object?> values;
    IReadOnlyDictionary<string, SourceFolderLocationRow>? locations = null;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var transaction = connection.BeginTransaction())
    {
      var id = MinnexItems.ResolveId(connection, minnexItemId, transaction);
      if (id is null)
      {
        return null;
      }

      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = $"""
          SELECT {ListingColumns}, m.state, m.deleted_at, m.canonical_file_copy_id, m.has_user_intent, m.values_from, m.created_at, m.updated_at,
                 {string.Join(", ", ValueColumns.Select(column => "m." + column))}
          FROM minnex_items AS m
          {ListingJoins}
          WHERE m.id = $id;
          """;
      command.Parameters.AddWithValue("$id", id);
      using (var reader = command.ExecuteReader())
      {
        if (!reader.Read())
        {
          return null;
        }

        rawListing = ReadRawListing(reader);
        const int first = 17;
        state = reader.GetString(first);
        deletedAt = reader.IsDBNull(first + 1) ? null : reader.GetString(first + 1);
        canonicalFileCopyId = reader.GetString(first + 2);
        hasUserIntent = reader.GetInt32(first + 3) == 1;
        valuesFrom = reader.GetString(first + 4);
        createdAt = reader.GetString(first + 5);
        updatedAt = reader.GetString(first + 6);
        values = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < ValueColumns.Length; index++)
        {
          var ordinal = first + 7 + index;
          values[ValueColumns[index]] = reader.IsDBNull(ordinal) ? null : ValueColumns[index] == "keywords" ? JsonSerializer.Deserialize<string[]>(reader.GetString(ordinal)) : reader.GetValue(ordinal);
        }
      }

      if (!rawListing.AllMissing && rawListing.SourceFolderId is not null)
      {
        locations = SourceFolders.ListLocations(connection, LibraryHost.Id);
      }

      transaction.Commit();
    }

    var listing = ToListing(rawListing, new ConnectionCache(locations));
    return new MinnexItemDetail(
        listing,
        state,
        deletedAt,
        canonicalFileCopyId,
        rawListing.AllMissing,
        hasUserIntent,
        valuesFrom,
        values,
        createdAt,
        updatedAt);
  }

  /// <summary>The file copies of a minnex item, canonical first, then by first sighting; null when the minnex item does not exist.</summary>
  public IReadOnlyList<FileCopyListing>? ListFileCopies(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var transaction = connection.BeginTransaction();
    var id = MinnexItems.ResolveId(connection, minnexItemId, transaction);
    if (id is null)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"""
        {FileCopySelect}
        WHERE c.minnex_item_id = $id
        ORDER BY c.id = m.canonical_file_copy_id DESC, c.first_seen_at, c.id;
        """;
    command.Parameters.AddWithValue("$id", id);
    return ReadFileCopies(command);
  }

  /// <summary>A file copy with its path history and revisions; null when it does not exist.</summary>
  public FileCopyDetail? GetFileCopy(string fileCopyId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"""
        {FileCopySelect}
        WHERE c.id = $id;
        """;
    command.Parameters.AddWithValue("$id", fileCopyId);
    var copy = ReadFileCopies(command).FirstOrDefault();
    if (copy is null)
    {
      return null;
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT minnex_item_id, file_format, first_seen_at, state_changed_at FROM file_copies WHERE id = $id;";
    command.Parameters.AddWithValue("$id", fileCopyId);
    string minnexItemId, fileFormat, firstSeenAt, stateChangedAt;
    using (var reader = command.ExecuteReader())
    {
      reader.Read();
      (minnexItemId, fileFormat, firstSeenAt, stateChangedAt) = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }

    command.CommandText = "SELECT seq, source_folder_id, relative_path, first_seen_at, left_at FROM file_copy_paths WHERE file_copy_id = $id ORDER BY seq;";
    var paths = new List<FileCopyPath>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        paths.Add(new FileCopyPath(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
      }
    }

    command.CommandText = """
        SELECT r.seq, r.id, r.state, r.size, r.modified_time, r.created_time, r.observed_at, f.hash_status, r.problem
        FROM file_copy_revisions AS r
        LEFT JOIN fingerprints AS f ON f.revision_id = r.id
        WHERE r.file_copy_id = $id
        ORDER BY r.seq;
        """;
    var revisions = new List<FileCopyRevision>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        revisions.Add(new FileCopyRevision(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            FileTimes.Format(reader.GetInt64(4)),
            reader.IsDBNull(5) ? null : FileTimes.Format(reader.GetInt64(5)),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8)));
      }
    }

    // Revisions of the file copy that a picture check moved to a new file copy are that copy's now.
    return new FileCopyDetail(copy, minnexItemId, fileFormat, firstSeenAt, stateChangedAt, paths, revisions);
  }

  /// <summary>A minnex item's identity events, newest first; null when the minnex item does not exist.</summary>
  public IReadOnlyList<MinnexItemEventRow>? History(string minnexItemId, int limit, int offset)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var id = MinnexItems.ResolveId(connection, minnexItemId);
    if (id is null)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, kind, file_copy_id, detail, at
        FROM minnex_item_events
        WHERE minnex_item_id = $id
        ORDER BY at DESC, id DESC
        LIMIT $limit OFFSET $offset;
        """;
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, MaximumPageSize));
    command.Parameters.AddWithValue("$offset", Math.Max(0, offset));
    var events = new List<MinnexItemEventRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      events.Add(new MinnexItemEventRow(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4)));
    }

    return events;
  }

  /// <summary>Every source folder that was not absorbed into another, with its location on this host and its counts.</summary>
  public IReadOnlyList<SourceFolderListing> ListSourceFolders(string? sourceFolderId = null)
  {
    var rows = new List<(SourceFolderRow Folder, SourceFolderLocationRow? Location, int Present, int Missing)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var locations = SourceFolders.ListLocations(connection, LibraryHost.Id);
      var folders = sourceFolderId is null
          ? SourceFolders.ListActive(connection)
          : SourceFolders.Find(connection, sourceFolderId) is { } found ? new[] { found } : Array.Empty<SourceFolderRow>();
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT
              (SELECT COUNT(*) FROM file_copies WHERE source_folder_id = $id AND state = 'present'),
              (SELECT COUNT(*) FROM file_copies WHERE source_folder_id = $id AND state = 'missing');
          """;
      var id = command.Parameters.Add("$id", SqliteType.Text);
      foreach (var folder in folders)
      {
        id.Value = folder.Id;
        int present, missing;
        using (var reader = command.ExecuteReader())
        {
          reader.Read();
          present = reader.GetInt32(0);
          missing = reader.GetInt32(1);
        }

        rows.Add((folder, locations.GetValueOrDefault(folder.Id), present, missing));
      }
    }

    // Check filesystem connectivity outside any SQLite connection so slow SMB/NAS mounts never hold a read snapshot.
    var listings = new List<SourceFolderListing>(rows.Count);
    foreach (var (folder, location, present, missing) in rows)
    {
      listings.Add(new SourceFolderListing(
          folder.Id,
          folder.Name,
          folder.IgnoresCase,
          folder.ParentFolderNames,
          location?.RootPath,
          location?.VolumeId,
          location?.FileSystem,
          location?.IdReliability,
          location?.LastCompleteScanAt,
          ConnectionWire(SourceFolders.ConnectionOf(location)),
          present,
          missing));
    }

    return listings;
  }

  /// <summary>
  /// The original a minnex item shows, or why it cannot be read now: the minnex item does not exist,
  /// its original is missing, or its source folder is not connected.
  /// </summary>
  public LibraryFileSource FindShownFile(string minnexItemId)
  {
    RevisionFileCandidate shownCandidate;
    var fallbackCandidates = new List<RevisionFileCandidate>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var id = MinnexItems.ResolveId(connection, minnexItemId);
      if (id is null)
      {
        return new LibraryFileSource(null, null, null, "minnex_item_not_found");
      }

      using var command = connection.CreateCommand();
      command.CommandText = "SELECT shown_revision_id, state FROM minnex_items WHERE id = $id;";
      command.Parameters.AddWithValue("$id", id);
      string? revisionId;
      using (var reader = command.ExecuteReader())
      {
        reader.Read();
        if (reader.GetString(1) == "deleted")
        {
          return new LibraryFileSource(null, null, null, "minnex_item_not_found");
        }

        revisionId = reader.IsDBNull(0) ? null : reader.GetString(0);
      }

      if (revisionId is null)
      {
        return new LibraryFileSource(null, null, null, ShownStates.OriginalMissing);
      }

      shownCandidate = ReadRevisionFileCandidate(connection, revisionId);

      // A file of the same bytes in the minnex item, such as a copy that joined it by its bytes, gives the same content.
      command.CommandText = """
          SELECT g.revision_id
          FROM fingerprints AS f
          JOIN fingerprints AS g ON g.content_hash = f.content_hash AND g.hash_status = 'complete' AND g.revision_id <> f.revision_id
          JOIN file_copies AS c ON c.active_revision_id = g.revision_id AND c.minnex_item_id = $id AND c.state = 'present'
          WHERE f.revision_id = $revision AND f.hash_status = 'complete'
          ORDER BY c.first_seen_at, c.id;
          """;
      command.Parameters.AddWithValue("$revision", revisionId);
      var sameBytes = new List<string>();
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          sameBytes.Add(reader.GetString(0));
        }
      }

      foreach (var other in sameBytes)
      {
        fallbackCandidates.Add(ReadRevisionFileCandidate(connection, other));
      }
    }

    var shown = ResolveRevisionFileSource(shownCandidate);
    if (shown.FilePath is not null)
    {
      return shown;
    }

    return fallbackCandidates.Select(ResolveRevisionFileSource).FirstOrDefault(file => file.FilePath is not null) ?? shown;
  }

  /// <summary>The file of a file copy's active revision, or why it cannot be read now.</summary>
  public LibraryFileSource FindFileCopyFile(string fileCopyId)
  {
    RevisionFileCandidate? candidate;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT active_revision_id FROM file_copies WHERE id = $id;";
      command.Parameters.AddWithValue("$id", fileCopyId);
      candidate = command.ExecuteScalar() is string revisionId
          ? ReadRevisionFileCandidate(connection, revisionId)
          : null;
    }

    return candidate is null
        ? new LibraryFileSource(null, null, null, "file_copy_not_found")
        : ResolveRevisionFileSource(candidate);
  }

  /// <summary>
  /// A thumbnail tier of the revision an active minnex item shows: the tier asked for, or else the
  /// nearest tier it has, the next larger first. Found is false when the minnex item does not exist
  /// or was deleted; the thumbnail is null while the shown revision has no tiers.
  /// </summary>
  /// <summary>The file copy of a Live Photo's motion clip that can be read, or null.</summary>
  public string? MotionClipOf(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (MinnexItems.ResolveId(connection, minnexItemId) is not { } id)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.id FROM file_copies AS c
        LEFT JOIN file_copy_intent AS intent ON intent.file_copy_id = c.id
        WHERE c.minnex_item_id = $id AND c.capture_role = 'motion_clip' AND c.state = 'present' AND COALESCE(intent.set_aside, 0) = 0
        ORDER BY c.first_seen_at, c.id
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$id", id);
    return command.ExecuteScalar() as string;
  }

  /// <summary>The quarter turns clockwise the user gave the file a minnex item shows; 0 without one or for an unknown item.</summary>
  public int QuarterTurnsOf(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (MinnexItems.ResolveId(connection, minnexItemId) is not { } id)
    {
      return 0;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COALESCE(turn.quarter_turns, 0)
        FROM minnex_items AS m
        LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
        LEFT JOIN file_copy_intent AS turn ON turn.file_copy_id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", id);
    return command.ExecuteScalar() is long turns ? (int)turns : 0;
  }

  public (bool Found, LibraryThumbnailFile? Thumbnail) FindShownThumbnail(string minnexItemId, string sizeTier)
  {
    var (found, _, thumbnail, _, _, _) = FindShownThumbnailWithTurns(minnexItemId, sizeTier);
    return (found, thumbnail);
  }

  /// <summary>
  /// Resolves the canonical id, shown thumbnail tier, user quarter-turn rotation, and cacheable tier map in a single
  /// short-lived SQLite read so cold or unversioned thumbnail requests open the database only once.
  /// </summary>
  public (bool Found, string? ResolvedId, LibraryThumbnailFile? Thumbnail, int QuarterTurns, string? CacheVersion, ThumbnailRouteEntry? Route) FindShownThumbnailWithTurns(string minnexItemId, string sizeTier)
  {
    var requested = Array.IndexOf(TierOrder, sizeTier);
    if (requested < 0)
    {
      throw new ArgumentOutOfRangeException(nameof(sizeTier), $"Unknown thumbnail size tier '{sizeTier}'.");
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    var id = MinnexItems.ResolveId(connection, minnexItemId);
    if (id is null)
    {
      return (false, null, null, 0, null, null);
    }

    var filesFolder = LibraryFiles.Folder(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.state,
               COALESCE(turn.quarter_turns, 0),
               tier.size_tier,
               tier.file_path,
               tier.format,
               tier.content_sha256,
               tier.generated_at
        FROM minnex_items AS m
        LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
        LEFT JOIN file_copy_intent AS turn ON turn.file_copy_id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
        LEFT JOIN thumbnail_artifacts AS tier ON tier.revision_id = m.shown_revision_id AND tier.size_tier IN ('small', 'medium', 'large')
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", id);
    var tiers = new List<ThumbnailTierRoute>(TierOrder.Length);
    var quarterTurns = 0;
    string? minGeneratedAt = null;
    var sawRow = false;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        sawRow = true;
        if (reader.GetString(0) != "active")
        {
          return (false, null, null, 0, null, null);
        }

        quarterTurns = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
        if (!reader.IsDBNull(2))
        {
          tiers.Add(new ThumbnailTierRoute(
              reader.GetString(2),
              reader.GetString(3),
              reader.GetString(4),
              reader.IsDBNull(5) ? null : reader.GetString(5)));
          if (!reader.IsDBNull(6))
          {
            var generatedAt = reader.GetString(6);
            if (minGeneratedAt is null || string.CompareOrdinal(generatedAt, minGeneratedAt) < 0)
            {
              minGeneratedAt = generatedAt;
            }
          }
        }
      }
    }

    if (!sawRow)
    {
      return (false, null, null, 0, null, null);
    }

    if (tiers.Count == 0)
    {
      return (true, id, null, quarterTurns, null, null);
    }

    var route = ThumbnailRouteEntry.FromTiers(quarterTurns, tiers);
    var selected = route.SelectTier(sizeTier);
    var thumbnail = selected is null
        ? null
        : new LibraryThumbnailFile(
            selected.SizeTier,
            LibraryFiles.FullPath(filesFolder, selected.StoredFilePath),
            selected.Format,
            selected.ContentSha256);
    var cacheVersion = ThumbnailServingCache.BuildVersion(minGeneratedAt, quarterTurns);
    return (true, id, thumbnail, quarterTurns, cacheVersion, route);
  }

  private static readonly string[] TierOrder = { ThumbnailTiers.Small, ThumbnailTiers.Medium, ThumbnailTiers.Large };

  private const string FileCopySelect = """
      SELECT c.id, c.source_folder_id, s.name, c.relative_path, c.state, c.availability, c.capture_role,
             c.id = m.canonical_file_copy_id, r.file_copy_id = c.id AND r.id = m.shown_revision_id,
             active.id, active.state, active.size, active.modified_time, f.hash_status, active.problem
      FROM file_copies AS c
      JOIN minnex_items AS m ON m.id = c.minnex_item_id
      JOIN source_folders AS s ON s.id = c.source_folder_id
      LEFT JOIN file_copy_revisions AS r ON r.id = m.shown_revision_id
      LEFT JOIN file_copy_revisions AS active ON active.id = c.active_revision_id
      LEFT JOIN fingerprints AS f ON f.revision_id = active.id
      """;

  private static IReadOnlyList<FileCopyListing> ReadFileCopies(SqliteCommand command)
  {
    var copies = new List<FileCopyListing>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      copies.Add(new FileCopyListing(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.GetString(4),
          reader.GetString(5),
          reader.IsDBNull(6) ? null : reader.GetString(6),
          reader.GetInt32(7) == 1,
          !reader.IsDBNull(8) && reader.GetInt32(8) == 1,
          reader.IsDBNull(9)
              ? null
              : new RevisionSummary(reader.GetString(9), reader.GetString(10), reader.GetInt64(11), FileTimes.Format(reader.GetInt64(12)), reader.IsDBNull(13) ? null : reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetString(14))));
    }

    return copies;
  }

  private sealed record RevisionFileCandidate(string RevisionId, string? FileFormat, string? FilePath, string? State, SourceFolderLocationRow? Location);

  private static RevisionFileCandidate ReadRevisionFileCandidate(SqliteConnection connection, string revisionId)
  {
    var file = ImportDiscoveryRepository.ReadRevision(connection, revisionId);
    if (file is null)
    {
      return new RevisionFileCandidate(revisionId, null, null, null, null);
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state, source_folder_id FROM file_copies WHERE id = $id;";
    command.Parameters.AddWithValue("$id", file.FileCopyId);
    string state;
    string sourceFolderId;
    using (var reader = command.ExecuteReader())
    {
      reader.Read();
      state = reader.GetString(0);
      sourceFolderId = reader.GetString(1);
    }

    var location = state == "present" ? SourceFolders.FindLocation(connection, sourceFolderId, LibraryHost.Id) : null;
    return new RevisionFileCandidate(revisionId, file.FileFormat, file.DiscoveredFilePath, state, location);
  }

  private static LibraryFileSource ResolveRevisionFileSource(RevisionFileCandidate candidate)
  {
    if (candidate.State is null)
    {
      return new LibraryFileSource(null, null, null, ShownStates.OriginalMissing);
    }

    if (candidate.State != "present")
    {
      return new LibraryFileSource(null, candidate.FileFormat, candidate.RevisionId, ShownStates.OriginalMissing);
    }

    if (string.IsNullOrEmpty(candidate.FilePath) || SourceFolders.ConnectionOf(candidate.Location) != SourceFolderConnection.Connected)
    {
      return new LibraryFileSource(null, candidate.FileFormat, candidate.RevisionId, "source_folder_not_connected");
    }

    return new LibraryFileSource(candidate.FilePath, candidate.FileFormat, candidate.RevisionId, null);
  }

  private sealed record RawListingRow(
      long Ordinal,
      string Id,
      string DisplayName,
      string? CapturedAt,
      string? CapturedAtPrecision,
      double? AspectRatio,
      int FileCopyCount,
      bool AllMissing,
      string? ShownRevisionId,
      string? ShownFileCopyId,
      string? SourceFolderId,
      string? RelativePath,
      string? FileFormat,
      string? Availability,
      long? FileSize,
      string? FileModifiedDate,
      string? TierVersion);

  private static RawListingRow ReadRawListing(SqliteDataReader reader) => new(
      reader.GetInt64(0),
      reader.GetString(1),
      reader.GetString(2),
      reader.IsDBNull(3) ? null : reader.GetString(3),
      reader.IsDBNull(4) ? null : reader.GetString(4),
      reader.IsDBNull(5) ? null : reader.GetDouble(5),
      reader.GetInt32(6),
      reader.GetInt32(7) == 1,
      reader.IsDBNull(8) ? null : reader.GetString(8),
      reader.IsDBNull(9) ? null : reader.GetString(9),
      reader.IsDBNull(10) ? null : reader.GetString(10),
      reader.IsDBNull(11) ? null : reader.GetString(11),
      reader.IsDBNull(12) ? null : reader.GetString(12),
      reader.IsDBNull(13) ? null : reader.GetString(13),
      reader.IsDBNull(14) ? null : reader.GetInt64(14),
      reader.IsDBNull(15) ? null : FileTimes.Format(reader.GetInt64(15)),
      reader.IsDBNull(16) ? null : reader.GetString(16));

  private static MinnexItemListing ToListing(RawListingRow row, ConnectionCache connections)
  {
    var shownState = row.AllMissing ? ShownStates.OriginalMissing
        : row.SourceFolderId is not null && !connections.IsConnected(row.SourceFolderId) ? ShownStates.NotConnected
        : row.Availability == "cloud_only" ? ShownStates.InTheCloud
        : ShownStates.Present;
    return new MinnexItemListing(
        row.Ordinal,
        row.Id,
        row.DisplayName,
        row.CapturedAt,
        row.CapturedAtPrecision,
        row.AspectRatio,
        row.FileCopyCount,
        shownState,
        row.ShownRevisionId,
        row.ShownFileCopyId,
        row.RelativePath,
        row.FileFormat,
        row.FileSize,
        row.FileModifiedDate,
        row.TierVersion);
  }

  private static string ConnectionWire(SourceFolderConnection connection) => connection switch
  {
    SourceFolderConnection.Connected => "connected",
    SourceFolderConnection.RootEmpty => "empty",
    _ => "not_connected",
  };

  /// <summary>The connection state of each source folder, checked once per request outside SQLite.</summary>
  private sealed class ConnectionCache(IReadOnlyDictionary<string, SourceFolderLocationRow>? locations)
  {
    private readonly Dictionary<string, bool> connected = new(StringComparer.Ordinal);

    public bool IsConnected(string sourceFolderId)
    {
      if (!connected.TryGetValue(sourceFolderId, out var value))
      {
        value = SourceFolders.ConnectionOf(locations?.GetValueOrDefault(sourceFolderId)) == SourceFolderConnection.Connected;
        connected[sourceFolderId] = value;
      }

      return value;
    }
  }
}

/// <summary>A thumbnail tier file of a revision.</summary>
public sealed record LibraryThumbnailFile(string SizeTier, string FilePath, string Format, string? ContentSha256);
