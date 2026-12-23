using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One kind of catalogue: a file or a folder in a source folder that holds the records of many files.
/// </summary>
internal interface ICatalogueReader
{
  string Kind { get; }

  bool IsCatalogue(string name, bool isFolder);

  /// <summary>Folders directly inside the catalogue folder that hold previews or thumbnails. Empty for a catalogue file.</summary>
  IReadOnlyList<string> PreviewFolderNames { get; }

  /// <summary>The files the reader reads, relative to the catalogue, with '/' separators.</summary>
  IReadOnlyList<string> RecordFiles { get; }

  CatalogueRead Read(string catalogueAbsolutePath, CancellationToken cancellationToken);
}

internal sealed record CatalogueRead(string? Problem, IReadOnlyList<CatalogueRecord> Records);

/// <summary>
/// One record from a catalogue: its record id, its path inside the catalogue folder (with '/' separators) or its path
/// outside the catalogue folder as the record names it, and its values as the catalogue holds them.
/// </summary>
internal sealed record CatalogueRecord(string RecordId, string? InsidePath, string? OutsidePath, JsonElement Values);

/// <summary>A catalogue recorded for a source folder, with its host path when the source folder is connected here.</summary>
internal sealed record CatalogueLocation(
    string SourceFolderId,
    string RelativePath,
    string Kind,
    string SourceFolderRoot,
    bool SourceFolderIgnoresCase)
{
  public string AbsolutePath => RelativePath.Length == 0
      ? SourceFolderRoot
      : PathKeys.ToAbsolute(SourceFolderRoot, RelativePath);

  public string FolderName => CatalogueReaders.FolderName(SourceFolderRoot, RelativePath);
}

internal static class CatalogueReaders
{
  public static IReadOnlyList<ICatalogueReader> All { get; } = new ICatalogueReader[]
  {
    new ApertureLibraryReader(),
  };

  /// <summary>
  /// The bare folder name of a catalogue at <paramref name="relativePath"/> under <paramref name="rootPath"/>
  /// (handling the case where the source folder root itself is the catalogue).
  /// </summary>
  public static string FolderName(string rootPath, string relativePath) =>
      relativePath.Length == 0
          ? Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
          : Path.GetFileName(relativePath.Replace('/', Path.DirectorySeparatorChar));

  public static ICatalogueReader? Of(string name, bool isFolder)
  {
    if (string.IsNullOrEmpty(name))
    {
      return null;
    }

    foreach (var reader in All)
    {
      if (reader.IsCatalogue(name, isFolder))
      {
        return reader;
      }
    }

    return null;
  }

  public static ICatalogueReader? ByKind(string kind)
  {
    foreach (var reader in All)
    {
      if (string.Equals(reader.Kind, kind, StringComparison.Ordinal))
      {
        return reader;
      }
    }

    return null;
  }

  /// <summary>
  /// The nearest folder of a relative path that is a catalogue folder: its relative path and reader, or null.
  /// When <paramref name="rootFolderName"/> is provided and no folder inside <paramref name="relativePath"/> is a
  /// catalogue, checks whether the source folder root itself is a catalogue folder (returning empty relative path).
  /// </summary>
  public static (string CatalogueRelativePath, ICatalogueReader Reader)? Enclosing(string relativePath, string? rootFolderName = null)
  {
    if (!string.IsNullOrEmpty(relativePath))
    {
      var normalized = relativePath.Replace('\\', '/');
      var slash = normalized.LastIndexOf('/');
      while (slash > 0)
      {
        var folderPath = normalized[..slash];
        var previousSlash = folderPath.LastIndexOf('/');
        var folderName = previousSlash >= 0 ? folderPath[(previousSlash + 1)..] : folderPath;
        if (Of(folderName, isFolder: true) is { } reader)
        {
          return (folderPath, reader);
        }

        slash = previousSlash;
      }
    }

    if (!string.IsNullOrEmpty(rootFolderName) && Of(rootFolderName, isFolder: true) is { } rootReader)
    {
      return (string.Empty, rootReader);
    }

    return null;
  }

