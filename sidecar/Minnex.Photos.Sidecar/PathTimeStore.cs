using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The groups of path dates and their members. Each resolved revision whose path says something
/// about its capture time has one member row: which folder group and name group it belongs to, how
/// its camera time compares with them, the verdicts its resolution read, and the provenance of its
/// path dates. Triggers keep each group's counts as members are written, replaced and removed, so a
/// verdict is read in constant time and nothing waits for a library-wide count. After each resolve
/// commit, the verdicts of the groups it touched are brought up to date, and the minnex items whose
/// resolution read another verdict are resolved again.
/// </summary>
public static class PathTimeStore
{
  public const string MembersTable = "path_time_members";
  public const string UnitsTable = "path_time_units";

  public static LibrarySchemaPart SchemaPart { get; } = new("path_times", new[]
  {
    """
    -- One group of path dates: sibling date folders of one source (f:) or the names one catalog layout reads in one folder (n:), with counts over its members.
    CREATE TABLE IF NOT EXISTS path_time_units (
            unit_key TEXT PRIMARY KEY,
            label TEXT NOT NULL,                                  -- The layout and the folders, for reading provenance
            compared INTEGER NOT NULL DEFAULT 0,                  -- Members with a camera time
            same INTEGER NOT NULL DEFAULT 0,                      -- Folder: on the camera day. Name: within the layout's window
            adjacent INTEGER NOT NULL DEFAULT 0,                  -- Folder: a day off near midnight. Name: whole quarter hours off
            later INTEGER NOT NULL DEFAULT 0,                     -- Folder: dated after the camera time. Name: after it
            earlier INTEGER NOT NULL DEFAULT 0,                   -- Folder: dated before the camera time. Name: before it
            tokens INTEGER NOT NULL DEFAULT 0,                    -- Folder: members whose name starts with a six-digit number
            invalid_tokens INTEGER NOT NULL DEFAULT 0,            -- Folder: such numbers that cannot be a time
            token_compared INTEGER NOT NULL DEFAULT 0,            -- Folder: such numbers with a camera time
            token_agree INTEGER NOT NULL DEFAULT 0,               -- Folder: such numbers within a second of the camera time
            day_verdict TEXT NOT NULL DEFAULT 'unverified',
            token_verdict TEXT NOT NULL DEFAULT 'unverified',
            name_verdict TEXT NOT NULL DEFAULT 'unverified',
            updated_at TEXT
    ) WITHOUT ROWID;
    """,
    """
    -- The path dates of one resolved revision (resolve_metadata): its groups, how its camera time compares, the verdicts its resolution read, and provenance.
    CREATE TABLE IF NOT EXISTS path_time_members (
            revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
            file_copy_id TEXT NOT NULL,
            folder_unit TEXT,
            day_class TEXT CHECK (day_class IS NULL OR day_class IN ('same', 'adjacent', 'later', 'earlier')),
            day_verdict TEXT,
            token TEXT,                                           -- The leading six-digit number as written
            token_valid INTEGER CHECK (token_valid IS NULL OR token_valid IN (0, 1)),
            token_class TEXT CHECK (token_class IS NULL OR token_class IN ('agree', 'offset', 'other')),
            token_offset_hours INTEGER,
            token_verdict TEXT,
            name_unit TEXT,
            name_class TEXT CHECK (name_class IS NULL OR name_class IN ('exact', 'zone', 'lag', 'early')),
            name_verdict TEXT,
            catalog_version INTEGER NOT NULL,
            provenance TEXT NOT NULL CHECK (json_valid(provenance))
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_path_time_members_folder ON path_time_members(folder_unit, day_verdict, day_class) WHERE folder_unit IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_path_time_members_token ON path_time_members(folder_unit, token_verdict, token_class, token_valid) WHERE token IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_path_time_members_offset ON path_time_members(folder_unit, token_offset_hours) WHERE token_offset_hours IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_path_time_members_name ON path_time_members(name_unit, name_verdict, name_class) WHERE name_unit IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_path_time_members_file_copy ON path_time_members(file_copy_id);",
    "CREATE INDEX IF NOT EXISTS idx_path_time_members_version ON path_time_members(catalog_version);",
    $"""
    CREATE TRIGGER IF NOT EXISTS path_time_members_added AFTER INSERT ON path_time_members BEGIN
      {Count("NEW", "+")}
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS path_time_members_removed AFTER DELETE ON path_time_members BEGIN
      {Count("OLD", "-")}
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS path_time_members_changed AFTER UPDATE ON path_time_members BEGIN
      {Count("OLD", "-")}
      {Count("NEW", "+")}
    END;
    """,
  }, RevisionTables: new[] { MembersTable });

  /// <summary>
  /// The trigger statements that add (+) or take back (-) one member's counts in its groups. A
  /// group row is inserted only when missing: the conflict clause of a statement that fires a
  /// trigger overrides one inside it, so the trigger never relies on its own.
  /// </summary>
  private static string Count(string row, string sign) => $"""
      INSERT INTO path_time_units (unit_key, label) SELECT {row}.folder_unit, ''
          WHERE {row}.folder_unit IS NOT NULL AND NOT EXISTS (SELECT 1 FROM path_time_units WHERE unit_key = {row}.folder_unit);
      UPDATE path_time_units SET
          compared = compared {sign} ({row}.day_class IS NOT NULL),
          same = same {sign} ({row}.day_class IS 'same'),
          adjacent = adjacent {sign} ({row}.day_class IS 'adjacent'),
          later = later {sign} ({row}.day_class IS 'later'),
          earlier = earlier {sign} ({row}.day_class IS 'earlier'),
          tokens = tokens {sign} ({row}.token IS NOT NULL),
          invalid_tokens = invalid_tokens {sign} ({row}.token_valid IS 0),
          token_compared = token_compared {sign} ({row}.token_class IS NOT NULL),
          token_agree = token_agree {sign} ({row}.token_class IS 'agree')
      WHERE unit_key = {row}.folder_unit;
      INSERT INTO path_time_units (unit_key, label) SELECT {row}.name_unit, ''
          WHERE {row}.name_unit IS NOT NULL AND NOT EXISTS (SELECT 1 FROM path_time_units WHERE unit_key = {row}.name_unit);
      UPDATE path_time_units SET
          compared = compared {sign} ({row}.name_class IS NOT NULL),
          same = same {sign} ({row}.name_class IS 'exact'),
          adjacent = adjacent {sign} ({row}.name_class IS 'zone'),
          later = later {sign} ({row}.name_class IS 'lag'),
          earlier = earlier {sign} ({row}.name_class IS 'early')
      WHERE unit_key = {row}.name_unit;
      """;

  /// <summary>
  /// Writes a revision's member row, or removes it when <paramref name="member"/> is null, inside the
  /// caller's write transaction; member rows of the file copy's superseded revisions go too, so a
  /// file counts once. Returns the groups whose counts changed.
  /// </summary>
  public static IReadOnlyCollection<string> Write(SqliteCommand command, string revisionId, string fileCopyId, PathTimeMember? member)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    var touched = new HashSet<string>(StringComparer.Ordinal);
    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM path_time_members
        WHERE file_copy_id = $fileCopyId AND revision_id <> $revisionId
          AND revision_id IN (SELECT id FROM file_copy_revisions WHERE file_copy_id = $fileCopyId AND state = 'superseded')
        RETURNING folder_unit, name_unit;
        """;
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$revisionId", revisionId);
    ReadUnits(command, touched);

    command.Parameters.Clear();
    command.CommandText = "SELECT folder_unit, name_unit FROM path_time_members WHERE revision_id = $revisionId;";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    ReadUnits(command, touched);
    if (member is null)
    {
      command.Parameters.Clear();
      command.CommandText = "DELETE FROM path_time_members WHERE revision_id = $revisionId;";
      command.Parameters.AddWithValue("$revisionId", revisionId);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      return touched;
    }

    command.Parameters.Clear();
    command.CommandText = """
        INSERT OR IGNORE INTO path_time_units (unit_key, label) SELECT $folderUnit, $folderLabel WHERE $folderUnit IS NOT NULL;
        UPDATE path_time_units SET label = $folderLabel WHERE unit_key = $folderUnit AND label = '';
        INSERT OR IGNORE INTO path_time_units (unit_key, label) SELECT $nameUnit, $nameLabel WHERE $nameUnit IS NOT NULL;
        UPDATE path_time_units SET label = $nameLabel WHERE unit_key = $nameUnit AND label = '';
        INSERT INTO path_time_members (
            revision_id, file_copy_id, folder_unit, day_class, day_verdict, token, token_valid, token_class, token_offset_hours,
            token_verdict, name_unit, name_class, name_verdict, catalog_version, provenance)
        VALUES (
            $revisionId, $fileCopyId, $folderUnit, $dayClass, $dayVerdict, $token, $tokenValid, $tokenClass, $tokenOffset,
            $tokenVerdict, $nameUnit, $nameClass, $nameVerdict, $version, $provenance)
        ON CONFLICT (revision_id) DO UPDATE SET
            file_copy_id = excluded.file_copy_id, folder_unit = excluded.folder_unit, day_class = excluded.day_class,
            day_verdict = excluded.day_verdict, token = excluded.token, token_valid = excluded.token_valid,
            token_class = excluded.token_class, token_offset_hours = excluded.token_offset_hours,
            token_verdict = excluded.token_verdict, name_unit = excluded.name_unit, name_class = excluded.name_class,
            name_verdict = excluded.name_verdict, catalog_version = excluded.catalog_version, provenance = excluded.provenance;
        """;
    command.Parameters.AddWithValue("$revisionId", member.RevisionId);
    command.Parameters.AddWithValue("$fileCopyId", member.FileCopyId);
    command.Parameters.AddWithValue("$folderUnit", Db(member.FolderUnit));
    command.Parameters.AddWithValue("$folderLabel", member.FolderLabel ?? string.Empty);
    command.Parameters.AddWithValue("$dayClass", Db(member.DayClass));
    command.Parameters.AddWithValue("$dayVerdict", Db(member.DayVerdict));
    command.Parameters.AddWithValue("$token", Db(member.Token));
    command.Parameters.AddWithValue("$tokenValid", member.TokenValid is { } valid ? (valid ? 1 : 0) : DBNull.Value);
    command.Parameters.AddWithValue("$tokenClass", Db(member.TokenClass));
    command.Parameters.AddWithValue("$tokenOffset", member.TokenOffsetHours is { } offset ? offset : DBNull.Value);
    command.Parameters.AddWithValue("$tokenVerdict", Db(member.TokenVerdict));
    command.Parameters.AddWithValue("$nameUnit", Db(member.NameUnit));
    command.Parameters.AddWithValue("$nameLabel", member.NameLabel ?? string.Empty);
    command.Parameters.AddWithValue("$nameClass", Db(member.NameClass));
    command.Parameters.AddWithValue("$nameVerdict", Db(member.NameVerdict));
    command.Parameters.AddWithValue("$version", member.CatalogVersion);
    command.Parameters.AddWithValue("$provenance", member.Provenance);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    if (member.FolderUnit is { } folderUnit)
    {
      touched.Add(folderUnit);
    }

    if (member.NameUnit is { } nameUnit)
    {
      touched.Add(nameUnit);
    }

    return touched;
  }

  /// <summary>
  /// Brings the verdicts of the given groups up to date with their counts, inside the caller's
  /// transaction, and returns the minnex items whose shown revision was resolved under another
  /// verdict than its group now holds and whose resolution that verdict changes: a member without a
  /// camera time under any other verdict; a member with one only under a verdict that uses the
  /// path in another way (a capture date, a date that never conflicts, a bound), since its camera
  /// time wins either way and only its conflicts follow the verdict. Each group costs a key lookup
  /// and index probes for the members of other verdicts; nothing scans a whole group.
  /// </summary>
  public static IReadOnlyList<string> Refresh(SqliteCommand command, IEnumerable<string> unitKeys, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(unitKeys);
    var outdated = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var unitKey in unitKeys.Distinct(StringComparer.Ordinal))
    {
      if (ReadUnit(command, unitKey) is not { } unit)
      {
        continue;
      }

      var isFolder = unitKey.StartsWith("f:", StringComparison.Ordinal);
      var day = isFolder ? PathTimeVerdicts.Day(unit.Counts, unit.DayVerdict) : unit.DayVerdict;
      var token = isFolder ? PathTimeVerdicts.Token(unit.Counts, OffsetMode(command, unitKey, unit.Counts)) : unit.TokenVerdict;
      var name = isFolder ? unit.NameVerdict : PathTimeVerdicts.Name(unit.Counts, unit.NameVerdict);
      if (day != unit.DayVerdict || token != unit.TokenVerdict || name != unit.NameVerdict)
      {
        command.Parameters.Clear();
        command.CommandText = "UPDATE path_time_units SET day_verdict = $day, token_verdict = $token, name_verdict = $name, updated_at = $now WHERE unit_key = $unit;";
        command.Parameters.AddWithValue("$day", day);
        command.Parameters.AddWithValue("$token", token);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$unit", unitKey);
        command.ExecuteNonQuery();
        command.Parameters.Clear();
      }

      if (isFolder)
      {
        AddOutdated(command, outdated, "folder_unit", "day_verdict", unitKey, Others(PathTimeVerdicts.DayVerdicts, day), "p.folder_unit IS NOT NULL AND p.day_class IS NULL");
        AddOutdated(command, outdated, "folder_unit", "day_verdict", unitKey, OtherUses(PathTimeVerdicts.DayVerdicts, day, DayUse), "p.folder_unit IS NOT NULL AND p.day_class IS NOT NULL");
        AddOutdated(command, outdated, "folder_unit", "token_verdict", unitKey, Others(PathTimeVerdicts.TokenVerdicts, token), "p.token IS NOT NULL AND p.token_class IS NULL AND p.token_valid = 1");
      }
      else
      {
        AddOutdated(command, outdated, "name_unit", "name_verdict", unitKey, Others(PathTimeVerdicts.NameVerdicts, name), "p.name_unit IS NOT NULL AND p.name_class IS NULL");
        AddOutdated(command, outdated, "name_unit", "name_verdict", unitKey, OtherUses(PathTimeVerdicts.NameVerdicts, name, NameUseOf), "p.name_unit IS NOT NULL AND p.name_class IS NOT NULL");
      }
    }

    return outdated.ToArray();
  }

