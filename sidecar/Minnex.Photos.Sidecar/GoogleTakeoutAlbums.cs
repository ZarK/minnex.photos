using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

internal enum TakeoutMetadataState
{
  Absent,
  Valid,
  Malformed,
  Oversized,
  InvalidShape,
}

internal sealed record TakeoutMetadataRead(TakeoutMetadataState State, string? Title = null, string? Error = null);

internal sealed record TakeoutFolderLocation(
    string SourceFolderId,
    string FolderKey,
    string RelativeFolder,
    string FolderName,
    string? MetadataPath);

/// <summary>
/// Google Photos Takeout albums: file copies inside album folders directly under <c>Google Photos/</c> become members of
/// idempotent fixed albums with <c>source = "google_takeout"</c>. Album folder <c>metadata.json</c> titles are captured
/// during metadata extraction into <c>takeout_album_folders</c> so retroactive materialization works from SQLite without
/// re-reading source files. Automatic chronological and system folders (<c>Photos from YYYY</c>, <c>Trash</c>,
/// <c>Bin</c>, <c>Archive</c>, bare year/date folders) are excluded.
/// </summary>
internal static partial class GoogleTakeoutAlbums
{
  public const string Source = "google_takeout";
  public const string Command = "albums.fromGoogleTakeout";
  public const string Table = "takeout_album_folders";
  public const string MetadataFileName = "metadata.json";
  public const int MaxMetadataBytes = 1024 * 1024;

  private const string GooglePhotosFolder = "Google Photos";
  private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

  private static readonly HashSet<string> SystemFolderNames = new(StringComparer.OrdinalIgnoreCase)
  {
    "Trash",
    "Bin",
    "Archive",
    "Untitled",
    "Failed Videos",
    "Locked Folder",
    "@eaDir",
  };