  /// <summary>
  /// Whether <paramref name="relativePath"/> names a record file of a catalogue folder (letter case ignored).
  /// Rejects rooted paths and traversal segments. When <paramref name="rootFolderName"/> is provided and is itself
  /// a catalogue folder, also checks <paramref name="relativePath"/> directly against its <see cref="ICatalogueReader.RecordFiles"/>.
  /// </summary>
  public static bool IsRecordFile(string relativePath, string? rootFolderName = null)
  {
    if (string.IsNullOrWhiteSpace(relativePath)
        || relativePath.StartsWith('/')
        || relativePath.StartsWith('\\')
        || Path.IsPathRooted(relativePath)
        || !TryNormalizeSafePath(relativePath, out var normalized))
    {
      return false;
    }

    var segments = normalized.Split('/');
    for (var i = 0; i < segments.Length - 1; i++)
    {
      if (Of(segments[i], isFolder: true) is { } reader)
      {
        var remainder = string.Join('/', segments[(i + 1)..]);
        if (MatchesRecordFile(reader, remainder))
        {
          return true;
        }
      }
    }

    if (!string.IsNullOrEmpty(rootFolderName)
        && Of(rootFolderName, isFolder: true) is { } rootReader
        && MatchesRecordFile(rootReader, normalized))
    {
      return true;
    }

    return false;
  }

