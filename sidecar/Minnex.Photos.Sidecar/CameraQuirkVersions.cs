using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Brings a library up to the current camera rules (<see cref="CameraQuirks"/>,
/// <see cref="CaptureProfiles.MappingVersion"/>) and path date rules (<see cref="PathTimes"/>): the
/// minnex items with a copy whose capture profile another mapping version classified are classified
/// again, and those with a copy whose capture time followed file-name time rules of another quirks
/// version, or path date rules of another catalog version, are dated again. Both run as engine
/// derivations in the background, which derive every copy of each item; the library stays usable
/// meanwhile.
/// </summary>
internal static class CameraQuirkVersions
{
  internal const string CameraMappingRuleKey = "rules.camera_mapping";
  internal const string FileNameDatesRuleKey = "rules.file_name_dates";
  internal const string FolderDatesRuleKey = "rules.folder_dates";

  /// <summary>
  /// Runs each startup rule-version check only when its persisted version in <c>library_settings</c>
  /// differs from the current rule version, opening short per-check read connections and persisting
  /// the swept version afterward so unchanged startups skip in under 1 ms.
  /// </summary>
  public static (int Profiles, int NameTimes) RequestStaleIfVersionChanged(string databasePath, EngineDerivationRequests requests)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(requests);
    int? savedMapping;
    int? savedNameDates;
    int? savedFolderDates;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      savedMapping = ReadRuleVersion(connection, CameraMappingRuleKey);
      savedNameDates = ReadRuleVersion(connection, FileNameDatesRuleKey);
      savedFolderDates = ReadRuleVersion(connection, FolderDatesRuleKey);
    }

    var profileCount = 0;
    var reresolved = new HashSet<string>(StringComparer.Ordinal);
    if (savedMapping != CaptureProfiles.MappingVersion)
    {
      IReadOnlyList<string> profiles;
      var mapperChanged = savedMapping is null || (savedMapping.Value / 1_000_000) != MetadataEvidenceMapper.Version;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        profiles = StaleProfiles(connection);
        if (mapperChanged && profiles.Count > 0)
        {
          reresolved.UnionWith(SidecarAffectedItems(connection, profiles));
        }
      }

      if (reresolved.Count > 0)
      {
        requests.Request(
            EngineDerivationRequests.FileNameTimes,
            reresolved.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            EngineReason.ForRules(EngineDerivationRequests.FileNameTimes, "resolution_mapping", MetadataEvidenceMapper.Version));
      }

      var profileOnly = reresolved.Count == 0 ? profiles : profiles.Where(id => !reresolved.Contains(id)).ToArray();
      if (profileOnly.Count > 0)
      {
        requests.Request(EngineDerivationRequests.CaptureProfile, profileOnly, EngineReason.ForRules(EngineDerivationRequests.CaptureProfile, "camera_rules", CaptureProfiles.MappingVersion));
      }

      WriteRuleVersion(databasePath, CameraMappingRuleKey, CaptureProfiles.MappingVersion);
      profileCount = profiles.Count;
    }

    var named = new HashSet<string>(reresolved, StringComparer.Ordinal);
    var nameTimeCount = reresolved.Count;
    if (savedNameDates != CameraQuirks.Version)
    {
      IReadOnlyList<string> nameTimes;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        nameTimes = FileNameTimeStore.OfOtherVersions(connection);
      }

      named.UnionWith(nameTimes);
      if (nameTimes.Count > 0)
      {
        requests.Request(EngineDerivationRequests.FileNameTimes, nameTimes, EngineReason.ForRules(EngineDerivationRequests.FileNameTimes, "file_name_dates", CameraQuirks.Version));
      }

      WriteRuleVersion(databasePath, FileNameDatesRuleKey, CameraQuirks.Version);
      nameTimeCount += nameTimes.Count;
    }

    if (savedFolderDates != PathTimes.RulesVersion)
    {
      string[] pathTimes;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        pathTimes = PathTimeStore.OfOtherVersions(connection).Where(id => !named.Contains(id)).ToArray();
      }

      if (pathTimes.Length > 0)
      {
        requests.Request(EngineDerivationRequests.FileNameTimes, pathTimes, EngineReason.ForRules(EngineDerivationRequests.FileNameTimes, "folder_dates", PathTimes.RulesVersion));
      }

      WriteRuleVersion(databasePath, FolderDatesRuleKey, PathTimes.RulesVersion);
      nameTimeCount += pathTimes.Length;
    }

    return (profileCount, nameTimeCount);
  }

  /// <summary>
  /// Asks for the derivations of every minnex item that older camera rules derived, each for the rules that changed:
  /// the capture profiles (<c>camera_rules</c>), the times read from file names (<c>file_name_dates</c>) and those read
  /// from folders and names by the path date rules (<c>folder_dates</c>); an item both changed is dated once. Returns
  /// how many items each derivation asks for.
  /// </summary>
  public static (int Profiles, int NameTimes) RequestStale(SqliteConnection connection, EngineDerivationRequests requests)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(requests);
    var profiles = StaleProfiles(connection);
    var nameTimes = FileNameTimeStore.OfOtherVersions(connection);
    var named = nameTimes.ToHashSet(StringComparer.Ordinal);
    var pathTimes = PathTimeStore.OfOtherVersions(connection).Where(id => !named.Contains(id)).ToArray();
    if (profiles.Count > 0)
    {
      requests.Request(EngineDerivationRequests.CaptureProfile, profiles, EngineReason.ForRules(EngineDerivationRequests.CaptureProfile, "camera_rules", CaptureProfiles.MappingVersion));
    }

    if (nameTimes.Count > 0)
    {
      requests.Request(EngineDerivationRequests.FileNameTimes, nameTimes, EngineReason.ForRules(EngineDerivationRequests.FileNameTimes, "file_name_dates", CameraQuirks.Version));
    }

    if (pathTimes.Length > 0)
    {
      requests.Request(EngineDerivationRequests.FileNameTimes, pathTimes, EngineReason.ForRules(EngineDerivationRequests.FileNameTimes, "folder_dates", PathTimes.RulesVersion));
    }

    return (profiles.Count, nameTimes.Count + pathTimes.Length);
  }

  /// <summary>
  /// The minnex items with a present copy, or a shown revision, whose capture profile another mapping
  /// version classified. The shown revision counts for an item whose copies are all missing.
  /// </summary>
  public static IReadOnlyList<string> StaleProfiles(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        WITH stale(revision_id) AS (
            SELECT revision_id FROM capture_profiles WHERE mapping_version < $version
            UNION ALL
            SELECT revision_id FROM capture_profiles WHERE mapping_version > $version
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
    command.Parameters.AddWithValue("$version", CaptureProfiles.MappingVersion);
    using var reader = command.ExecuteReader();
    var items = new List<string>();
    while (reader.Read())
    {
      items.Add(reader.GetString(0));
    }

    return items;
  }

  internal const string SidecarAffectedItemsSql = """
      SELECT DISTINCT c.minnex_item_id
      FROM file_copies AS c
      LEFT JOIN apple_photos_records AS a ON a.revision_id = c.active_revision_id
      LEFT JOIN file_copy_capture_times AS t ON t.revision_id = c.active_revision_id
      WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids))
        AND c.active_revision_id IS NOT NULL
        AND (a.revision_id IS NOT NULL
             OR t.source = 'sidecar'
             OR t.source_key LIKE 'osxphotos:%'
             OR t.source_key LIKE 'takeout:%'
             OR t.source_key LIKE 'apple_%'
             OR t.source_key LIKE 'aperture_library:%'
             OR t.source_key LIKE 'XMP%'
             OR t.source_key LIKE 'EXIF:%');
      """;

  /// <summary>
  /// Among stale-mapping items, those whose active copy carries an Apple Photos record or a sidecar-sourced
  /// capture timestamp so changing mapping and sidecar rules triggers re-resolution as well as reclassification.
  /// </summary>
  internal static IReadOnlyList<string> SidecarAffectedItems(SqliteConnection connection, IReadOnlyList<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var affected = new HashSet<string>(StringComparer.Ordinal);
    foreach (var chunk in minnexItemIds.Chunk(2_000))
    {
      using var command = connection.CreateCommand();
      command.CommandText = SidecarAffectedItemsSql;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(chunk));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        affected.Add(reader.GetString(0));
      }
    }

    return affected.OrderBy(id => id, StringComparer.Ordinal).ToArray();
  }

  internal static int? ReadRuleVersion(SqliteConnection connection, string key)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", key);
    return command.ExecuteScalar() is string raw && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
        ? version
        : null;
  }

  internal static void WriteRuleVersion(string databasePath, string key, int version)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO library_settings (key, value, change_id, updated_at)
        VALUES ($key, $value, 'engine', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
        ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
        """;
    command.Parameters.AddWithValue("$key", key);
    command.Parameters.AddWithValue("$value", version.ToString(CultureInfo.InvariantCulture));
    command.ExecuteNonQuery();
    PipelineSqlite.NoteCommit(connection, databasePath);
  }
}