  public static LibrarySchemaPart SchemaPart { get; } = new("takeout-album-folders", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS takeout_album_folders (
            source_folder_id TEXT NOT NULL REFERENCES source_folders(id),
            folder_key TEXT NOT NULL,
            folder_name TEXT NOT NULL,
            status TEXT NOT NULL CHECK (status IN ('valid', 'invalid')),
            title TEXT,
            error TEXT,
            PRIMARY KEY (source_folder_id, folder_key)
    ) WITHOUT ROWID;
    """,
  });

  public static bool IsAutomaticOrSystemFolder(string folderName)
  {
    if (string.IsNullOrWhiteSpace(folderName))
    {
      return true;
    }

    var trimmed = folderName.Trim();
    return trimmed.StartsWith('.')
        || SystemFolderNames.Contains(trimmed)
        || PhotosFromYearPattern().IsMatch(trimmed);
  }

  public static bool IsFallbackAlbumFolderName(string folderName)
  {
    if (IsAutomaticOrSystemFolder(folderName))
    {
      return false;
    }

    var trimmed = folderName.Trim();
    return !BareYearPattern().IsMatch(trimmed)
        && MinnexItemFolder.KindOf(trimmed) == FolderKind.OwnName;
  }

  /// <summary>
  /// Locates the direct child folder under <c>Google Photos/</c> for a file copy from its persisted source-folder
  /// ancestry and relative path, or returns null when the file copy is not inside a Google Takeout album candidate folder.
  /// </summary>
  public static TakeoutFolderLocation? Locate(
      IReadOnlyList<string> parentFolderNames,
      string rootName,
      string relativePath,
      string? sourceFolderRoot,
      string sourceFolderId,
      bool ignoresCase)
  {
    ArgumentNullException.ThrowIfNull(parentFolderNames);
    ArgumentNullException.ThrowIfNull(rootName);
    ArgumentNullException.ThrowIfNull(relativePath);

    var segments = new List<string>(parentFolderNames.Count + 4);
    for (var i = parentFolderNames.Count - 1; i >= 0; i--)
    {
      if (!string.IsNullOrEmpty(parentFolderNames[i]))
      {
        segments.Add(parentFolderNames[i]);
      }
    }

    var ancestorsCount = segments.Count;
    var hasRoot = !string.IsNullOrEmpty(rootName);
    if (hasRoot)
    {
      segments.Add(rootName);
    }

    var folderPart = PathKeys.Split(relativePath.Replace('\\', '/')).Folder;
    if (folderPart.Length > 0)
    {
      segments.AddRange(folderPart.Split('/', StringSplitOptions.RemoveEmptyEntries));
    }

    var googlePhotosIndex = -1;
    for (var i = segments.Count - 2; i >= 0; i--)
    {
      if (string.Equals(segments[i], GooglePhotosFolder, StringComparison.OrdinalIgnoreCase))
      {
        googlePhotosIndex = i;
        break;
      }
    }

    if (googlePhotosIndex < 0)
    {
      return null;
    }

    var albumIndex = googlePhotosIndex + 1;
    var albumFolderName = segments[albumIndex];
    if (IsAutomaticOrSystemFolder(albumFolderName))
    {
      return null;
    }

    var afterRootStart = hasRoot ? ancestorsCount + 1 : ancestorsCount;
    string relativeFolder;
    if (albumIndex >= afterRootStart)
    {
      relativeFolder = string.Join('/', segments.Skip(afterRootStart).Take(albumIndex - afterRootStart + 1));
    }
    else if (hasRoot && albumIndex == ancestorsCount)
    {
      relativeFolder = string.Empty;
    }
    else
    {
      var upLevels = (hasRoot ? ancestorsCount : Math.Max(0, ancestorsCount - 1)) - albumIndex;
      relativeFolder = string.Join('/', Enumerable.Repeat("..", Math.Max(1, upLevels)));
    }

    var folderKey = PathKeys.Key(relativeFolder, ignoresCase);
    string? metadataPath = null;
    if (!string.IsNullOrWhiteSpace(sourceFolderRoot)
        && (albumIndex >= afterRootStart || (hasRoot && albumIndex == ancestorsCount)))
    {
      var absoluteFolder = relativeFolder.Length == 0
          ? sourceFolderRoot
          : Path.GetFullPath(Path.Combine(sourceFolderRoot, relativeFolder.Replace('/', Path.DirectorySeparatorChar)));
      metadataPath = Path.Combine(absoluteFolder, MetadataFileName);
    }

    return new TakeoutFolderLocation(sourceFolderId, folderKey, relativeFolder, albumFolderName, metadataPath);
  }

  /// <summary>
  /// Reads and strictly validates a Google Takeout album <c>metadata.json</c> file with a hard byte cap and cancellation.
  /// Never truncates oversized payloads, never manufactures empty titles for malformed or missing fields, and formats
  /// diagnostics against <paramref name="displayPath"/> (never persisting absolute host filesystem paths).
  /// </summary>
  public static TakeoutMetadataRead ReadMetadataFile(
      string metadataPath,
      CancellationToken cancellationToken,
      int maxBytes = MaxMetadataBytes,
      string? displayPath = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(metadataPath);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
    cancellationToken.ThrowIfCancellationRequested();
    var label = string.IsNullOrWhiteSpace(displayPath) ? Path.GetFileName(metadataPath) : displayPath;

    if (!File.Exists(metadataPath))
    {
      return new TakeoutMetadataRead(TakeoutMetadataState.Absent);
    }

    byte[] bytes;
    try
    {
      using var stream = new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.Read);
      if (stream.CanSeek && stream.Length > maxBytes)
      {
        return new TakeoutMetadataRead(
            TakeoutMetadataState.Oversized,
            Error: $"Google Takeout album metadata '{label}' exceeds the {maxBytes.ToString(CultureInfo.InvariantCulture)}-byte limit.");
      }

      using var buffer = new MemoryStream(stream.CanSeek ? (int)Math.Min(stream.Length, maxBytes) : 4096);
      var chunk = new byte[8192];
      var total = 0;
      while (true)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var read = stream.Read(chunk, 0, chunk.Length);
        if (read == 0)
        {
          break;
        }

        total += read;
        if (total > maxBytes)
        {
          return new TakeoutMetadataRead(
              TakeoutMetadataState.Oversized,
              Error: $"Google Takeout album metadata '{label}' exceeds the {maxBytes.ToString(CultureInfo.InvariantCulture)}-byte limit.");
        }

        buffer.Write(chunk, 0, read);
      }

      bytes = buffer.ToArray();
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return new TakeoutMetadataRead(
          TakeoutMetadataState.Malformed,
          Error: $"Google Takeout album metadata '{label}' could not be read ({ex.GetType().Name}).");
    }

    string text;
    try
    {
      text = StrictUtf8.GetString(bytes);
    }
    catch (DecoderFallbackException)
    {
      return new TakeoutMetadataRead(
          TakeoutMetadataState.Malformed,
          Error: $"Google Takeout album metadata '{label}' is not valid UTF-8.");
    }

    if (text.Length > 0 && text[0] == '\uFEFF')
    {
      text = text[1..];
    }

    JsonDocument document;
    try
    {
      document = JsonDocument.Parse(text);
    }
    catch (JsonException ex)
    {
      return new TakeoutMetadataRead(
          TakeoutMetadataState.Malformed,
          Error: $"Google Takeout album metadata '{label}' is not valid JSON (line {ex.LineNumber?.ToString(CultureInfo.InvariantCulture) ?? "?"}).");
    }

    using (document)
    {
      var root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Object
          || root.TryGetProperty("photoTakenTime", out _)
          || root.TryGetProperty("exportMode", out _))
      {
        return new TakeoutMetadataRead(
            TakeoutMetadataState.InvalidShape,
            Error: $"Google Takeout album metadata '{label}' is not a valid Takeout album metadata object.");
      }

      if (!root.TryGetProperty("title", out var titleElement) || titleElement.ValueKind != JsonValueKind.String)
      {
        return new TakeoutMetadataRead(
            TakeoutMetadataState.InvalidShape,
            Error: $"Google Takeout album metadata '{label}' is missing a string 'title' property.");
      }

      var title = titleElement.GetString()!.Trim();
      if (title.Length == 0)
      {
        return new TakeoutMetadataRead(
            TakeoutMetadataState.InvalidShape,
            Error: $"Google Takeout album metadata '{label}' has an empty 'title' property.");
      }

      return new TakeoutMetadataRead(TakeoutMetadataState.Valid, Title: AppleAlbums.Shorten(title));
    }
  }

  public static void SaveFolderMetadata(
      SqliteCommand command,
      TakeoutFolderLocation location,
      TakeoutMetadataRead metadata)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(location);
    ArgumentNullException.ThrowIfNull(metadata);

    command.Parameters.Clear();
    if (metadata.State == TakeoutMetadataState.Absent)
    {
      command.CommandText = "DELETE FROM takeout_album_folders WHERE source_folder_id = $sourceFolderId AND folder_key = $folderKey;";
      command.Parameters.AddWithValue("$sourceFolderId", location.SourceFolderId);
      command.Parameters.AddWithValue("$folderKey", location.FolderKey);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      return;
    }

    command.CommandText = """
        INSERT INTO takeout_album_folders (source_folder_id, folder_key, folder_name, status, title, error)
        VALUES ($sourceFolderId, $folderKey, $folderName, $status, $title, $error)
        ON CONFLICT (source_folder_id, folder_key) DO UPDATE SET
            folder_name = excluded.folder_name,
            status = excluded.status,
            title = excluded.title,
            error = excluded.error;
        """;
    command.Parameters.AddWithValue("$sourceFolderId", location.SourceFolderId);
    command.Parameters.AddWithValue("$folderKey", location.FolderKey);
    command.Parameters.AddWithValue("$folderName", location.FolderName);
    command.Parameters.AddWithValue("$status", metadata.State == TakeoutMetadataState.Valid ? "valid" : "invalid");
    command.Parameters.AddWithValue("$title", (object?)metadata.Title ?? DBNull.Value);
    command.Parameters.AddWithValue("$error", (object?)metadata.Error ?? DBNull.Value);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public static int Apply(
      SqliteCommand command,
      IReadOnlyCollection<string>? minnexItemIds,
      DateTimeOffset at,
      string? group = null)
  {
    ArgumentNullException.ThrowIfNull(command);
    if (minnexItemIds is { Count: 0 })
    {
      return 0;
    }

    var memberships = Read(command, minnexItemIds);
    if (memberships.Count == 0)
    {
      return 0;
    }

    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var transaction = command.Transaction ?? throw new InvalidOperationException("The command has no transaction.");
    using var write = new IntentWriteContext(connection, transaction, at, IntentActor.Engine, prefix => $"{prefix}_{Guid.CreateVersion7():N}");
    write.StartChangeSet(new IntentChangeSetDraft(Command, "engine.carry", IntentSurface.Engine, group, null, null, null));
    var albums = new Dictionary<string, string?>(StringComparer.Ordinal);
    var added = 0;
    foreach (var (itemId, albumTitle) in memberships)
    {
      if (!albums.TryGetValue(albumTitle, out var albumId))
      {
        albumId = EnsureAlbum(write, albumTitle);
        albums[albumTitle] = albumId;
      }

      if (albumId is null)
      {
        continue;
      }

      if (AppleAlbums.PutIn(write, albumId, itemId, Source))
      {
        added++;
      }
    }

    write.Queue(IntentWriteKind.Album);
    var label = added switch
    {
      0 => "Albums restored from Google Takeout",
      1 => "A photo put in its album from Google Takeout",
      _ => $"{added.ToString(CultureInfo.InvariantCulture)} photos put in their albums from Google Takeout",
    };
    write.FinishChangeSet(label, Array.Empty<string>());
    return added;
  }

  private static List<(string ItemId, string AlbumTitle)> Read(
      SqliteCommand command,
      IReadOnlyCollection<string>? minnexItemIds)
  {
    var rows = new List<(string ItemId, string SourceFolderId, string RelativePath, string RootName, bool IgnoresCase, IReadOnlyList<string> ParentNames)>();
    command.Parameters.Clear();
    if (minnexItemIds is not null)
    {
      command.CommandText = """
          SELECT c.minnex_item_id, c.source_folder_id, c.relative_path, s.root_name, s.ignores_case, s.parent_folder_names
          FROM file_copies AS c
          JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
          JOIN source_folders AS s ON s.id = c.source_folder_id
          WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids))
            AND c.state <> 'replaced'
            AND (c.relative_path LIKE '%Google Photos/%' COLLATE NOCASE
                 OR s.root_name LIKE 'Google Photos' COLLATE NOCASE
                 OR s.parent_folder_names LIKE '%Google Photos%' COLLATE NOCASE)
          ORDER BY c.minnex_item_id, c.id;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    }
    else
    {
      command.CommandText = """
          SELECT c.minnex_item_id, c.source_folder_id, c.relative_path, s.root_name, s.ignores_case, s.parent_folder_names
          FROM file_copies AS c
          JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
          JOIN source_folders AS s ON s.id = c.source_folder_id
          WHERE c.state <> 'replaced'
            AND (c.relative_path LIKE '%Google Photos/%' COLLATE NOCASE
                 OR s.root_name LIKE 'Google Photos' COLLATE NOCASE
                 OR s.parent_folder_names LIKE '%Google Photos%' COLLATE NOCASE)
          ORDER BY c.minnex_item_id, c.id;
          """;
    }

    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var parents = ParseParentNames(reader.GetString(5));
        rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4) == 1, parents));
      }
    }

    command.Parameters.Clear();
    if (rows.Count == 0)
    {
      return new List<(string, string)>();
    }

    var metadataCache = new Dictionary<(string SourceFolderId, string FolderKey), (string Status, string? Title)?>();
    var found = new List<(string, string)>();
    var seen = new HashSet<(string, string)>();
    foreach (var row in rows)
    {
      if (Locate(row.ParentNames, row.RootName, row.RelativePath, null, row.SourceFolderId, row.IgnoresCase) is not { } location)
      {
        continue;
      }

      var cacheKey = (location.SourceFolderId, location.FolderKey);
      if (!metadataCache.TryGetValue(cacheKey, out var stored))
      {
        stored = ReadStoredFolderMetadata(command, location.SourceFolderId, location.FolderKey);
        metadataCache[cacheKey] = stored;
      }

      string? title;
      if (stored is { } meta)
      {
        if (meta.Status != "valid" || string.IsNullOrWhiteSpace(meta.Title))
        {
          continue;
        }

        title = AppleAlbums.Shorten(meta.Title);
      }
      else
      {
        if (!IsFallbackAlbumFolderName(location.FolderName))
        {
          continue;
        }

        title = AppleAlbums.Shorten(location.FolderName.Trim());
      }

      if (seen.Add((row.ItemId, title)))
      {
        found.Add((row.ItemId, title));
      }
    }

    command.Parameters.Clear();
    return found;
  }

  private static (string Status, string? Title)? ReadStoredFolderMetadata(SqliteCommand command, string sourceFolderId, string folderKey)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT status, title FROM takeout_album_folders WHERE source_folder_id = $sourceFolderId AND folder_key = $folderKey;";
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$folderKey", folderKey);
    using var reader = command.ExecuteReader();
    var result = reader.Read()
        ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1))
        : ((string, string?)?)null;
    command.Parameters.Clear();
    return result;
  }

  internal static IReadOnlyList<string> ParseParentNames(string json)
  {
    if (string.IsNullOrWhiteSpace(json) || json == "[]")
    {
      return Array.Empty<string>();
    }

    return JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
  }

  private static string? EnsureAlbum(IntentWriteContext write, string name)
  {
    var findActive = write.Command("SELECT id FROM albums WHERE state = 'active' AND kind = 'fixed' AND name = $name AND folder_id IS NULL ORDER BY position, created_at, id LIMIT 1;");
    findActive.Parameters.AddWithValue("$name", name);
    if (findActive.ExecuteScalar() is string existingActiveId)
    {
      return existingActiveId;
    }

    var (importedId, importedState) = ImportedAlbums.FindImportedAlbum(write, Source, name, initialFolderId: null);
    if (importedId is not null)
    {
      if (importedState == "active")
      {
        return importedId;
      }

      if (importedState == "deleted" && ImportedAlbums.WasBulkRemoved(write, IntentTargetKind.Album, importedId))
      {
        write.Set(IntentKey.Of(IntentTargetKind.Album, importedId, "state"), "active", actor: IntentActor.Engine);
        write.Set(IntentKey.Of(IntentTargetKind.Album, importedId, "position"), AppleAlbums.Count(write, "albums", "folder_id", null), actor: IntentActor.Engine);
        return importedId;
      }

      return null;
    }

    var albumId = write.NewId("album");
    void Set(string field, JsonNode? value) => write.Set(IntentKey.Of(IntentTargetKind.Album, albumId, field), value, actor: IntentActor.Engine);
    Set("state", "active");
    Set("name", name);
    Set("kind", "fixed");
    Set("folder", null);
    Set("position", AppleAlbums.Count(write, "albums", "folder_id", null));
    Set("source", Source);
    return albumId;
  }

  [GeneratedRegex(@"^Photos from \d{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex PhotosFromYearPattern();

  [GeneratedRegex(@"^\d{4}$", RegexOptions.CultureInvariant)]
  private static partial Regex BareYearPattern();
}