  /// <summary>The stored state of a group; null when it has no row.</summary>
  public static PathTimeUnit? ReadUnit(SqliteCommand command, string unitKey)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        SELECT compared, same, adjacent, later, earlier, tokens, invalid_tokens, token_compared, token_agree, day_verdict, token_verdict, name_verdict
        FROM path_time_units WHERE unit_key = $unit;
        """;
    command.Parameters.AddWithValue("$unit", unitKey);
    PathTimeUnit? unit = null;
    using (var reader = command.ExecuteReader())
    {
      if (reader.Read())
      {
        unit = new PathTimeUnit(
            unitKey,
            new PathTimeCounts(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8)),
            reader.GetString(9),
            reader.GetString(10),
            reader.GetString(11));
      }
    }

    command.Parameters.Clear();
    return unit;
  }

  /// <summary>
  /// The minnex items with a present copy, or a shown revision, that has a member row of another
  /// catalog version, or whose capture time came from a file name or a folder without a member row:
  /// that revision's resolution follows older path rules. The shown revision counts for an item whose
  /// copies are all missing.
  /// </summary>
  public static IReadOnlyList<string> OfOtherVersions(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        WITH stale(revision_id) AS (
            SELECT revision_id FROM path_time_members WHERE catalog_version < $version
            UNION ALL
            SELECT revision_id FROM path_time_members WHERE catalog_version > $version
            UNION ALL
            SELECT k.revision_id
            FROM file_copy_capture_times AS k INDEXED BY idx_capture_times_path_source
            WHERE k.source IN ('file_name', 'folder')
              AND NOT EXISTS (SELECT 1 FROM path_time_members AS p WHERE p.revision_id = k.revision_id)
        )
        SELECT c.minnex_item_id
        FROM stale AS s
        CROSS JOIN file_copies AS c ON c.active_revision_id = s.revision_id AND c.active_revision_id IS NOT NULL AND c.state = 'present'
        UNION
        SELECT m.id
        FROM stale AS s
        CROSS JOIN minnex_items AS m ON m.shown_revision_id = s.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL
        UNION
        SELECT m.id
        FROM stale AS s
        CROSS JOIN file_copies AS c ON c.active_revision_id = s.revision_id AND c.active_revision_id IS NOT NULL
        CROSS JOIN minnex_items AS m ON m.id = c.minnex_item_id
        WHERE m.shown_revision_id IS NULL AND m.canonical_file_copy_id = c.id
        ORDER BY 1;
        """;
    command.Parameters.AddWithValue("$version", PathTimes.RulesVersion);
    using var reader = command.ExecuteReader();
    var items = new List<string>();
    while (reader.Read())
    {
      items.Add(reader.GetString(0));
    }

