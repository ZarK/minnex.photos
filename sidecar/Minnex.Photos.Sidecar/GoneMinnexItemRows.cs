using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What one cleaning of the rows of gone minnex items removed (<see cref="GoneMinnexItemRows.Clean"/>).</summary>
/// <param name="MinnexItems">The minnex items merged away or taken out that rows still named.</param>
/// <param name="FaceRows">The rows derived from faces that went: embeddings, nearest faces, readings and learning results.</param>
/// <param name="Previews">The preview rows of revisions that no minnex item in the library holds.</param>
/// <param name="Files">The preview files deleted with them, those no other preview row names.</param>
/// <param name="PlacedAgain">The photos placed from a minnex item taken out, asked to be placed again.</param>
internal sealed record GoneRowsCleaned(int MinnexItems, int FaceRows, int Previews, int Files, int PlacedAgain)
{
  public static GoneRowsCleaned None { get; } = new(0, 0, 0, 0, 0);
}

/// <summary>
/// The rows derived for minnex items that are gone: merged away into another, which an alias names, or taken out of the
/// library with an undone import. A merge and an undo remove what was derived for them in their own write; a write
/// that read a photo before and commits after would bring rows back. The engine writer keeps every stage commit from
/// leaving such rows (<see cref="LastMergeSince"/>, <see cref="AfterStageCommit"/>, <see cref="TakenOutSince"/>), and a
/// library that holds some from before is cleaned once at startup (<see cref="Clean"/>).
/// </summary>
/// <remarks>
/// The day a gone minnex item was counted on is left to the day summaries, which take a merged-away item off its day
/// and sum the day up again; nothing here touches <c>item_days</c>.
/// </remarks>
internal static class GoneMinnexItemRows
{
  /// <summary>1: the rows of minnex items merged away or taken out, of faces that went, and the previews of revisions that went; 2: and their jobs of Minnex Studio.</summary>
  public const int Version = 2;

  /// <summary>
  /// About how many rows go in one write turn: that many rows of faces or previews, or the minnex items whose rows in
  /// every derived table come to that many.
  /// </summary>
  public const int RowsPerTurn = 2_000;

  /// <summary>The tables derived from a face, by the face's ordinal.</summary>
  private static readonly string[] FaceRowsByOrdinal = { "face_embeddings", "face_neighbors" };

