using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Folders left out of the library. A left-out folder covers everything below it, and files that show up there later.
/// A photo leaves only when every copy of it lies in left-out folders, and that is held in <c>left_out_photos</c>:
/// triggers on <c>file_copies</c> keep it right as copies arrive, join, split or go. Nothing here touches the files, and
/// a left-out photo stays in the library's tables, so a new copy of it is still matched.
/// </summary>
internal static class FolderRules
{
  private const string Now = "strftime('%Y-%m-%dT%H:%M:%fZ', 'now')";

  /// <summary>An SQL condition that holds when the file copy named <paramref name="copy"/> lies in a left-out folder.</summary>
  public static string InLeftOutFolder(string copy) => $"""
      EXISTS (SELECT 1 FROM left_out_folders AS rule
              WHERE rule.source_folder_id = {copy}.source_folder_id
                AND (rule.folder_key = '' OR rule.folder_key = {copy}.folder_key
                     OR substr({copy}.folder_key, 1, length(rule.folder_key) + 1) = rule.folder_key || '/'))
      """;

  /// <summary>An SQL condition that holds when the photo has copies and every one lies in a left-out folder.</summary>
  private static string EveryCopyLeftOut(string minnexItemId) => $"""
      (EXISTS (SELECT 1 FROM file_copies AS any_copy WHERE any_copy.minnex_item_id = {minnexItemId} AND any_copy.state <> 'replaced')
       AND NOT EXISTS (SELECT 1 FROM file_copies AS kept_copy
                       WHERE kept_copy.minnex_item_id = {minnexItemId} AND kept_copy.state <> 'replaced'
                         AND NOT {InLeftOutFolder("kept_copy")}))
      """;

  /// <summary>An SQL condition that holds when a copy of the photo lies outside the left-out folders.</summary>
  private static string HasKeptCopy(string minnexItemId) => $"""
      EXISTS (SELECT 1 FROM file_copies AS kept_copy
              WHERE kept_copy.minnex_item_id = {minnexItemId} AND kept_copy.state <> 'replaced'
                AND NOT {InLeftOutFolder("kept_copy")})
      """;

  /// <summary>
  /// A photo out through its folders that now has a copy elsewhere comes back, and is listed in Tidy. One that lost its
  /// last copy stays as it was: nothing says it should show.
  /// </summary>
  private static string Refresh(string minnexItemId) => $"""
      INSERT OR IGNORE INTO returned_photos (minnex_item_id, returned_at)
      SELECT {minnexItemId}, {Now}
      WHERE EXISTS (SELECT 1 FROM left_out_photos WHERE minnex_item_id = {minnexItemId} AND reason = 'folders')
        AND {HasKeptCopy(minnexItemId)};
      DELETE FROM left_out_photos
      WHERE minnex_item_id = {minnexItemId} AND reason = 'folders' AND {HasKeptCopy(minnexItemId)};
      INSERT OR IGNORE INTO left_out_photos (minnex_item_id, reason, left_at)
      SELECT {minnexItemId}, 'folders', {Now} WHERE {EveryCopyLeftOut(minnexItemId)};
      DELETE FROM returned_photos WHERE minnex_item_id = {minnexItemId} AND {EveryCopyLeftOut(minnexItemId)};
      """;