    return items;
  }

  /// <summary>The member row of a revision as stored: its groups, classes, verdicts and provenance; null without one.</summary>
  public static PathTimeMember? ReadMember(SqliteConnection connection, string revisionId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.revision_id, p.file_copy_id, p.folder_unit, f.label, p.day_class, p.day_verdict, p.token, p.token_valid, p.token_class,
               p.token_offset_hours, p.token_verdict, p.name_unit, n.label, p.name_class, p.name_verdict, p.catalog_version, p.provenance
        FROM path_time_members AS p
        LEFT JOIN path_time_units AS f ON f.unit_key = p.folder_unit
        LEFT JOIN path_time_units AS n ON n.unit_key = p.name_unit
        WHERE p.revision_id = $revisionId;
        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    return new PathTimeMember(
        reader.GetString(0),
        reader.GetString(1),
        Text(2),
        Text(3),
        Text(4),
        Text(5),
        Text(6),
        reader.IsDBNull(7) ? null : reader.GetInt64(7) == 1,
        Text(8),
        reader.IsDBNull(9) ? null : reader.GetInt32(9),
        Text(10),
        Text(11),
        Text(12),
        Text(13),
        Text(14),
        reader.GetInt32(15),
        reader.GetString(16));
  }

  /// <summary>
  /// The most common whole-hour offset of a folder group's leading numbers and the pairs sharing it,
  /// read only when the numbers do not equal their camera times: an index probe over the members
  /// that show an offset.
  /// </summary>
  private static (int Hours, long Pairs)? OffsetMode(SqliteCommand command, string unitKey, PathTimeCounts counts)
  {
    if (counts.TokenCompared < PathTimeVerdicts.MinimumTokenPairs || counts.TokenAgree >= PathTimeVerdicts.CaptureShare * counts.TokenCompared)
    {
      return null;
    }

    command.Parameters.Clear();
    command.CommandText = """
        SELECT token_offset_hours, COUNT(*) FROM path_time_members INDEXED BY idx_path_time_members_offset
        WHERE folder_unit = $unit AND token_offset_hours IS NOT NULL
        GROUP BY token_offset_hours ORDER BY COUNT(*) DESC, token_offset_hours LIMIT 1;
        """;
    command.Parameters.AddWithValue("$unit", unitKey);
    (int, long)? mode = null;
    using (var reader = command.ExecuteReader())
    {
      if (reader.Read())
      {
        mode = (reader.GetInt32(0), reader.GetInt64(1));
      }
    }

    command.Parameters.Clear();
    return mode;
  }

  /// <summary>How a folder date is used under a day verdict: as a capture date, as a date that never conflicts, or as a bound.</summary>
  private static string DayUse(string verdict) => verdict switch
  {
    PathTimeVerdicts.Import => "bound",
    PathTimeVerdicts.Album or PathTimeVerdicts.Mixed => "quiet",
    _ => "capture",
  };

  /// <summary>How a file-name date is used under a name verdict: as a capture date, as a bound, or never.</summary>
  private static string NameUseOf(string verdict) => verdict switch
  {
    PathTimeVerdicts.Event => "bound",
    PathTimeVerdicts.Refuted => "never",
    _ => "capture",
  };

  private static string[] Others(IReadOnlyList<string> verdicts, string verdict) => verdicts.Where(value => value != verdict).ToArray();

  private static string[] OtherUses(IReadOnlyList<string> verdicts, string verdict, Func<string, string> use) =>
      verdicts.Where(value => use(value) != use(verdict)).ToArray();

  /// <summary>Adds the minnex items of a group's members whose stored verdict is one of <paramref name="others"/>.</summary>
  private static void AddOutdated(SqliteCommand command, SortedSet<string> outdated, string unitColumn, string verdictColumn, string unitKey, string[] others, string partial)
  {
    if (others.Length == 0)
    {
      return;
    }

    command.Parameters.Clear();
    var placeholders = string.Join(", ", others.Select((_, index) => string.Create(CultureInfo.InvariantCulture, $"$v{index}")));
    command.CommandText = $"""
        SELECT DISTINCT m.id
        FROM path_time_members AS p
        JOIN file_copy_revisions AS r ON r.id = p.revision_id
        JOIN file_copies AS c ON c.id = r.file_copy_id
        JOIN minnex_items AS m ON m.id = c.minnex_item_id
        WHERE p.{unitColumn} = $unit AND {partial} AND p.{verdictColumn} IN ({placeholders})
          AND p.revision_id = COALESCE(m.shown_revision_id, (SELECT active_revision_id FROM file_copies WHERE id = m.canonical_file_copy_id));
        """;
    command.Parameters.AddWithValue("$unit", unitKey);
    for (var index = 0; index < others.Length; index++)
    {
      command.Parameters.AddWithValue(string.Create(CultureInfo.InvariantCulture, $"$v{index}"), others[index]);
    }

    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        outdated.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
  }

  private static void ReadUnits(SqliteCommand command, HashSet<string> units)
  {
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        for (var ordinal = 0; ordinal < 2; ordinal++)
        {
          if (!reader.IsDBNull(ordinal))
          {
            units.Add(reader.GetString(ordinal));
          }
        }
      }
    }

    command.Parameters.Clear();
  }

  private static object Db(string? value) => value is null ? DBNull.Value : value;
}

