using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A folder the user added once, with its path compare rule and the names above its root.</summary>
public sealed record SourceFolderRow(
    string Id,
    string Name,
    string RootName,
    bool IgnoresCase,
    IReadOnlyList<string> ParentFolderNames,
    string? RetiredIntoId,
    string? RetiredPrefix,
    string CreatedAt);

/// <summary>Where a source folder's root is on one host.</summary>
public sealed record SourceFolderLocationRow(
    string SourceFolderId,
    string HostId,
    string RootPath,
    string? VolumeId,
    string FileSystem,
    string IdReliability,
    string? LastConnectedAt,
    string? LastCompleteScanAt);

/// <summary>Whether a source folder can be scanned on this host now, and why not.</summary>
public enum SourceFolderConnection
{
  Connected,

  /// <summary>No location on this host.</summary>
  NoLocation,

  /// <summary>The root does not exist.</summary>
  RootMissing,

  /// <summary>The root exists but holds no entries, such as an unmounted mount point.</summary>
  RootEmpty,

  /// <summary>The root is on another volume than the location records.</summary>
  OtherVolume,
}

/// <summary>A selected folder resolved to a source folder: an existing one, or one to create.</summary>
/// <param name="Created">A new source folder that the commit inserts with its location.</param>
/// <param name="AbsorbedSourceFolderIds">Existing source folders below the new root, whose file copies move into it.</param>
public sealed record SourceFolderSelection(
    int Position,
    string SelectedPath,
    SourceFolderRow SourceFolder,
    SourceFolderLocationRow Location,
    string RelativeRoot,
    bool Created,
    IReadOnlyList<SourceFolderRow> AbsorbedSourceFolders);

/// <summary>
/// Source folders and their locations on this host: reading them, resolving a selected folder to
/// one, and the connection state of each.
/// </summary>
public static class SourceFolders
{
  public const string IdPrefix = "source_folder_";
  public const int MaxParentFolderNames = 3;

  private const string SelectFolderSql = """
      SELECT id, name, root_name, ignores_case, parent_folder_names, retired_into_id, retired_prefix, created_at
      FROM source_folders
      """;

  private const string SelectLocationSql = """
      SELECT source_folder_id, host_id, root_path, volume_id, file_system, id_reliability, last_connected_at, last_complete_scan_at
      FROM source_folder_locations
      """;

  private static readonly StringComparison HostPathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

  /// <summary>Every source folder that was not absorbed into another, in id order.</summary>
  public static IReadOnlyList<SourceFolderRow> ListActive(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = SelectFolderSql + " WHERE retired_into_id IS NULL ORDER BY id;";
    return ReadFolders(command);
  }

  public static SourceFolderRow? Find(SqliteConnection connection, string sourceFolderId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = SelectFolderSql + " WHERE id = $id;";
    command.Parameters.AddWithValue("$id", sourceFolderId);
    return ReadFolders(command).FirstOrDefault();
  }

  /// <summary>The location of every source folder on <paramref name="hostId"/>, keyed by source folder id.</summary>
  public static IReadOnlyDictionary<string, SourceFolderLocationRow> ListLocations(SqliteConnection connection, string hostId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = SelectLocationSql + " WHERE host_id = $hostId;";
    command.Parameters.AddWithValue("$hostId", hostId);
    var locations = new Dictionary<string, SourceFolderLocationRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var location = ReadLocation(reader);
      locations[location.SourceFolderId] = location;
    }