  /// <summary>The rules, the photos out, and the photos that came back.</summary>
  public static LibrarySchemaPart SchemaPart { get; } = new("folder-rules", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS left_out_folders (
            source_folder_id TEXT NOT NULL REFERENCES source_folders(id),
            folder_key TEXT NOT NULL,
            left_at TEXT NOT NULL,
            PRIMARY KEY (source_folder_id, folder_key)
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS left_out_photos (
            minnex_item_id TEXT PRIMARY KEY,
            reason TEXT NOT NULL CHECK (reason IN ('folders', 'photo')),
            left_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS returned_photos (
            minnex_item_id TEXT PRIMARY KEY,
            returned_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_file_copies_folder ON file_copies(source_folder_id, folder_key, minnex_item_id);",
    "CREATE INDEX IF NOT EXISTS idx_file_copies_folder_state_item ON file_copies(source_folder_id, state, minnex_item_id);",
    """
    CREATE TRIGGER IF NOT EXISTS left_out_photos_sight_added AFTER INSERT ON left_out_photos
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS left_out_photos_sight_removed AFTER DELETE ON left_out_photos
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS file_copies_left_out_added AFTER INSERT ON file_copies
    WHEN EXISTS (SELECT 1 FROM left_out_folders)
    BEGIN
            {Refresh("new.minnex_item_id")}
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS file_copies_left_out_changed AFTER UPDATE OF minnex_item_id, state, source_folder_id, folder_key ON file_copies
    WHEN EXISTS (SELECT 1 FROM left_out_folders)
    BEGIN
            {Refresh("new.minnex_item_id")}
            {Refresh("old.minnex_item_id")}
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS file_copies_left_out_removed AFTER DELETE ON file_copies
    WHEN EXISTS (SELECT 1 FROM left_out_folders)
    BEGIN
            {Refresh("old.minnex_item_id")}
    END;
    """,
  });

  /// <summary>Leaves the folders out in one transaction: the photos this took out, and every photo of the folders.</summary>
  public static FolderChange LeaveOut(SqliteConnection connection, string sourceFolderId, IReadOnlyList<string> folderKeys)
  {
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var left = new List<string>();
    var touched = new HashSet<string>(StringComparer.Ordinal);
    foreach (var folderKey in folderKeys)
    {
      Bind(command, sourceFolderId, folderKey);
      command.CommandText = $"INSERT OR IGNORE INTO left_out_folders (source_folder_id, folder_key, left_at) VALUES ($source, $key, {Now});";
      command.ExecuteNonQuery();
      command.CommandText = $"""
          INSERT OR IGNORE INTO left_out_photos (minnex_item_id, reason, left_at)
          SELECT DISTINCT copy.minnex_item_id, 'folders', {Now} FROM file_copies AS copy
          WHERE {InFolder("copy")} AND {EveryCopyLeftOut("copy.minnex_item_id")}
          RETURNING minnex_item_id;
          """;
      left.AddRange(Ids(command));
      touched.UnionWith(PhotosIn(command));
    }

    command.Parameters.Clear();
    command.CommandText = "DELETE FROM returned_photos WHERE minnex_item_id IN (SELECT minnex_item_id FROM left_out_photos);";
    command.ExecuteNonQuery();
    transaction.Commit();
    return new FolderChange(left, touched);
  }

  /// <summary>Takes the rules of the folders away: the photos this brought back, and every photo of the folders.</summary>
  public static FolderChange Keep(SqliteConnection connection, string sourceFolderId, IReadOnlyList<string> folderKeys)
  {
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var back = new List<string>();
    var touched = new HashSet<string>(StringComparer.Ordinal);
    foreach (var folderKey in folderKeys)
    {
      Bind(command, sourceFolderId, folderKey);
      command.CommandText = "DELETE FROM left_out_folders WHERE source_folder_id = $source AND folder_key = $key;";
      command.ExecuteNonQuery();
      command.CommandText = $"""
          DELETE FROM left_out_photos
          WHERE reason = 'folders'
            AND minnex_item_id IN (SELECT copy.minnex_item_id FROM file_copies AS copy WHERE {InFolder("copy")})
            AND NOT {EveryCopyLeftOut("left_out_photos.minnex_item_id")}
          RETURNING minnex_item_id;
          """;
      back.AddRange(Ids(command));
      touched.UnionWith(PhotosIn(command));
    }

    transaction.Commit();
    return new FolderChange(back, touched);
  }

  /// <summary>The answer to the photos that came back: they stay, or each is left out on its own, whatever its folders.</summary>
  public static IReadOnlyList<string> AnswerReturned(SqliteConnection connection, bool leaveOut)
  {
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    if (leaveOut)
    {
      command.CommandText = $"""
          INSERT OR REPLACE INTO left_out_photos (minnex_item_id, reason, left_at)
          SELECT minnex_item_id, 'photo', {Now} FROM returned_photos;
          """;
      command.ExecuteNonQuery();
    }

    command.CommandText = "DELETE FROM returned_photos RETURNING minnex_item_id;";
    var answered = Ids(command);
    transaction.Commit();
    return answered;
  }

  /// <summary>Photos left out on their own show again.</summary>
  public static void KeepPhotos(SqliteConnection connection, IReadOnlyList<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "DELETE FROM left_out_photos WHERE reason = 'photo' AND minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    command.ExecuteNonQuery();
  }

  /// <summary>The photos of the library that show and lie partly in left-out folders.</summary>
  public static HashSet<string> MixedAmong(SqliteConnection connection, string idsJson)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT DISTINCT copy.minnex_item_id FROM json_each($ids) AS wanted
        JOIN file_copies AS copy ON copy.minnex_item_id = wanted.value AND copy.state <> 'replaced'
        WHERE {InLeftOutFolder("copy")}
          AND NOT EXISTS (SELECT 1 FROM left_out_photos AS out WHERE out.minnex_item_id = copy.minnex_item_id);
        """;
    command.Parameters.AddWithValue("$ids", idsJson);
    return Ids(command).ToHashSet(StringComparer.Ordinal);
  }

  /// <summary>The photos among the ids that came back.</summary>
  public static HashSet<string> ReturnedAmong(SqliteConnection connection, string idsJson)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id FROM json_each($ids) AS wanted JOIN returned_photos ON minnex_item_id = wanted.value;";
    command.Parameters.AddWithValue("$ids", idsJson);
    return Ids(command).ToHashSet(StringComparer.Ordinal);
  }

  /// <summary>An SQL condition: the copy lies in the folder <c>$key</c> of <c>$source</c> or below it, read from the path index.</summary>
  private static string InFolder(string copy) => $"""
      {copy}.source_folder_id = $source AND {copy}.state <> 'replaced'
      AND ($key = '' OR {copy}.folder_key = $key OR ({copy}.folder_key >= $key || '/' AND {copy}.folder_key < $key || '0'))
      """;

  private static List<string> PhotosIn(SqliteCommand command)
  {
    command.CommandText = $"SELECT DISTINCT copy.minnex_item_id FROM file_copies AS copy WHERE {InFolder("copy")};";
    return Ids(command);
  }

  private static void Bind(SqliteCommand command, string sourceFolderId, string folderKey)
  {
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$source", sourceFolderId);
    command.Parameters.AddWithValue("$key", folderKey);
  }

  private static List<string> Ids(SqliteCommand command)
  {
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }
}

/// <summary>What a change of a folder rule did: the photos that left or came back, and every photo of the folders.</summary>
internal sealed record FolderChange(IReadOnlyList<string> Changed, IReadOnlyCollection<string> Touched);

/// <summary>Left-out photos through merges and splits: the choice stays on the photo, and one that comes back is listed.</summary>
internal sealed class FolderRulesCarrier : IMinnexItemIntentCarrier
{
  public void Merge(SqliteCommand command, string survivingMinnexItemId, string retiredMinnexItemId, string now)
  {
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$survivor", survivingMinnexItemId);
    command.Parameters.AddWithValue("$retired", retiredMinnexItemId);
    command.Parameters.AddWithValue("$now", now);
    command.CommandText = """
        INSERT OR REPLACE INTO left_out_photos (minnex_item_id, reason, left_at)
        SELECT $survivor, 'photo', left_at FROM left_out_photos WHERE minnex_item_id = $retired AND reason = 'photo';
        INSERT OR IGNORE INTO returned_photos (minnex_item_id, returned_at)
        SELECT $survivor, $now FROM left_out_photos
        WHERE minnex_item_id = $retired AND reason = 'folders'
          AND NOT EXISTS (SELECT 1 FROM left_out_photos AS out WHERE out.minnex_item_id = $survivor);
        INSERT OR IGNORE INTO returned_photos (minnex_item_id, returned_at)
        SELECT $survivor, returned_at FROM returned_photos WHERE minnex_item_id = $retired;
        DELETE FROM left_out_photos WHERE minnex_item_id = $retired;
        DELETE FROM returned_photos WHERE minnex_item_id = $retired;
        """;
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public void Split(SqliteCommand command, string originalMinnexItemId, string newMinnexItemId, string movedFileCopyId, string now)
  {
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$original", originalMinnexItemId);
    command.Parameters.AddWithValue("$new", newMinnexItemId);
    command.CommandText = """
        INSERT OR IGNORE INTO left_out_photos (minnex_item_id, reason, left_at)
        SELECT $new, 'photo', left_at FROM left_out_photos WHERE minnex_item_id = $original AND reason = 'photo';
        """;
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }
}

/// <summary>Folder names as they were meant: names that an old sync broke read as what they were.</summary>
internal static class FolderNames
{
  private static readonly Encoding[] Readings = OpenReadings();

  private static Encoding[] OpenReadings()
  {
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    return new[] { 1252, 850, 437 }
        .Select(page => Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback))
        .ToArray();
  }

  private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

  /// <summary>
  /// The name with its letters mended, when UTF-8 was read in an older code page ("BjÃ¸rn" for "Bjørn"). A name that
  /// is not such a mistake comes back as it is.
  /// </summary>
  public static string Mend(string name)
  {
    if (Ascii.IsValid(name))
    {
      return name;
    }

    foreach (var reading in Readings)
    {
      try
      {
        var mended = StrictUtf8.GetString(reading.GetBytes(name));
        if (!Ascii.IsValid(mended))
        {
          return mended;
        }
      }
      catch (ArgumentException)
      {
        // Not a name of this code page, or not UTF-8 when read back.
      }
    }

    return name;
  }

  /// <summary>Whether two names can be the same name with letters lost, as "Bj?rn" and "Bjørn".</summary>
  public static bool LostLetters(string first, string second)
  {
    if (first.Length != second.Length || string.Equals(first, second, StringComparison.Ordinal))
    {
      return false;
    }

    var lost = false;
    for (var at = 0; at < first.Length; at++)
    {
      var (a, b) = (first[at], second[at]);
      if (char.ToLowerInvariant(a) == char.ToLowerInvariant(b))
      {
        continue;
      }

      var aLost = a is '?' or '_' or '�';
      var bLost = b is '?' or '_' or '�';
      if ((!aLost && !bLost) || (aLost && b < 128) || (bLost && a < 128))
      {
        return false;
      }

      lost = true;
    }

    return lost;
  }
}

/// <summary>A folder and the folders in it.</summary>
internal sealed record FolderOutline(string FolderKey, string Name, IReadOnlyList<FolderOutline> Subfolders);

/// <summary>What the app shows and does for folders: one folder of a facet value, its photos, and leaving it out.</summary>
internal sealed class FolderQueries(string databasePath)
{
  private const int MostElsewhere = 20;

  private sealed record Folder(string Key, string Name);

  /// <summary>The folder keys of a source folder, each with its observed path, read once per folder.</summary>
  private static List<Folder> FoldersOf(SqliteConnection connection, string sourceFolderId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT folder_key, MIN(relative_path) FROM file_copies
        WHERE source_folder_id = $source AND state <> 'replaced' AND folder_key <> '' GROUP BY folder_key;
        """;
    command.Parameters.AddWithValue("$source", sourceFolderId);
    using var reader = command.ExecuteReader();
    var folders = new List<Folder>();
    while (reader.Read())
    {
      var path = reader.GetString(1);
      folders.Add(new Folder(reader.GetString(0), path[..path.LastIndexOf('/')]));
    }

    return folders;
  }

  /// <summary>The topmost real folders behind a shown folder: names that an old sync broke are one folder there.</summary>
  public static IReadOnlyList<string> RealFolders(SqliteConnection connection, string sourceFolderId, bool ignoresCase, string shownKey)
  {
    if (shownKey.Length == 0)
    {
      return new[] { string.Empty };
    }

    var depth = shownKey.Split('/').Length;
    var keys = FoldersOf(connection, sourceFolderId)
        .Where(folder => Below(ShownKey(folder.Name, ignoresCase), shownKey))
        .Select(folder => string.Join('/', folder.Key.Split('/').Take(depth)))
        .ToHashSet(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT 1 FROM left_out_folders WHERE source_folder_id = $source AND folder_key = $key;";
    command.Parameters.AddWithValue("$source", sourceFolderId);
    command.Parameters.AddWithValue("$key", shownKey);
    if (command.ExecuteScalar() is not null)
    {
      keys.Add(shownKey);
    }

    return keys.Order(StringComparer.Ordinal).ToArray();
  }

  /// <summary>The folder key the filter and this page show for a folder path: its names mended.</summary>
  public static string ShownKey(string folderPath, bool ignoresCase)
    => PathKeys.Key(string.Join('/', folderPath.Split('/').Select(FolderNames.Mend)), ignoresCase);

  private static bool Below(string key, string folder) => key == folder || key.StartsWith(folder + "/", StringComparison.Ordinal);

  /// <summary>Every source folder with what the Activity page lists of it.</summary>
  public JsonObject List(IReadOnlyList<SourceFolderListing> folders)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT
            (SELECT COUNT(*) FROM (
                SELECT minnex_item_id FROM file_copies WHERE source_folder_id = $id AND state = 'present'
                UNION
                SELECT minnex_item_id FROM file_copies WHERE source_folder_id = $id AND state = 'missing')),
            EXISTS (SELECT 1 FROM left_out_folders WHERE source_folder_id = $id AND folder_key = ''),
            (SELECT COUNT(*) FROM left_out_folders WHERE source_folder_id = $id AND folder_key <> ''),
            (SELECT every FROM folder_watches WHERE source_folder_id = $id),
            (SELECT checked_at FROM folder_watches WHERE source_folder_id = $id);
        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    var list = new JsonArray();
    foreach (var folder in folders)
    {
      id.Value = folder.SourceFolderId;
      using var reader = command.ExecuteReader();
      reader.Read();
      var row = JsonSerializer.SerializeToNode(folder, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
      row["photos"] = reader.GetInt64(0);
      row["leftOut"] = reader.GetInt64(1) != 0;
      row["leftOutBelow"] = reader.GetInt64(2);
      row["watch"] = reader.IsDBNull(3) ? null : reader.GetString(3);
      row["checkedAt"] = reader.IsDBNull(4) ? null : reader.GetString(4);
      row["canWatchLive"] = folder.RootPath is { } root && FolderWatching.CanWatchLive(root);
      list.Add(row);
    }

    return new JsonObject { ["folders"] = list };
  }

  /// <summary>What a folder holds: its photos that lie only there, those that lie elsewhere too and where, the folders that hold the same photos.</summary>
  public JsonObject? Holding(string sourceFolderId, string shownKey)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var source = SourceFolders.Find(connection, sourceFolderId);
    if (source is null)
    {
      return null;
    }

    var real = RealFolders(connection, sourceFolderId, source.IgnoresCase, shownKey);
    var here = new HashSet<string>(StringComparer.Ordinal);
    var onlyElsewhere = new HashSet<string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT DISTINCT copy.minnex_item_id FROM json_each($keys) AS wanted
          JOIN file_copies AS copy ON copy.source_folder_id = $source AND copy.state <> 'replaced'
           AND (wanted.value = '' OR copy.folder_key = wanted.value
                OR (copy.folder_key >= wanted.value || '/' AND copy.folder_key < wanted.value || '0'));
          """;
      command.Parameters.AddWithValue("$source", sourceFolderId);
      command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(real));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        here.Add(reader.GetString(0));
      }
    }

    // Where the photos lie outside the folder, counted at every folder above each copy too, so a copy of a whole tree shows at its root.
    var elsewhere = new Dictionary<(string Source, string Key), HashSet<string>>();
    var names = new Dictionary<(string Source, string Key), string>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT copy.minnex_item_id, copy.source_folder_id, source.name, copy.folder_key, copy.relative_path
          FROM json_each($ids) AS wanted
          JOIN file_copies AS copy ON copy.minnex_item_id = wanted.value AND copy.state <> 'replaced'
          JOIN source_folders AS source ON source.id = copy.source_folder_id;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(here));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var (item, otherSource, sourceName, key, path) = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
        if (otherSource == sourceFolderId && real.Any(folder => folder.Length == 0 || Below(key, folder)))
        {
          continue;
        }

        onlyElsewhere.Add(item);
        var pathNames = path.Split('/');
        var keys = key.Length == 0 ? Array.Empty<string>() : key.Split('/');
        for (var depth = 0; depth <= keys.Length; depth++)
        {
          var at = (otherSource, string.Join('/', keys, 0, depth));
          (elsewhere.TryGetValue(at, out var items) ? items : elsewhere[at] = new HashSet<string>(StringComparer.Ordinal)).Add(item);
          names[at] = string.Join('/', new[] { sourceName }.Concat(pathNames.Take(depth).Select(FolderNames.Mend)));
        }
      }
    }

    // The deepest folder that holds all of them and nothing else: a folder above it adds nothing to say.
    var same = new List<(string Source, string Key)>();
    foreach (var at in elsewhere.Where(pair => here.Count > 0 && pair.Value.Count == here.Count).Select(pair => pair.Key).OrderByDescending(key => key.Key.Length))
    {
      if (PhotosBelow(connection, at.Source, at.Key) == here.Count && !same.Any(found => found.Source == at.Source && (at.Key.Length == 0 || Below(found.Key, at.Key))))
      {
        same.Add(at);
      }
    }

    var shortest = elsewhere
        .Where(pair => pair.Key.Key.Length > 0 && !elsewhere.Any(other => other.Key.Source == pair.Key.Source && other.Key.Key.Length > pair.Key.Key.Length && Below(other.Key.Key, pair.Key.Key)))
        .OrderByDescending(pair => pair.Value.Count)
        .ThenBy(pair => names[pair.Key], StringComparer.Ordinal)
        .Take(MostElsewhere);
    var folders = FoldersOf(connection, sourceFolderId);
    var shownName = shownKey.Length == 0 ? source.Name : ShownName(folders, shownKey, source.IgnoresCase);
    return new JsonObject
    {
      ["sourceFolderId"] = sourceFolderId,
      ["folderKey"] = shownKey,
      ["name"] = shownName.Split('/')[^1],
      ["path"] = shownKey.Length == 0 ? source.Name : $"{source.Name}/{shownName}",
      ["photos"] = here.Count,
      ["onlyHere"] = here.Count - onlyElsewhere.Count,
      ["alsoElsewhere"] = onlyElsewhere.Count,
      ["elsewhere"] = new JsonArray(shortest.Select(pair => (JsonNode)new JsonObject { ["path"] = names[pair.Key], ["photos"] = pair.Value.Count }).ToArray()),
      ["sameAs"] = new JsonArray(same.Select(at => (JsonNode)names[at]).ToArray()),
      ["looksLike"] = new JsonArray(LooksLike(folders, shownKey, source.IgnoresCase).Select(path => (JsonNode)$"{source.Name}/{path}").ToArray()),
      ["leftOut"] = IsLeftOut(connection, sourceFolderId, real),
      ["leftOutWith"] = LeftOutWith(connection, source, real, folders),
      ["subfolders"] = Subfolders(folders, shownKey, source.IgnoresCase),
    };
  }

  /// <summary>The path of a shown folder in its observed letters and with its names mended: a folder may hold only folders.</summary>
  private static string ShownName(List<Folder> folders, string shownKey, bool ignoresCase)
  {
    var depth = shownKey.Split('/').Length;
    var below = folders.FirstOrDefault(folder => Below(ShownKey(folder.Name, ignoresCase), shownKey));
    return below is null ? shownKey : string.Join('/', below.Name.Split('/').Take(depth).Select(FolderNames.Mend));
  }

  /// <summary>Folders next to this one whose names can be the same name with letters lost.</summary>
  private static IEnumerable<string> LooksLike(List<Folder> folders, string shownKey, bool ignoresCase)
  {
    var mine = folders.FirstOrDefault(folder => ShownKey(folder.Name, ignoresCase) == shownKey);
    if (mine is null)
    {
      return Array.Empty<string>();
    }

    var parent = Parent(mine.Name);
    var name = mine.Name.Split('/')[^1];
    return folders.Select(folder => folder.Name).Distinct(StringComparer.Ordinal)
        .Where(path => Parent(path) == parent && FolderNames.LostLetters(FolderNames.Mend(name), FolderNames.Mend(path.Split('/')[^1])));
  }

  private static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : string.Empty;

  private static JsonArray Subfolders(List<Folder> folders, string shownKey, bool ignoresCase)
  {
    var depth = shownKey.Length == 0 ? 0 : shownKey.Split('/').Length;
    var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var folder in folders)
    {
      var key = ShownKey(folder.Name, ignoresCase);
      if (shownKey.Length > 0 && !key.StartsWith(shownKey + "/", StringComparison.Ordinal))
      {
        continue;
      }

      var keys = key.Split('/');
      var names = folder.Name.Split('/');
      if (keys.Length > depth && keys.Length == names.Length)
      {
        found.TryAdd(string.Join('/', keys, 0, depth + 1), FolderNames.Mend(names[depth]));
      }
    }

    return new JsonArray(found.Select(pair => (JsonNode)new JsonObject { ["folderKey"] = pair.Key, ["name"] = pair.Value }).ToArray());
  }

  private static long PhotosBelow(SqliteConnection connection, string sourceFolderId, string folderKey)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COUNT(DISTINCT minnex_item_id) FROM file_copies
        WHERE source_folder_id = $source AND state <> 'replaced'
          AND ($key = '' OR folder_key = $key OR (folder_key >= $key || '/' AND folder_key < $key || '0'));
        """;
    command.Parameters.AddWithValue("$source", sourceFolderId);
    command.Parameters.AddWithValue("$key", folderKey);
    return (long)command.ExecuteScalar()!;
  }

  /// <summary>The path of the left-out folder above this one, if any: it is left out with that folder, not by itself.</summary>
  private static string? LeftOutWith(SqliteConnection connection, SourceFolderRow source, IReadOnlyList<string> real, List<Folder> folders)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT folder_key FROM left_out_folders WHERE source_folder_id = $source ORDER BY folder_key;";
    command.Parameters.AddWithValue("$source", source.Id);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var rule = reader.GetString(0);
      if (real.Any(folder => folder.Length > 0 && folder != rule && (rule.Length == 0 || Below(folder, rule))))
      {
        return rule.Length == 0 ? source.Name : $"{source.Name}/{ShownName(folders, rule, source.IgnoresCase)}";
      }
    }