/// <summary>
/// The checks of path dates read in one batch: group states, folder series and camera proofs, each
/// read once per batch with an indexed query on the given connection (a lane's read connection, or
/// the write transaction's command).
/// </summary>
public sealed class PathTimeLookup : IPathTimeLookup
{
  private readonly Func<SqliteCommand> commandFactory;
  private readonly bool ownsCommands;
  private readonly Dictionary<string, PathTimeUnit> units = new(StringComparer.Ordinal);
  private readonly Dictionary<(string, string, DateOnly?), SeriesCheck> series = new();
  private readonly Dictionary<string, bool> cameras = new(StringComparer.Ordinal);

  /// <summary>Checks read on a connection; each query uses its own command.</summary>
  public PathTimeLookup(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    commandFactory = connection.CreateCommand;
    ownsCommands = true;
  }

  /// <summary>Checks read with the caller's command, inside its transaction.</summary>
  public PathTimeLookup(SqliteCommand command)
  {
    ArgumentNullException.ThrowIfNull(command);
    commandFactory = () => command;
    ownsCommands = false;
  }

  public PathTimeUnit Unit(string unitKey)
  {
    if (!units.TryGetValue(unitKey, out var unit))
    {
      unit = Use(command => PathTimeStore.ReadUnit(command, unitKey)) ?? PathTimeUnit.None(unitKey);
      units[unitKey] = unit;
    }

    return unit;
  }