  /// <summary>
  /// Resolves a safe relative record-file path inside <paramref name="catalogueRoot"/> and returns its <see cref="FileInfo"/>
  /// when the file exists and neither the file nor any intermediate directory links outside <paramref name="catalogueRoot"/>.
  /// </summary>
  internal static FileInfo? ResolveInsideRoot(string catalogueRoot, string relativePath)
  {
    if (string.IsNullOrWhiteSpace(catalogueRoot)
        || string.IsNullOrWhiteSpace(relativePath)
        || relativePath.StartsWith('/')
        || relativePath.StartsWith('\\')
        || Path.IsPathRooted(relativePath)
        || !TryNormalizeSafePath(relativePath, out var normalized))
    {
      return null;
    }

    var fullRoot = Path.GetFullPath(catalogueRoot);
    var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
        ? fullRoot
        : fullRoot + Path.DirectorySeparatorChar;
    var segments = normalized.Split('/');
    var current = fullRoot;
    for (var i = 0; i < segments.Length; i++)
    {
      current = Path.GetFullPath(Path.Combine(current, segments[i]));
      if (!current.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
      {
        return null;
      }

      var isLast = i == segments.Length - 1;
      if (isLast)
      {
        var fileInfo = new FileInfo(current);
        if (!fileInfo.Exists || !IsWithinRootIfLink(fileInfo, rootWithSeparator))
        {
          return null;
        }

        return fileInfo;
      }

      var dirInfo = new DirectoryInfo(current);
      if (!dirInfo.Exists || !IsWithinRootIfLink(dirInfo, rootWithSeparator))
      {
        return null;
      }
    }

    return null;
  }

  private static bool MatchesRecordFile(ICatalogueReader reader, string relativeToCatalogue)
  {
    foreach (var recordFile in reader.RecordFiles)
    {
      if (string.Equals(recordFile, relativeToCatalogue, StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }
    }

    return false;
  }

  private static bool IsWithinRootIfLink(FileSystemInfo info, string rootWithSeparator)
  {
    if (info.LinkTarget is null)
    {
      return true;
    }

    var target = info.ResolveLinkTarget(returnFinalTarget: true);
    if (target is null)
    {
      return false;
    }

    var resolved = Path.GetFullPath(target.FullName);
    return resolved.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>
  /// Whether a file at <paramref name="fileRelativePath"/> matches an outside path recorded by a catalogue at
  /// <paramref name="catalogueRelativePath"/>. Rejects invalid or traversal paths and files inside the catalogue folder.
  /// </summary>
  public static bool MatchesOutsidePath(
      string catalogueRelativePath,
      string outsidePath,
      string fileRelativePath,
      bool ignoresCase,
      bool sameSourceFolder = true)
  {
    if (!TrySplitSafeRelativePath(outsidePath, out var outsideSegments)
        || !TrySplitSafeRelativePath(fileRelativePath, out var fileSegments))
    {
      return false;
    }

    if (sameSourceFolder)
    {
      if (catalogueRelativePath.Length == 0)
      {
        return false;
      }

      var cataloguePrefixKey = PathKeys.Key(catalogueRelativePath, ignoresCase) + "/";
      var fileKey = PathKeys.Key(fileRelativePath, ignoresCase);
      if (fileKey.StartsWith(cataloguePrefixKey, StringComparison.Ordinal))
      {
        return false;
      }
    }

    if (!sameSourceFolder)
    {
      return outsideSegments.Length >= 2
          && fileSegments.Length >= 2
          && EndsWithSegments(outsideSegments, fileSegments, ignoresCase);
    }

    if (fileSegments.Length >= 2 && EndsWithSegments(outsideSegments, fileSegments, ignoresCase))
    {
      return true;
    }

    var parentSlash = catalogueRelativePath.LastIndexOf('/');
    string[]? belowSegments = null;
    if (parentSlash < 0)
    {
      belowSegments = fileSegments;
    }
    else
    {
      var parentPrefix = catalogueRelativePath[..parentSlash];
      var parentPrefixKey = PathKeys.Key(parentPrefix, ignoresCase) + "/";
      var fileKey = PathKeys.Key(fileRelativePath, ignoresCase);
      if (fileKey.StartsWith(parentPrefixKey, StringComparison.Ordinal))
      {
        var belowParent = fileRelativePath[(parentPrefix.Length + 1)..];
        if (TrySplitSafeRelativePath(belowParent, out var splitBelow))
        {
          belowSegments = splitBelow;
        }
      }
    }

    if (belowSegments is not null)
    {
      var exactFullMatch = belowSegments.Length == outsideSegments.Length;
      if ((belowSegments.Length >= 2 || exactFullMatch)
          && EndsWithSegments(outsideSegments, belowSegments, ignoresCase))
      {
        return true;
      }
    }

    return false;
  }

  internal static bool TryNormalizeSafePath(string? rawPath, out string normalized)
  {
    normalized = string.Empty;
    if (string.IsNullOrWhiteSpace(rawPath))
    {
      return false;
    }

    var candidate = rawPath.Replace('\\', '/').TrimStart('/');
    if (candidate.Length == 0)
    {
      return false;
    }

    foreach (var ch in candidate)
    {
      if (char.IsControl(ch) || ch == ':')
      {
        return false;
      }
    }

    var segments = candidate.Split('/');
    foreach (var segment in segments)
    {
      if (segment.Length == 0 || segment is "." or "..")
      {
        return false;
      }
    }

    normalized = string.Join('/', segments);
    return true;
  }

  private static bool TrySplitSafeRelativePath(string? path, out string[] segments)
  {
    if (!TryNormalizeSafePath(path, out var normalized))
    {
      segments = Array.Empty<string>();
      return false;
    }

    segments = normalized.Split('/');
    return segments.Length > 0;
  }

  private static bool EndsWithSegments(string[] full, string[] suffix, bool ignoresCase)
  {
    if (suffix.Length == 0 || suffix.Length > full.Length)
    {
      return false;
    }

    var offset = full.Length - suffix.Length;
    for (var i = 0; i < suffix.Length; i++)
    {
      if (!string.Equals(PathKeys.Key(full[offset + i], ignoresCase), PathKeys.Key(suffix[i], ignoresCase), StringComparison.Ordinal))
      {
        return false;
      }
    }

    return true;
  }
}

/// <summary>
/// Stamps the record files of a catalogue from file metadata only (size and UTC modified ticks), with no content reads
/// and no writes.
/// </summary>
internal static class CatalogueStamps
{
  /// <summary>
  /// One part <c>&lt;record file&gt;=&lt;size&gt;:&lt;modified ticks&gt;</c> per file of
  /// <see cref="ICatalogueReader.RecordFiles"/> in order, or <c>&lt;record file&gt;=missing</c> when the file does not
  /// exist (or links outside the catalogue), joined by <c>;</c> in the invariant culture.
  /// </summary>
  public static string Of(ICatalogueReader reader, string catalogueAbsolutePath)
  {
    ArgumentNullException.ThrowIfNull(reader);
    ArgumentException.ThrowIfNullOrWhiteSpace(catalogueAbsolutePath);

    var sb = new StringBuilder();
    var recordFiles = reader.RecordFiles;
    for (var i = 0; i < recordFiles.Count; i++)
    {
      if (i > 0)
      {
        sb.Append(';');
      }

      var recordFile = recordFiles[i];
      sb.Append(recordFile).Append('=');
      try
      {
        if (CatalogueReaders.ResolveInsideRoot(catalogueAbsolutePath, recordFile) is { } info)
        {
          sb.Append(CultureInfo.InvariantCulture, $"{info.Length}:{FileTimes.ToTicks(info.LastWriteTimeUtc)}");
        }
        else
        {
          sb.Append("missing");
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
      {
        sb.Append("missing");
      }
    }

    return sb.ToString();
  }
}

/// <summary>Schema and persistence for the <c>catalogues</c> table.</summary>
internal static class Catalogues
{
  public static LibrarySchemaPart SchemaPart { get; } = new("catalogues", new[]
  {
    """
    -- Catalogues found in source folders: one row per catalogue folder or file, with its last settled record-file stamp.
    CREATE TABLE IF NOT EXISTS catalogues (
            source_folder_id TEXT NOT NULL REFERENCES source_folders(id),
            relative_path TEXT NOT NULL,
            kind TEXT NOT NULL,
            stamp TEXT,
            PRIMARY KEY (source_folder_id, relative_path)
    ) WITHOUT ROWID;
    """,
  });

  public static void Upsert(SqliteCommand command, string sourceFolderId, string relativePath, string kind)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO catalogues (source_folder_id, relative_path, kind)
        VALUES ($sourceFolderId, $relativePath, $kind)
        ON CONFLICT (source_folder_id, relative_path) DO UPDATE SET
            kind = excluded.kind;
        """;
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$relativePath", relativePath);
    command.Parameters.AddWithValue("$kind", kind);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public static void SetStamp(SqliteCommand command, string sourceFolderId, string relativePath, string stamp)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE catalogues
        SET stamp = $stamp
        WHERE source_folder_id = $sourceFolderId AND relative_path = $relativePath;
        """;
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$relativePath", relativePath);
    command.Parameters.AddWithValue("$stamp", stamp);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public static void Delete(SqliteCommand command, string sourceFolderId, string relativePath)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM catalogues WHERE source_folder_id = $sourceFolderId AND relative_path = $relativePath;";
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$relativePath", relativePath);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public static IReadOnlyList<(string RelativePath, string Kind, string? Stamp)> ListForSourceFolder(SqliteConnection connection, string sourceFolderId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var rows = new List<(string RelativePath, string Kind, string? Stamp)>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT relative_path, kind, stamp
        FROM catalogues
        WHERE source_folder_id = $sourceFolderId
        ORDER BY relative_path;
        """;
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
    }

    return rows;
  }

  public static IReadOnlyList<CatalogueLocation> ListConnected(SqliteConnection connection, string hostId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var rows = new List<CatalogueLocation>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.source_folder_id, c.relative_path, c.kind, l.root_path, s.ignores_case
        FROM catalogues AS c
        JOIN source_folders AS s ON s.id = c.source_folder_id AND s.retired_into_id IS NULL
        JOIN source_folder_locations AS l ON l.source_folder_id = c.source_folder_id AND l.host_id = $hostId
        ORDER BY c.source_folder_id, c.relative_path;
        """;
    command.Parameters.AddWithValue("$hostId", hostId);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(new CatalogueLocation(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.GetInt64(4) != 0));
    }

    return rows;
  }
}