  /// <summary>The tables derived from a face, by the face's id. The answers about a face are intent and are never removed here.</summary>
  private static readonly string[] FaceRowsById = { "face_attributes", "face_expressions", "face_people", "face_automatic_names" };

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS gone_item_rows (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          version INTEGER NOT NULL
      );
      """;

  /// <summary>A preview row whose revision no minnex item in the library holds, as <c>t</c>.</summary>
  private const string PreviewOfNoMinnexItem = """
      NOT EXISTS (
          SELECT 1 FROM file_copy_revisions AS r
          JOIN file_copies AS c ON c.id = r.file_copy_id
          JOIN minnex_items AS m ON m.id = c.minnex_item_id
          WHERE r.id = t.revision_id)
      """;

  /// <summary>
  /// The engine writer's read before a stage's batch commit writes, in the commit's transaction: when the last minnex
  /// item merged away since the batch was claimed was merged, or null when none was. A merge the commit makes itself
  /// comes after it, and retires the rows of what it merges in the same write. One read of an index.
  /// </summary>
  /// <param name="claimedAt">When the batch was claimed, before its lane read anything.</param>
  public static string? LastMergeSince(SqliteCommand command, string claimedAt)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrEmpty(claimedAt);
    Bind(command, "SELECT max(merged_at) FROM minnex_item_aliases;", Array.Empty<(string, object?)>());
    var last = command.ExecuteScalar() as string;
    return last is not null && string.CompareOrdinal(last, claimedAt) >= 0 ? last : null;
  }

  /// <summary>
  /// The engine writer's guard after a stage's batch commit, in the commit's transaction, when minnex items were merged
  /// away after the batch was claimed (<see cref="LastMergeSince"/>). A lane reads as soon as its batch is claimed, while
  /// the writer still starts it, so it may have read such a minnex item as it was, and the commit may have written rows
  /// for it again: those rows go (<see cref="Forget"/>). A sweep may write for any minnex item it read, so they are the
  /// rows of every minnex item merged away between the claim and the commit; another stage writes for the minnex items its
  /// items and results name, so they are the rows of those minnex items, as they are named now, merged away between the
  /// two. A merge the commit made itself comes after the last one before it, retired what it merged in the same write,
  /// and is left alone. An item whose result failed or was blocked while naming a minnex item merged away after its claim
  /// is done instead: the survivor has its own work, and a gone photo is no problem to show.
  /// </summary>
  /// <param name="items">The items of the batch as the lane claimed them.</param>
  /// <param name="claimedAt">When the batch was claimed, before its lane read anything.</param>
  /// <param name="anyMinnexItem">The stage is a sweep, which may write rows for minnex items its items do not name.</param>
  /// <param name="lastMerge">The last merge before the commit wrote (<see cref="LastMergeSince"/>).</param>
  public static IReadOnlyList<StageItemResult> AfterStageCommit(
      SqliteCommand command,
      IReadOnlyList<PipelineWorkItem> items,
      string claimedAt,
      bool anyMinnexItem,
      string lastMerge,
      IReadOnlyList<StageItemResult> results) =>
      AfterStageCommit(command, items, claimedAt, anyMinnexItem, lastMerge, results, out _);

  public static IReadOnlyList<StageItemResult> AfterStageCommit(
      SqliteCommand command,
      IReadOnlyList<PipelineWorkItem> items,
      string claimedAt,
      bool anyMinnexItem,
      string lastMerge,
      IReadOnlyList<StageItemResult> results,
      out IReadOnlyList<string> forgotten)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(items);
    ArgumentException.ThrowIfNullOrEmpty(lastMerge);
    ArgumentNullException.ThrowIfNull(results);
    var named = anyMinnexItem
        ? null
        : Json(items.Select(item => item.MinnexItemId).Concat(results.Select(result => result.Result.MinnexItemId)).OfType<string>());
    var gone = MergedAwayBetween(command, claimedAt, lastMerge, named);
    if (gone.Count == 0)
    {
      forgotten = Array.Empty<string>();
      return results;
    }

    var goneIds = gone.Keys.ToArray();
    Forget(command, goneIds);
    forgotten = goneIds.Concat(gone.Values).Distinct(StringComparer.Ordinal).ToArray();
    var itemMinnexItems = new Dictionary<string, string?>(StringComparer.Ordinal);
    foreach (var item in items)
    {
      itemMinnexItems[item.ItemId] = item.MinnexItemId;
    }

    var settled = new List<StageItemResult>(results.Count);
    foreach (var result in results)
    {
      var minnexItemId = result.Result.MinnexItemId ?? itemMinnexItems.GetValueOrDefault(result.ItemId);
      settled.Add(minnexItemId is not null && gone.TryGetValue(minnexItemId, out var survivor) && FailedOrBlocked(result.Result)
          ? result with { Result = new StageExecutionResult(Success: true, MinnexItemId: survivor) }
          : result);
    }

    return settled;
  }

  /// <summary>
  /// Whether an undone import took photos, or files of photos that stay, out of the library since <paramref name="since"/>.
  /// A sweep that read the library before may have rows for them in its commit, which then writes nothing and runs
  /// again; the work items of the minnex items and files that left went with them, so no other stage commits for them.
  /// An undo that kept every photo whole, as changed or shared, took nothing out and changes nothing a sweep read. An
  /// undo and a claim are each timed in their own write turn, so an undo that came after a claim is never timed before it.
  /// </summary>
  public static bool TakenOutSince(SqliteCommand command, string since)
  {
    ArgumentNullException.ThrowIfNull(command);
    return Exists(command, "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'import_undos');")
        && (Exists(command, "SELECT EXISTS (SELECT 1 FROM import_undos WHERE undone_at >= $since AND photos > 0);", ("$since", since))
            || (Exists(command, "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'import_undo_copies');")
                && Exists(command, "SELECT EXISTS (SELECT 1 FROM import_undos AS u JOIN import_undo_copies AS c ON c.job_id = u.job_id WHERE u.undone_at >= $since);", ("$since", since))));
  }

  /// <summary>
  /// Removes what was derived for minnex items that are gone, on the caller's command and transaction: their rows of
  /// <see cref="MinnexItemService.DerivedPerItem"/>, those with a point or a trip noted for the next trips pass first
  /// (<see cref="Stories.TripGoneItems"/>), and the faces still recorded under them, which were found after
  /// they went, with everything derived from those faces. A face that intent names, or one the user drew, goes to the
  /// survivor instead, and stays as it is when there is none. A place given from a minnex item merged away is the
  /// survivor's to give; one given from a minnex item taken out goes. An id that names a minnex item in the library is
  /// left alone. Returns the photos whose place went, to be placed again.
  /// </summary>
  public static IReadOnlyList<string> Forget(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds, HashSet<string>? deletedFaceItems = null)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    if (minnexItemIds.Count == 0)
    {
      return Array.Empty<string>();
    }

    var ids = Json(minnexItemIds);
    var tables = MinnexItemService.ExistingTables(command, MinnexItemService.DerivedPerItem.Append("faces").Append(Stories.TripGoneItems.Table).Append(Studio.StudioJobStore.Table));
    if (tables.Contains(Stories.TripGoneItems.Table))
    {
      // The trips are found again around the points of the photos that are gone and in the trips they were in, whatever
      // photos the next trips pass is given.
      Bind(command, string.Empty, new (string, object?)[] { ("$ids", ids) });
      Stories.TripGoneItems.Note(command, "SELECT j.value AS id FROM json_each($ids) AS j WHERE NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = j.value)");
      command.Parameters.Clear();
    }

    foreach (var table in MinnexItemService.DerivedPerItem.Where(tables.Contains))
    {
      Run(command, $"""
          DELETE FROM {table}
          WHERE minnex_item_id IN (SELECT value FROM json_each($ids))
            AND NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = {table}.minnex_item_id);
          """, ("$ids", ids));
    }

    if (tables.Contains("faces"))
    {
      ForgetFaces(command, ids, deletedFaceItems);
    }

    // The jobs of Minnex Studio on a photo that is gone go with it; a result one held is swept as a file no row names.
    if (tables.Contains(Studio.StudioJobStore.Table))
    {
      Run(command, $"""
          DELETE FROM {Studio.StudioJobStore.Table}
          WHERE minnex_item_id IN (SELECT value FROM json_each($ids))
            AND NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = {Studio.StudioJobStore.Table}.minnex_item_id);
          """, ("$ids", ids));
    }

    if (!tables.Contains("item_inferred_places"))
    {
      return Array.Empty<string>();
    }

    Run(command, """
        UPDATE item_inferred_places
        SET from_minnex_item_id = (SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = item_inferred_places.from_minnex_item_id)
        WHERE from_minnex_item_id IN (SELECT value FROM json_each($ids))
          AND from_minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases);
        """, ("$ids", ids));
    return Strings(command, """
        DELETE FROM item_inferred_places
        WHERE from_minnex_item_id IN (SELECT value FROM json_each($ids))
          AND NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = item_inferred_places.from_minnex_item_id)
        RETURNING minnex_item_id;
        """, ("$ids", ids));
  }

  /// <summary>
  /// Once per library, at startup in the background: removes the rows that name minnex items merged away or taken out
  /// (<see cref="Forget"/>), the rows derived from faces that went, and the previews of revisions that no minnex item in
  /// the library holds, with their files when no other preview names them; and asks for the photos placed from a minnex
  /// item taken out to be placed again, as the library's own upkeep after photos that are gone
  /// (<see cref="EngineReason.GonePhotosTopic"/>). The rows are found on a read connection, so no writer waits while the
  /// library is read; they go in short write turns, each of which checks again that what it removes is gone, so a start
  /// that stops part way only cleans again. The version and the request are written together. Once a library is
  /// cleaned, a start reads one row.
  /// </summary>
  public static GoneRowsCleaned Clean(string databasePath, EngineDerivationRequests derivations, int rowsPerTurn = RowsPerTurn, PeopleService? people = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(derivations);
    ArgumentOutOfRangeException.ThrowIfLessThan(rowsPerTurn, 1);
    Found found;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      if (Exists(command, "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'gone_item_rows');")
          && Exists(command, "SELECT EXISTS (SELECT 1 FROM gone_item_rows WHERE id = 1 AND version >= $version);", ("$version", Version)))
      {
        return GoneRowsCleaned.None;
      }

      found = Find(command);
    }

    var placeAgain = new HashSet<string>(StringComparer.Ordinal);
    var deletedFaceItems = new HashSet<string>(StringComparer.Ordinal);
    var faceRows = 0;
    var files = new List<string>();
    foreach (var chunk in found.MinnexItems.Chunk(Math.Max(1, rowsPerTurn / MinnexItemService.DerivedPerItem.Length)))
    {
      Write(databasePath, command => placeAgain.UnionWith(Forget(command, chunk, deletedFaceItems)));
    }

    foreach (var chunk in found.FaceOrdinals.Chunk(rowsPerTurn))
    {
      Write(databasePath, command => faceRows += Delete(command, FaceRowsByOrdinal, "face_ordinal", "ordinal", Json(chunk)));
    }

    foreach (var chunk in found.FaceIds.Chunk(rowsPerTurn))
    {
      Write(databasePath, command => faceRows += Delete(command, FaceRowsById, "face_id", "id", Json(chunk)));
    }

    foreach (var chunk in found.Previews.Chunk(rowsPerTurn))
    {
      Write(databasePath, command => files.AddRange(Strings(command, $"""
          DELETE FROM thumbnail_artifacts AS t
          WHERE t.id IN (SELECT value FROM json_each($ids)) AND {PreviewOfNoMinnexItem}
          RETURNING file_path;
          """, ("$ids", Json(chunk)))));
    }

    var placed = 0;
    Action requested = () => { };
    Write(databasePath, command =>
    {
      // Only the photos still in the library are placed again.
      var photos = Strings(command, "SELECT id FROM minnex_items WHERE id IN (SELECT value FROM json_each($ids)) AND state = 'active' ORDER BY id;", ("$ids", Json(placeAgain)));
      placed = photos.Count;
      if (photos.Count > 0)
      {
        requested = derivations.Save(command, EngineDerivationRequests.TimelinePlaces, photos, EngineReason.ForLibrary(EngineReason.GonePhotosTopic));
      }

      Run(command, Schema + "INSERT INTO gone_item_rows (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;", ("$version", Version));
    });
    requested();
    if (deletedFaceItems.Count > 0)
    {
      people?.ForgetRemoved(deletedFaceItems);
    }

    return new GoneRowsCleaned(found.MinnexItems.Count, faceRows, files.Count, DeleteUnnamedFiles(databasePath, files), placed);
  }

  /// <summary>
  /// The minnex items merged away from <paramref name="since"/> to <paramref name="until"/>, both included, with the
  /// survivor each resolves to: those whose survivor is a minnex item one of the distinct ids in <paramref name="named"/>
  /// (a JSON array) names now, or every one when it is null. Two ids that resolve to one survivor find what was merged
  /// into it twice, and the dictionary keeps each once: the query sorts nothing, and each id costs two reads of an index.
  /// </summary>
  private static Dictionary<string, string> MergedAwayBetween(SqliteCommand command, string since, string until, string? named)
  {
    command.Parameters.Clear();
    command.CommandText = named is null
        ? "SELECT alias_id, minnex_item_id FROM minnex_item_aliases WHERE merged_at BETWEEN $since AND $until;"
        : """
          WITH survivors(id) AS (
              SELECT COALESCE((SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = named.value), named.value)
              FROM json_each($named) AS named)
          SELECT a.alias_id, a.minnex_item_id
          FROM survivors JOIN minnex_item_aliases AS a ON a.minnex_item_id = survivors.id
          WHERE a.merged_at BETWEEN $since AND $until;
          """;
    command.Parameters.AddWithValue("$since", since);
    command.Parameters.AddWithValue("$until", until);
    if (named is not null)
    {
      command.Parameters.AddWithValue("$named", named);
    }

    var gone = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        gone[reader.GetString(0)] = reader.GetString(1);
      }
    }

    command.Parameters.Clear();
    return gone;
  }

  private static bool FailedOrBlocked(StageExecutionResult result) =>
      result.ProviderRateLimit is null && (!result.Success || result.BlockedReason is not null);

  /// <summary>
  /// The faces recorded under minnex items that are gone (<paramref name="ids"/>, a JSON array): each goes with what was
  /// derived from it, unless intent names it or the user drew it; such a face goes to the survivor.
  /// </summary>
  private static void ForgetFaces(SqliteCommand command, string ids, HashSet<string>? deletedFaceItems)
  {
    var faces = new List<(long Ordinal, string Id, string MinnexItemId, string? Survivor, bool Kept)>();
    command.Parameters.Clear();
    command.CommandText = """
        SELECT f.ordinal, f.id, f.minnex_item_id, a.minnex_item_id,
               f.detection_source = 'manual'
               OR EXISTS (SELECT 1 FROM face_answers WHERE face_id = f.id)
               OR EXISTS (SELECT 1 FROM face_person_rejections WHERE face_id = f.id)
               OR EXISTS (SELECT 1 FROM face_pairs_apart WHERE face_a_id = f.id)
               OR EXISTS (SELECT 1 FROM face_pairs_apart WHERE face_b_id = f.id)
               OR EXISTS (SELECT 1 FROM persons WHERE portrait_face_id = f.id)
        FROM faces AS f
        LEFT JOIN minnex_item_aliases AS a ON a.alias_id = f.minnex_item_id
        WHERE f.minnex_item_id IN (SELECT value FROM json_each($ids))
          AND NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = f.minnex_item_id);
        """;
    command.Parameters.AddWithValue("$ids", ids);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        faces.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4) != 0));
      }
    }

    command.Parameters.Clear();
    foreach (var (ordinal, id, itemId, survivor, kept) in faces)
    {
      if (!kept)
      {
        FaceRecords.Delete(command, ordinal, id);
        if (deletedFaceItems is not null)
        {
          deletedFaceItems.Add(itemId);
          if (survivor is not null)
          {
            deletedFaceItems.Add(survivor);
          }
        }
      }
      else if (survivor is not null)
      {
        FaceRecords.Execute(command, "UPDATE faces SET minnex_item_id = $item WHERE ordinal = $ordinal;", ("$item", survivor), ("$ordinal", ordinal));
      }
    }
  }

  /// <summary>What the cleaning removes, as the library's read connection found it.</summary>
  private sealed record Found(IReadOnlyList<string> MinnexItems, IReadOnlyList<long> FaceOrdinals, IReadOnlyList<string> FaceIds, IReadOnlyList<string> Previews);

  /// <summary>
  /// Finds, in one read of each table, the minnex items merged away or taken out that a derived row, a face or a place
  /// given from them still names, the faces that went that a row derived from a face still names, and the previews of
  /// revisions no minnex item in the library holds.
  /// </summary>
  private static Found Find(SqliteCommand command)
  {
    var tables = MinnexItemService.ExistingTables(
        command,
        MinnexItemService.DerivedPerItem.Concat(new[] { "faces", "minnex_item_aliases", "thumbnail_artifacts", Studio.StudioJobStore.Table }).Concat(FaceRowsByOrdinal).Concat(FaceRowsById));
    var minnexItems = new HashSet<string>(StringComparer.Ordinal);
    foreach (var table in MinnexItemService.DerivedPerItem.Append("faces").Append(Studio.StudioJobStore.Table).Where(tables.Contains))
    {
      Collect(command, $"SELECT minnex_item_id FROM {table} AS t WHERE NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = t.minnex_item_id);", minnexItems);
    }

    if (tables.Contains("item_inferred_places"))
    {
      Collect(
          command,
          "SELECT from_minnex_item_id FROM item_inferred_places AS t WHERE from_minnex_item_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = t.from_minnex_item_id);",
          minnexItems);
    }

    var faceOrdinals = new HashSet<long>();
    var faceIds = new HashSet<string>(StringComparer.Ordinal);
    if (tables.Contains("faces"))
    {
      foreach (var table in FaceRowsByOrdinal.Where(tables.Contains))
      {
        command.CommandText = $"SELECT face_ordinal FROM {table} AS t WHERE NOT EXISTS (SELECT 1 FROM faces AS f WHERE f.ordinal = t.face_ordinal);";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          faceOrdinals.Add(reader.GetInt64(0));
        }
      }

      foreach (var table in FaceRowsById.Where(tables.Contains))
      {
        Collect(command, $"SELECT face_id FROM {table} AS t WHERE NOT EXISTS (SELECT 1 FROM faces AS f WHERE f.id = t.face_id);", faceIds);
      }
    }

    var previews = new HashSet<string>(StringComparer.Ordinal);
    if (tables.Contains("thumbnail_artifacts"))
    {
      Collect(command, $"SELECT t.id FROM thumbnail_artifacts AS t WHERE {PreviewOfNoMinnexItem};", previews);
    }

    return new Found(
        minnexItems.Order(StringComparer.Ordinal).ToArray(),
        faceOrdinals.Order().ToArray(),
        faceIds.Order(StringComparer.Ordinal).ToArray(),
        previews.Order(StringComparer.Ordinal).ToArray());
  }

  /// <summary>Deletes the rows of these tables whose key (<paramref name="column"/>) is one of <paramref name="keys"/> and names no face.</summary>
  private static int Delete(SqliteCommand command, IEnumerable<string> tables, string column, string faceColumn, string keys)
  {
    var deleted = 0;
    foreach (var table in MinnexItemService.ExistingTables(command, tables))
    {
      deleted += Run(command, $"""
          DELETE FROM {table}
          WHERE {column} IN (SELECT value FROM json_each($keys))
            AND NOT EXISTS (SELECT 1 FROM faces AS f WHERE f.{faceColumn} = {table}.{column});
          """, ("$keys", keys));
    }

    return deleted;
  }

  /// <summary>
  /// Deletes the preview files of removed preview rows that no preview row names, inside the thumbnail cache only, in
  /// one read of the preview paths. A file that cannot be deleted now is left; nothing names it.
  /// </summary>
  private static int DeleteUnnamedFiles(string databasePath, IReadOnlyCollection<string> storedPaths)
  {
    if (storedPaths.Count == 0)
    {
      return 0;
    }

    var unnamed = new HashSet<string>(storedPaths, StringComparer.Ordinal);
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT file_path FROM thumbnail_artifacts;";
      using var reader = command.ExecuteReader();
      while (reader.Read() && unnamed.Count > 0)
      {
        unnamed.Remove(reader.GetString(0));
      }
    }

    var folder = LibraryFiles.Folder(databasePath);
    var cacheRoot = ThumbnailCacheRoot.Resolve(databasePath);
    var deleted = 0;
    foreach (var stored in unnamed)
    {
      var path = LibraryFiles.FullPath(folder, stored);
      try
      {
        if (ThumbnailCacheRoot.Contains(cacheRoot, path) && File.Exists(path))
        {
          File.Delete(path);
          deleted++;
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        // Left for now: no row names it.
      }
    }

    return deleted;
  }

  /// <summary>One short write turn; the checkpoint its pages call for runs after the turn, so no other writer waits for the disk work.</summary>
  private static void Write(string databasePath, Action<SqliteCommand> write)
  {
    using var connection = PipelineSqlite.OpenInteractiveWriter(databasePath);
    using (PipelineSqlite.TakeWriteTurn(databasePath))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      write(command);
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }

    PipelineSqlite.CheckpointIfDue(connection, databasePath);
  }

  private static string Json(IEnumerable<string> values) => JsonSerializer.Serialize(values.Distinct(StringComparer.Ordinal).ToArray());

  private static string Json(IEnumerable<long> values) => JsonSerializer.Serialize(values.Distinct().ToArray());

  private static void Collect(SqliteCommand command, string sql, HashSet<string> into)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      into.Add(reader.GetString(0));
    }
  }

  private static List<string> Strings(SqliteCommand command, string sql, params (string Name, object? Value)[] parameters)
  {
    Bind(command, sql, parameters);
    var values = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        values.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return values;
  }

  private static bool Exists(SqliteCommand command, string sql, params (string Name, object? Value)[] parameters)
  {
    Bind(command, sql, parameters);
    var exists = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    command.Parameters.Clear();
    return exists;
  }

  private static int Run(SqliteCommand command, string sql, params (string Name, object? Value)[] parameters)
  {
    Bind(command, sql, parameters);
    var changed = command.ExecuteNonQuery();
    command.Parameters.Clear();
    return changed;
  }

  private static void Bind(SqliteCommand command, string sql, (string Name, object? Value)[] parameters)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
  }
}