  public SeriesCheck Series(string sourceFolderId, string folderKey, DateOnly? folderDay)
  {
    if (!series.TryGetValue((sourceFolderId, folderKey, folderDay), out var check))
    {
      check = Use(command => FileNameTimes.Series(PresentNames(command, sourceFolderId, folderKey), folderDay));
      series[(sourceFolderId, folderKey, folderDay)] = check;
    }

    return check;
  }

  public bool CameraProven(string cameraKey)
  {
    if (!cameras.TryGetValue(cameraKey, out var proven))
    {
      proven = Use(command => FileNameTimeStore.Proven(command, cameraKey));
      cameras[cameraKey] = proven;
    }

    return proven;
  }

  /// <summary>The names of the file copies present in one folder of a source folder: one probe of the present-path index.</summary>
  public static IReadOnlyList<string> PresentNames(SqliteCommand command, string sourceFolderId, string folderKey)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        SELECT relative_path FROM file_copies
        WHERE source_folder_id = $sourceFolderId AND folder_key = $folderKey AND state = 'present';
        """;
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$folderKey", folderKey);
    var names = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        names.Add(PathKeys.Split(reader.GetString(0)).Name);
      }
    }

    command.Parameters.Clear();
    return names;
  }

  private T Use<T>(Func<SqliteCommand, T> read)
  {
    var command = commandFactory();
    try
    {
      return read(command);
    }
    finally
    {
      if (ownsCommands)
      {
        command.Dispose();
      }
    }
  }
}