    return null;
  }

  /// <summary>The folder and those in it, by name, read at once: what albums are made from.</summary>
  public FolderOutline? Outline(string sourceFolderId, string shownKey)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (SourceFolders.Find(connection, sourceFolderId) is not { } source)
    {
      return null;
    }

    var folders = FoldersOf(connection, sourceFolderId);
    FolderOutline Of(string key)
    {
      var name = key.Length == 0 ? source.Name : ShownName(folders, key, source.IgnoresCase).Split('/')[^1];
      return new FolderOutline(key, name, Subfolders(folders, key, source.IgnoresCase).Select(node => Of(node!["folderKey"]!.GetValue<string>())).ToArray());
    }

    return Of(shownKey);
  }

  private static bool IsLeftOut(SqliteConnection connection, string sourceFolderId, IReadOnlyList<string> folders)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT EXISTS (SELECT 1 FROM left_out_folders WHERE source_folder_id = $source AND folder_key = $key);
        """;
    command.Parameters.AddWithValue("$source", sourceFolderId);
    var key = command.Parameters.Add("$key", SqliteType.Text);
    foreach (var folder in folders)
    {
      key.Value = folder;
      if ((long)command.ExecuteScalar()! == 0)
      {
        return false;
      }
    }

    return folders.Count > 0;
  }
}