    return locations;
  }

  public static SourceFolderLocationRow? FindLocation(SqliteConnection connection, string sourceFolderId, string hostId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = SelectLocationSql + " WHERE source_folder_id = $sourceFolderId AND host_id = $hostId;";
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$hostId", hostId);
    using var reader = command.ExecuteReader();
    return reader.Read() ? ReadLocation(reader) : null;
  }

  /// <summary>
  /// The connection state of a source folder on this host: connected when a location exists, its
  /// root exists and is not empty, and its volume id matches the location's (or it has none).
  /// </summary>
  public static SourceFolderConnection ConnectionOf(SourceFolderLocationRow? location)
  {
    if (location is null)
    {
      return SourceFolderConnection.NoLocation;
    }

    try
    {
      if (!Directory.Exists(location.RootPath))
      {
        return SourceFolderConnection.RootMissing;
      }

      if (!Directory.EnumerateFileSystemEntries(location.RootPath).Any())
      {
        return SourceFolderConnection.RootEmpty;
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
    {
      return SourceFolderConnection.RootMissing;
    }

    if (location.VolumeId is not null && FileSystemListing.ReadVolume(location.RootPath).VolumeId is { } volumeId
        && !string.Equals(volumeId, location.VolumeId, StringComparison.Ordinal))
    {
      return SourceFolderConnection.OtherVolume;
    }

    return SourceFolderConnection.Connected;
  }

  /// <summary>
  /// Resolves a selected folder on this host: a folder at or inside a source folder's location is
  /// that source folder (with the selected subfolder as the relative root); otherwise a new source
  /// folder is made for it, which absorbs the source folders whose roots lie below it.
  /// </summary>
  public static SourceFolderSelection Resolve(
      SqliteConnection connection,
      int position,
      string selectedPath,
      string hostId,
      Func<string> idFactory,
      DateTimeOffset now)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(selectedPath);
    var folderPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedPath));
    var folders = ListActive(connection).ToDictionary(folder => folder.Id, StringComparer.Ordinal);
    var locations = ListLocations(connection, hostId);

    // The deepest root that holds the folder wins, so nested roots of absorbed folders never match.
    SourceFolderSelection? containing = null;
    foreach (var location in locations.Values.OrderByDescending(location => location.RootPath.Length))
    {
      if (!folders.TryGetValue(location.SourceFolderId, out var folder))
      {
        continue;
      }

      if (RelativeTo(location.RootPath, folderPath) is { } relativeRoot)
      {
        containing = new SourceFolderSelection(position, selectedPath, folder, location, relativeRoot, false, Array.Empty<SourceFolderRow>());
        break;
      }
    }

    if (containing is not null)
    {
      return containing;
    }

    var volume = FileSystemListing.ReadVolume(folderPath);
    var rootName = Path.GetFileName(folderPath);
    var created = new SourceFolderRow(
        idFactory(),
        string.IsNullOrEmpty(rootName) ? folderPath : rootName,
        rootName,
        FileSystemListing.IgnoresCase(folderPath),
        ParentFolderNames(folderPath),
        null,
        null,
        FormatTimestamp(now));
    var createdLocation = new SourceFolderLocationRow(created.Id, hostId, folderPath, volume.VolumeId, volume.FileSystem, volume.IdReliability, FormatTimestamp(now), null);
    var absorbed = locations.Values
        .Where(location => folders.ContainsKey(location.SourceFolderId) && RelativeTo(folderPath, location.RootPath) is { Length: > 0 })
        .Select(location => folders[location.SourceFolderId])
        .OrderBy(folder => folder.Id, StringComparer.Ordinal)
        .ToArray();
    return new SourceFolderSelection(position, selectedPath, created, createdLocation, string.Empty, true, absorbed);
  }

  /// <summary>
  /// Inserts a new source folder and its location, and moves the file copies of the absorbed
  /// source folders into it with the subfolder prefix added to their paths; the absorbed folders
  /// are retired and resolve to the new one. Ids of file copies and minnex items do not change.
  /// </summary>
  public static void Insert(SqliteCommand command, SourceFolderSelection selection, IReadOnlyDictionary<string, SourceFolderLocationRow> absorbedLocations)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(selection);
    var folder = selection.SourceFolder;
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO source_folders (id, name, root_name, ignores_case, parent_folder_names, created_at)
        VALUES ($id, $name, $rootName, $ignoresCase, $parentFolderNames, $createdAt);
        """;
    command.Parameters.AddWithValue("$id", folder.Id);
    command.Parameters.AddWithValue("$name", folder.Name);
    command.Parameters.AddWithValue("$rootName", folder.RootName);
    command.Parameters.AddWithValue("$ignoresCase", folder.IgnoresCase ? 1 : 0);
    command.Parameters.AddWithValue("$parentFolderNames", JsonSerializer.Serialize(folder.ParentFolderNames));
    command.Parameters.AddWithValue("$createdAt", folder.CreatedAt);
    command.ExecuteNonQuery();
    UpsertLocation(command, selection.Location);

    foreach (var absorbed in selection.AbsorbedSourceFolders)
    {
      var prefix = RelativeTo(selection.Location.RootPath, absorbedLocations[absorbed.Id].RootPath)!;
      AbsorbInto(command, absorbed, folder, prefix);
    }

    command.Parameters.Clear();
  }

  /// <summary>Writes a source folder's location on its host, replacing the earlier one.</summary>
  public static void UpsertLocation(SqliteCommand command, SourceFolderLocationRow location)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(location);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO source_folder_locations (source_folder_id, host_id, root_path, volume_id, file_system, id_reliability, last_connected_at, last_complete_scan_at)
        VALUES ($sourceFolderId, $hostId, $rootPath, $volumeId, $fileSystem, $idReliability, $lastConnectedAt, $lastCompleteScanAt)
        ON CONFLICT (source_folder_id, host_id) DO UPDATE SET
            root_path = excluded.root_path,
            volume_id = excluded.volume_id,
            file_system = excluded.file_system,
            id_reliability = excluded.id_reliability,
            last_connected_at = excluded.last_connected_at,
            last_complete_scan_at = excluded.last_complete_scan_at;
        """;
    command.Parameters.AddWithValue("$sourceFolderId", location.SourceFolderId);
    command.Parameters.AddWithValue("$hostId", location.HostId);
    command.Parameters.AddWithValue("$rootPath", location.RootPath);
    command.Parameters.AddWithValue("$volumeId", (object?)location.VolumeId ?? DBNull.Value);
    command.Parameters.AddWithValue("$fileSystem", location.FileSystem);
    command.Parameters.AddWithValue("$idReliability", location.IdReliability);
    command.Parameters.AddWithValue("$lastConnectedAt", (object?)location.LastConnectedAt ?? DBNull.Value);
    command.Parameters.AddWithValue("$lastCompleteScanAt", (object?)location.LastCompleteScanAt ?? DBNull.Value);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>Records a complete scan of a source folder on a host; it is also the last-seen time of every current path.</summary>
  public static void RecordCompleteScan(SqliteCommand command, string sourceFolderId, string hostId, string at)
  {
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE source_folder_locations
        SET last_complete_scan_at = $at, last_connected_at = $at
        WHERE source_folder_id = $sourceFolderId AND host_id = $hostId;
        """;
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$hostId", hostId);
    command.Parameters.AddWithValue("$at", at);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// The path of <paramref name="path"/> relative to <paramref name="root"/> with '/' separators:
  /// '' for the root itself, null when the path is not at or below the root.
  /// </summary>
  public static string? RelativeTo(string root, string path)
  {
    var trimmedRoot = Path.TrimEndingDirectorySeparator(root);
    var trimmedPath = Path.TrimEndingDirectorySeparator(path);
    if (string.Equals(trimmedRoot, trimmedPath, HostPathComparison))
    {
      return string.Empty;
    }

    var prefix = trimmedRoot + Path.DirectorySeparatorChar;
    return trimmedPath.StartsWith(prefix, HostPathComparison) ? PathKeys.ToRelative(trimmedPath[prefix.Length..]) : null;
  }

  /// <summary>The names of up to three folders above a root, nearest first.</summary>
  public static IReadOnlyList<string> ParentFolderNames(string rootPath)
  {
    var names = new List<string>(MaxParentFolderNames);
    var current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(rootPath));
    while (current is not null && names.Count < MaxParentFolderNames)
    {
      var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(current));
      if (string.IsNullOrEmpty(name))
      {
        break;
      }

      names.Add(name);
      current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
    }

    return names;
  }

  private static void AbsorbInto(SqliteCommand command, SourceFolderRow absorbed, SourceFolderRow into, string prefix)
  {
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$absorbedId", absorbed.Id);
    command.Parameters.AddWithValue("$intoId", into.Id);
    command.Parameters.AddWithValue("$prefix", prefix);
    command.Parameters.AddWithValue("$prefixKey", PathKeys.Key(prefix, into.IgnoresCase));

    // Left-out folders move first, so the file copies stay in them.
    command.CommandText = """
        UPDATE OR REPLACE left_out_folders
        SET source_folder_id = $intoId,
            folder_key = CASE WHEN folder_key = '' THEN $prefixKey ELSE $prefixKey || '/' || folder_key END
        WHERE source_folder_id = $absorbedId;
        """;
    command.ExecuteNonQuery();

    command.CommandText = """
        UPDATE OR REPLACE catalogues
        SET source_folder_id = $intoId,
            relative_path = CASE WHEN relative_path = '' THEN $prefix ELSE $prefix || '/' || relative_path END
        WHERE source_folder_id = $absorbedId;
        """;
    command.ExecuteNonQuery();

    // The files that hold no photo or video are forgotten: the next scan of the new source folder checks them again.
    command.CommandText = "DELETE FROM not_media_files WHERE source_folder_id = $absorbedId;";
    command.ExecuteNonQuery();

    // Path keys are rebuilt with the new source folder's case rule when the rules differ.
    var rebuildKeys = absorbed.IgnoresCase != into.IgnoresCase;
    command.CommandText = rebuildKeys
        ? """
          SELECT id, relative_path FROM file_copies WHERE source_folder_id = $absorbedId;
          """
        : """
          UPDATE file_copies
          SET source_folder_id = $intoId,
              relative_path = $prefix || '/' || relative_path,
              folder_key = CASE WHEN folder_key = '' THEN $prefixKey ELSE $prefixKey || '/' || folder_key END
          WHERE source_folder_id = $absorbedId;
          """;
    if (rebuildKeys)
    {
      var copies = new List<(string Id, string RelativePath)>();
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          copies.Add((reader.GetString(0), reader.GetString(1)));
        }
      }

      command.CommandText = """
          UPDATE file_copies
          SET source_folder_id = $intoId, relative_path = $relativePath, folder_key = $folderKey, name_key = $nameKey
          WHERE id = $id;
          """;
      var id = command.Parameters.Add("$id", SqliteType.Text);
      var relativePath = command.Parameters.Add("$relativePath", SqliteType.Text);
      var folderKey = command.Parameters.Add("$folderKey", SqliteType.Text);
      var nameKey = command.Parameters.Add("$nameKey", SqliteType.Text);
      foreach (var copy in copies)
      {
        var path = $"{prefix}/{copy.RelativePath}";
        var keys = PathKeys.Keys(path, into.IgnoresCase);
        id.Value = copy.Id;
        relativePath.Value = path;
        folderKey.Value = keys.FolderKey;
        nameKey.Value = keys.NameKey;
        command.ExecuteNonQuery();
      }
    }
    else
    {
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        UPDATE file_copy_paths
        SET source_folder_id = $intoId, relative_path = $prefix || '/' || relative_path
        WHERE source_folder_id = $absorbedId;
        UPDATE source_folders SET retired_into_id = $intoId, retired_prefix = $prefix WHERE id = $absorbedId;
        DELETE FROM source_folder_locations WHERE source_folder_id = $absorbedId;
        """;
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  private static IReadOnlyList<SourceFolderRow> ReadFolders(SqliteCommand command)
  {
    var folders = new List<SourceFolderRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      folders.Add(new SourceFolderRow(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.GetInt32(3) == 1,
          JsonSerializer.Deserialize<string[]>(reader.GetString(4)) ?? Array.Empty<string>(),
          reader.IsDBNull(5) ? null : reader.GetString(5),
          reader.IsDBNull(6) ? null : reader.GetString(6),
          reader.GetString(7)));
    }

    return folders;
  }

  private static SourceFolderLocationRow ReadLocation(SqliteDataReader reader) => new(
      reader.GetString(0),
      reader.GetString(1),
      reader.GetString(2),
      reader.IsDBNull(3) ? null : reader.GetString(3),
      reader.GetString(4),
      reader.GetString(5),
      reader.IsDBNull(6) ? null : reader.GetString(6),
      reader.IsDBNull(7) ? null : reader.GetString(7));

  internal static string FormatTimestamp(DateTimeOffset value) =>
      value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
