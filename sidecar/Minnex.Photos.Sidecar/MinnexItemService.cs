using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A feature that stores user intent about minnex items carries it through merges and splits.
/// Both calls run inside the transaction that merges or splits, after the file copies moved.
/// </summary>
public interface IMinnexItemIntentCarrier
{
  /// <summary>
  /// The retired minnex item's intent joins the surviving one, which holds the retired item's file
  /// copies by then: list values combine, and for a single value set on both the most recent edit
  /// wins, the other kept as a displaced value.
  /// </summary>
  void Merge(SqliteCommand command, string survivingMinnexItemId, string retiredMinnexItemId, string now);

  /// <summary>The new minnex item receives a copy of the original minnex item's intent.</summary>
  void Split(SqliteCommand command, string originalMinnexItemId, string newMinnexItemId, string movedFileCopyId, string now);
}

/// <summary>The identity record of a minnex item captured before a merge retires it, so undo can restore it.</summary>
public sealed record RetiredMinnexItem(
    string Id,
    long Ordinal,
    string CreatedAt,
    string DisplayName,
    string CanonicalFileCopyId,
    bool HasUserIntent,
    IReadOnlyList<string> FileCopyIds,
    IReadOnlyList<string> AliasIds,
    IReadOnlyList<long> EventIds);

/// <summary>
/// The operations on minnex items: the canonical copy, merge with alias, split, joining a file
/// copy, deletion and restoring. Duplicate detection, related-capture pairing and user commands
/// call it. Each operation has a form on the caller's command inside an engine write transaction,
/// and most have a form that writes in its own transaction.
/// </summary>
public sealed class MinnexItemService
{
  private readonly string databasePath;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly IReadOnlyList<IMinnexItemIntentCarrier> intentCarriers;

  /// <summary>Raised when a minnex item is deleted, restored, or retired into another item.</summary>
  public event Action<string>? ItemStateChanged;

  public MinnexItemService(string databasePath, Func<DateTimeOffset>? utcNow = null, IReadOnlyList<IMinnexItemIntentCarrier>? intentCarriers = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.intentCarriers = intentCarriers ?? Array.Empty<IMinnexItemIntentCarrier>();
  }

  /// <summary>Merges two minnex items in its own transaction. Returns the surviving id, or null when they cannot merge.</summary>
  public string? Merge(string minnexItemId, string otherMinnexItemId, string reason)
  {
    var (survivorId, retiredId) = Write(command =>
    {
      var left = Read(command, minnexItemId);
      var right = Read(command, otherMinnexItemId);
      var merged = Merge(command, minnexItemId, otherMinnexItemId, reason, Now());
      if (merged is null || left is null || right is null)
      {
        return (merged, (string?)null);
      }

      var retired = string.Equals(merged, left.Id, StringComparison.Ordinal) ? right.Id : left.Id;
      return (merged, retired);
    });

    if (survivorId is not null)
    {
      ItemStateChanged?.Invoke(survivorId);
      if (retiredId is not null)
      {
        ItemStateChanged?.Invoke(retiredId);
      }
    }

    return survivorId;
  }

  /// <summary>
  /// Merges two minnex items. The one created first (then the lowest id) keeps its id; the other
  /// id becomes an alias that resolves to it, and its file copies, history and intent join it.
  /// <c>has_user_intent</c> is set when either had it. A deleted minnex item never takes part.
  /// Returns the surviving id, or null when the two are one minnex item or one is deleted.
  /// </summary>
  public string? Merge(SqliteCommand command, string minnexItemId, string otherMinnexItemId, string reason, string now) =>
      Merge(command, minnexItemId, otherMinnexItemId, reason, now, carryIntent: true);

  /// <summary>
  /// Merges two minnex items into the oldest as <see cref="Merge(SqliteCommand, string, string, string, string)"/> does,
  /// without calling any <see cref="IMinnexItemIntentCarrier"/>: the user intent service calls it for
  /// <c>minnexItems.addCopies</c> and carries intent itself inside the same change set. Capture roles stay on their file copies.
  /// </summary>
  public string? MergeWithoutCarry(SqliteCommand command, string minnexItemId, string otherMinnexItemId, string reason, string now) =>
      Merge(command, minnexItemId, otherMinnexItemId, reason, now, carryIntent: false);

  private string? Merge(SqliteCommand command, string minnexItemId, string otherMinnexItemId, string reason, string now, bool carryIntent)
  {
    ArgumentNullException.ThrowIfNull(command);
    var left = Read(command, minnexItemId);
    var right = Read(command, otherMinnexItemId);
    if (left is null || right is null || left.Id == right.Id || left.State == "deleted" || right.State == "deleted")
    {
      return null;
    }

    var (survivor, retired) = string.CompareOrdinal(left.CreatedAt, right.CreatedAt) switch
    {
      < 0 => (left, right),
      > 0 => (right, left),
      _ => string.CompareOrdinal(left.Id, right.Id) <= 0 ? (left, right) : (right, left),
    };

    Retire(command, survivor.Id, retired, now);
    MinnexItems.AddEvent(command, survivor.Id, null, MinnexItemEventKinds.Merged, new { retiredMinnexItemId = retired.Id, reason }, now);
    if (carryIntent)
    {
      foreach (var carrier in intentCarriers)
      {
        carrier.Merge(command, survivor.Id, retired.Id, now);
      }
    }

    MinnexItems.Refresh(command, survivor.Id, now);
    return survivor.Id;
  }

  /// <summary>Captures a minnex item's identity record, file copies, aliases and events before a merge retires it.</summary>
  public static RetiredMinnexItem Snapshot(SqliteCommand command, string minnexItemId)
  {
    ArgumentNullException.ThrowIfNull(command);
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var id = MinnexItems.ResolveId(connection, minnexItemId, command.Transaction)
        ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");

    command.Parameters.Clear();
    command.CommandText = "SELECT id, ordinal, created_at, display_name, canonical_file_copy_id, has_user_intent FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", id);
    string itemId;
    long ordinal;
    string createdAt;
    string displayName;
    string canonicalFileCopyId;
    bool hasUserIntent;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");
      }

      itemId = reader.GetString(0);
      ordinal = reader.GetInt64(1);
      createdAt = reader.GetString(2);
      displayName = reader.GetString(3);
      canonicalFileCopyId = reader.GetString(4);
      hasUserIntent = reader.GetInt32(5) == 1;
    }

    var fileCopyIds = ReadCopyIds(command, itemId);
    command.Parameters.Clear();
    command.CommandText = "SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id ORDER BY alias_id;";
    command.Parameters.AddWithValue("$id", itemId);
    var aliasIds = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        aliasIds.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT id FROM minnex_item_events WHERE minnex_item_id = $id ORDER BY id;";
    command.Parameters.AddWithValue("$id", itemId);
    var eventIds = new List<long>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        eventIds.Add(reader.GetInt64(0));
      }
    }

    command.Parameters.Clear();
    return new RetiredMinnexItem(itemId, ordinal, createdAt, displayName, canonicalFileCopyId, hasUserIntent, fileCopyIds, aliasIds, eventIds);
  }

  /// <summary>
  /// Restores a minnex item that a user join retired: reinserts its <c>minnex_items</c> row with its original id and
  /// ordinal, moves back every file copy of its snapshot still in <paramref name="survivorId"/> with capture roles
  /// unchanged, restores its aliases and events, writes a <c>split</c> event on the survivor, refreshes both items,
  /// and forgets derived per-item rows for both so file-copy derivations rebuild them.
  /// </summary>
  public void Restore(SqliteCommand command, string survivorId, RetiredMinnexItem item, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(item);

    var survivorCopies = ReadCopyIds(command, survivorId);
    var survivorCopySet = survivorCopies.ToHashSet(StringComparer.Ordinal);
    var returningCopies = item.FileCopyIds.Where(survivorCopySet.Contains).ToList();
    if (returningCopies.Count == 0)
    {
      return;
    }

    var survivor = Read(command, survivorId)
        ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{survivorId}' was not found.");
    var restoredCanonical = returningCopies.Contains(item.CanonicalFileCopyId, StringComparer.Ordinal)
        ? item.CanonicalFileCopyId
        : returningCopies[0];

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO minnex_items (ordinal, id, canonical_file_copy_id, display_name, has_user_intent, created_at, updated_at)
        VALUES ($ordinal, $id, $canonicalFileCopyId, $displayName, $hasUserIntent, $createdAt, $now);
        """;
    command.Parameters.AddWithValue("$ordinal", item.Ordinal);
    command.Parameters.AddWithValue("$id", item.Id);
    command.Parameters.AddWithValue("$canonicalFileCopyId", restoredCanonical);
    command.Parameters.AddWithValue("$displayName", item.DisplayName);
    command.Parameters.AddWithValue("$hasUserIntent", item.HasUserIntent ? 1 : 0);
    command.Parameters.AddWithValue("$createdAt", item.CreatedAt);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();

    foreach (var copyId in returningCopies)
    {
      command.CommandText = "UPDATE file_copies SET minnex_item_id = $restored WHERE id = $fileCopyId AND minnex_item_id = $survivor;";
      command.Parameters.AddWithValue("$restored", item.Id);
      command.Parameters.AddWithValue("$fileCopyId", copyId);
      command.Parameters.AddWithValue("$survivor", survivor.Id);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      MoveFacesOf(command, copyId, item.Id);
    }

    command.CommandText = "DELETE FROM minnex_item_aliases WHERE alias_id = $id;";
    command.Parameters.AddWithValue("$id", item.Id);
    command.ExecuteNonQuery();
    command.Parameters.Clear();

    foreach (var aliasId in item.AliasIds)
    {
      command.CommandText = "UPDATE minnex_item_aliases SET minnex_item_id = $restored WHERE alias_id = $aliasId AND minnex_item_id = $survivor;";
      command.Parameters.AddWithValue("$restored", item.Id);
      command.Parameters.AddWithValue("$aliasId", aliasId);
      command.Parameters.AddWithValue("$survivor", survivor.Id);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
    }

    foreach (var eventId in item.EventIds)
    {
      command.CommandText = "UPDATE minnex_item_events SET minnex_item_id = $restored WHERE id = $eventId AND minnex_item_id = $survivor;";
      command.Parameters.AddWithValue("$restored", item.Id);
      command.Parameters.AddWithValue("$eventId", eventId);
      command.Parameters.AddWithValue("$survivor", survivor.Id);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
    }

    if (returningCopies.Contains(survivor.CanonicalFileCopyId, StringComparer.Ordinal))
    {
      ChooseRemainingCanonicalCopy(command, survivor.Id);
    }

    MinnexItems.AddEvent(command, survivor.Id, null, MinnexItemEventKinds.Split, new { restoredMinnexItemId = item.Id, reason = "undo_add_copy" }, now);
    MinnexItems.Refresh(command, survivor.Id, now);
    MinnexItems.Refresh(command, item.Id, now);
    ApplyCanonicalValues(command, survivor.Id, now);
    ApplyCanonicalValues(command, item.Id, now);
    ForgetDerivedPerItem(command, survivor.Id, item.Id);
  }

  /// <summary>Splits a file copy out of its minnex item in its own transaction. Returns the new minnex item id.</summary>
  public string Split(string minnexItemId, string fileCopyId) =>
      Write(command => Split(command, minnexItemId, fileCopyId, Now()));

  /// <summary>
  /// "Not the same photo": the file copy moves to a new minnex item with the faces found on it, the
  /// new minnex item receives a copy of the original minnex item's user intent, a "not the same
  /// photo" decision is recorded for each pair of the moved copy and a remaining copy, and a
  /// capture role of the moved copy is removed. Only the user splits; no automatic sweep calls it.
  /// </summary>
  public string Split(SqliteCommand command, string minnexItemId, string fileCopyId, string now) =>
      Split(command, minnexItemId, fileCopyId, now, recordAndCarry: true);

  /// <summary>
  /// Moves a file copy out of its minnex item into a new minnex item as <see cref="Split(SqliteCommand, string, string, string)"/>
  /// does, without recording the pair decisions or carrying intent: the user intent service
  /// calls it for "Not the same photo" and records both itself in the same transaction.
  /// Returns the new minnex item id.
  /// </summary>
  public string MoveToNewMinnexItem(SqliteCommand command, string minnexItemId, string fileCopyId, string now) =>
      Split(command, minnexItemId, fileCopyId, now, recordAndCarry: false);

  private string Split(SqliteCommand command, string minnexItemId, string fileCopyId, string now, bool recordAndCarry)
  {
    ArgumentNullException.ThrowIfNull(command);
    var item = Read(command, minnexItemId)
        ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");
    var copies = ReadCopyIds(command, item.Id);
    if (!copies.Contains(fileCopyId, StringComparer.Ordinal))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "file_copy_not_in_minnex_item", $"File copy '{fileCopyId}' is not a file copy of minnex item '{item.Id}'.");
    }

    if (copies.Count < 2)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "minnex_item_has_one_file_copy", "A minnex item with one file copy cannot be split.");
    }

    var newId = $"{MinnexItems.IdPrefix}{Guid.NewGuid():N}";
    command.Parameters.Clear();
    command.CommandText = """
        SELECT c.active_revision_id, COALESCE(resolution.display_name, c.relative_path)
        FROM file_copies AS c
        LEFT JOIN file_copy_resolutions AS resolution ON resolution.revision_id = c.active_revision_id
        WHERE c.id = $fileCopyId;
        """;
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    string? activeRevisionId;
    string displayName;
    using (var reader = command.ExecuteReader())
    {
      reader.Read();
      activeRevisionId = reader.IsDBNull(0) ? null : reader.GetString(0);
      displayName = PathKeys.Split(reader.GetString(1)).Name;
    }

    MinnexItems.Insert(command, newId, fileCopyId, activeRevisionId, displayName, now);
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE file_copies SET minnex_item_id = $newId, capture_role = NULL WHERE id = $fileCopyId;
        UPDATE minnex_items SET has_user_intent = $intent WHERE id = $newId;
        """;
    command.Parameters.AddWithValue("$newId", newId);
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$intent", item.HasUserIntent ? 1 : 0);
    command.ExecuteNonQuery();
    MoveFacesOf(command, fileCopyId, newId);

    if (recordAndCarry)
    {
      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO file_copy_pair_decisions (file_copy_a_id, file_copy_b_id, decision, reason, decided_at)
          VALUES ($a, $b, 'not_same_photo', 'user_split', $now)
          ON CONFLICT (file_copy_a_id, file_copy_b_id) DO UPDATE SET decision = 'not_same_photo', reason = excluded.reason, decided_at = excluded.decided_at, change_id = NULL;
          """;
      var a = command.Parameters.Add("$a", SqliteType.Text);
      var b = command.Parameters.Add("$b", SqliteType.Text);
      command.Parameters.AddWithValue("$now", now);
      foreach (var remaining in copies.Where(id => id != fileCopyId))
      {
        var ordered = string.CompareOrdinal(remaining, fileCopyId) < 0 ? (remaining, fileCopyId) : (fileCopyId, remaining);
        a.Value = ordered.Item1;
        b.Value = ordered.Item2;
        command.ExecuteNonQuery();
      }
    }

    command.Parameters.Clear();
    if (item.CanonicalFileCopyId == fileCopyId)
    {
      ChooseRemainingCanonicalCopy(command, item.Id);
    }

    if (recordAndCarry)
    {
      foreach (var carrier in intentCarriers)
      {
        carrier.Split(command, item.Id, newId, fileCopyId, now);
      }
    }

    MinnexItems.AddEvent(command, item.Id, fileCopyId, MinnexItemEventKinds.Split, new { newMinnexItemId = newId }, now);
    MinnexItems.AddEvent(command, newId, fileCopyId, MinnexItemEventKinds.Split, new { fromMinnexItemId = item.Id }, now);
    MinnexItems.Refresh(command, item.Id, now);
    MinnexItems.Refresh(command, newId, now);
    ApplyCanonicalValues(command, item.Id, now);
    ApplyCanonicalValues(command, newId, now);
    return newId;
  }

  /// <summary>Sets the canonical copy in its own transaction.</summary>
  public void SetCanonicalCopy(string minnexItemId, string fileCopyId) =>
      Write(command =>
      {
        SetCanonicalCopy(command, minnexItemId, fileCopyId, Now());
        return true;
      });

  /// <summary>
  /// Makes a file copy of the minnex item its canonical copy: the minnex item shows it (unless it is
  /// gone), and while its values come from resolution they follow it.
  /// </summary>
  public void SetCanonicalCopy(SqliteCommand command, string minnexItemId, string fileCopyId, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    var item = Read(command, minnexItemId)
        ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");
    if (!ReadCopyIds(command, item.Id).Contains(fileCopyId, StringComparer.Ordinal))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "file_copy_not_in_minnex_item", $"File copy '{fileCopyId}' is not a file copy of minnex item '{item.Id}'.");
    }

    command.Parameters.Clear();
    command.CommandText = "UPDATE minnex_items SET canonical_file_copy_id = $fileCopyId, updated_at = $now WHERE id = $id;";
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$id", item.Id);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    MinnexItems.Refresh(command, item.Id, now);
    ApplyCanonicalValues(command, item.Id, now);
  }

  /// <summary>
  /// "It is this photo": moves a file copy into a minnex item with the faces found on it, and
  /// removes its capture role. When the minnex item it leaves holds no other file copy, that
  /// minnex item is retired as an alias of the one it joined, with its history and
  /// <c>has_user_intent</c>, and its id is returned; otherwise null. Pair decisions and intent are
  /// the caller's: the user intent service calls it, removes the decisions and carries the intent
  /// in the same transaction.
  /// </summary>
  public string? JoinFileCopy(SqliteCommand command, string minnexItemId, string fileCopyId, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    var item = Read(command, minnexItemId)
        ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");
    if (item.State == "deleted")
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "minnex_item_deleted", $"Minnex item '{item.Id}' is deleted.");
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT minnex_item_id FROM file_copies WHERE id = $fileCopyId;";
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    var from = command.ExecuteScalar() as string
        ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "file_copy_not_found", $"File copy '{fileCopyId}' was not found.");
    command.Parameters.Clear();
    if (from == item.Id)
    {
      return null;
    }

    var source = Read(command, from)
        ?? throw new InvalidOperationException($"File copy '{fileCopyId}' names minnex item '{from}', which does not exist.");
    command.CommandText = "UPDATE file_copies SET minnex_item_id = $id, capture_role = NULL WHERE id = $fileCopyId;";
    command.Parameters.AddWithValue("$id", item.Id);
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    MoveFacesOf(command, fileCopyId, item.Id);

    if (ReadCopyIds(command, source.Id).Count == 0)
    {
      Retire(command, item.Id, source, now);
      MinnexItems.AddEvent(command, item.Id, fileCopyId, MinnexItemEventKinds.Merged, new { retiredMinnexItemId = source.Id, reason = "user_join" }, now);
      MinnexItems.Refresh(command, item.Id, now);
      return source.Id;
    }

    if (source.CanonicalFileCopyId == fileCopyId)
    {
      ChooseRemainingCanonicalCopy(command, source.Id);
    }

    MinnexItems.AddEvent(command, item.Id, fileCopyId, MinnexItemEventKinds.Merged, new { fromMinnexItemId = source.Id, reason = "user_join" }, now);
    MinnexItems.AddEvent(command, source.Id, fileCopyId, MinnexItemEventKinds.Split, new { toMinnexItemId = item.Id }, now);
    MinnexItems.Refresh(command, item.Id, now);
    MinnexItems.Refresh(command, source.Id, now);
    ApplyCanonicalValues(command, source.Id, now);
    return null;
  }

  /// <summary>
  /// Joins file copies a scan just made minnex items for to the photos whose bytes they have, as one of their file
  /// copies, in one write transaction with its statements prepared once: the minnex item made for the file copy is
  /// retired as an alias of the photo. That minnex item holds the file copy alone, has no user intent and nothing was
  /// derived for it yet, so nothing else moves. The photo keeps the file it shows and its state: a deleted photo stays
  /// deleted.
  /// </summary>
  public sealed class FreshFileCopyJoins : IDisposable
  {
    private readonly SqliteCommand join;
    private readonly SqliteCommand history;

    /// <summary>The joins of the transaction <paramref name="command"/> writes in.</summary>
    public FreshFileCopyJoins(SqliteCommand command)
    {
      ArgumentNullException.ThrowIfNull(command);
      var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
      join = connection.CreateCommand();
      join.Transaction = command.Transaction;
      join.CommandText = """
          UPDATE file_copies SET minnex_item_id = $photo WHERE id = $fileCopyId;
          INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ($fresh, $photo, $now)
          ON CONFLICT (alias_id) DO UPDATE SET minnex_item_id = excluded.minnex_item_id, merged_at = excluded.merged_at;
          DELETE FROM minnex_items WHERE id = $fresh;
          UPDATE minnex_items
          SET file_copy_count = file_copy_count + 1,
              all_copies_missing = CASE WHEN EXISTS (SELECT 1 FROM file_copies WHERE id = $fileCopyId AND state = 'present') THEN 0 ELSE all_copies_missing END,
              updated_at = $now
          WHERE id = $photo;
          """;
      history = connection.CreateCommand();
      history.Transaction = command.Transaction;
      history.CommandText = "INSERT INTO minnex_item_events (minnex_item_id, file_copy_id, kind, detail, at) VALUES ($photo, $fileCopyId, $kind, $detail, $now);";
    }

    public void Join(string photoId, string freshMinnexItemId, string fileCopyId, string reason, string now)
    {
      join.Parameters.Clear();
      join.Parameters.AddWithValue("$photo", photoId);
      join.Parameters.AddWithValue("$fresh", freshMinnexItemId);
      join.Parameters.AddWithValue("$fileCopyId", fileCopyId);
      join.Parameters.AddWithValue("$now", now);
      join.ExecuteNonQuery();
      history.Parameters.Clear();
      history.Parameters.AddWithValue("$photo", photoId);
      history.Parameters.AddWithValue("$fileCopyId", fileCopyId);
      history.Parameters.AddWithValue("$kind", MinnexItemEventKinds.Merged);
      history.Parameters.AddWithValue("$detail", System.Text.Json.JsonSerializer.Serialize(new { retiredMinnexItemId = freshMinnexItemId, reason }));
      history.Parameters.AddWithValue("$now", now);
      history.ExecuteNonQuery();
    }

    public void Dispose()
    {
      join.Dispose();
      history.Dispose();
    }
  }

  /// <summary>
  /// A minnex item a scan made joins a photo whose bytes all its file copies have: the file it was made for and the
  /// copies that joined it before its own file was decided. It is retired as an alias of the photo with everything it
  /// holds, as a merge retires a minnex item; the photo keeps the file it shows and its state.
  /// </summary>
  public static void JoinCopiesOfPhoto(SqliteCommand command, string photoId, string minnexItemId, string fileCopyId, string reason, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    var retired = Read(command, minnexItemId) ?? throw new InvalidOperationException($"Minnex item '{minnexItemId}' was not found.");
    Retire(command, photoId, retired, now);
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE minnex_items
        SET file_copy_count = (SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $photo),
            all_copies_missing = CASE WHEN EXISTS (SELECT 1 FROM file_copies WHERE minnex_item_id = $photo AND state = 'present') THEN 0 ELSE all_copies_missing END,
            updated_at = $now
        WHERE id = $photo;
        """;
    command.Parameters.AddWithValue("$photo", photoId);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    MinnexItems.AddEvent(command, photoId, fileCopyId, MinnexItemEventKinds.Merged, new { retiredMinnexItemId = retired.Id, reason }, now);
  }

  /// <summary>
  /// Deletes a minnex item: it goes to recently deleted and no file is touched. A scan still
  /// recognizes its file copies and never brings it back; duplicate detection never merges into it.
  /// </summary>
  public void Delete(string minnexItemId) => SetState(minnexItemId, "deleted");

  /// <summary>Brings a minnex item back from recently deleted.</summary>
  public void Restore(string minnexItemId) => SetState(minnexItemId, "active");

  /// <summary>The minnex item an id names: itself, or the one an alias resolves to; null when neither exists.</summary>
  public string? ResolveId(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return MinnexItems.ResolveId(connection, minnexItemId);
  }

  /// <summary>
  /// Sets a minnex item's state. Its weather waits only while it is in the library: a deleted item stops waiting, and a
  /// restored one whose weather says the service was not reached waits again.
  /// </summary>
  private void SetState(string minnexItemId, string state)
  {
    var (itemId, aliases) = Write(command =>
    {
      var item = Read(command, minnexItemId)
          ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");
      var itemAliases = new List<string>();
      command.Parameters.Clear();
      command.CommandText = "SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id;";
      command.Parameters.AddWithValue("$id", item.Id);
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          itemAliases.Add(reader.GetString(0));
        }
      }

      command.Parameters.Clear();
      command.CommandText = """
          UPDATE minnex_items
          SET state = $state, deleted_at = CASE WHEN $state = 'deleted' THEN $now END, updated_at = $now
          WHERE id = $id;
          """;
      command.Parameters.AddWithValue("$state", state);
      command.Parameters.AddWithValue("$now", Now());
      command.Parameters.AddWithValue("$id", item.Id);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      if (ExistingTables(command, new[] { "item_weather_waits" }).Count == 1)
      {
        if (state == "deleted")
        {
          Stories.WeatherRetryRows.ForgetWait(command, item.Id);
        }
        else
        {
          Stories.WeatherRetryRows.WaitAsStored(command, item.Id, utcNow());
        }
      }

      return (item.Id, itemAliases);
    });

    ItemStateChanged?.Invoke(itemId);
    if (!string.Equals(itemId, minnexItemId, StringComparison.Ordinal))
    {
      ItemStateChanged?.Invoke(minnexItemId);
    }

    foreach (var alias in aliases)
    {
      ItemStateChanged?.Invoke(alias);
    }
  }

  /// <summary>
  /// Retires a minnex item into a surviving one: its file copies, history and aliases move to the
  /// survivor, its id becomes an alias of the survivor, and the survivor has user intent when
  /// either had it.
  /// </summary>
  private static void Retire(SqliteCommand command, string survivorId, MinnexItemState retired, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE file_copies SET minnex_item_id = $survivor WHERE minnex_item_id = $retired;
        UPDATE minnex_item_events SET minnex_item_id = $survivor WHERE minnex_item_id = $retired;
        UPDATE minnex_item_aliases SET minnex_item_id = $survivor WHERE minnex_item_id = $retired;
        INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ($retired, $survivor, $now)
        ON CONFLICT (alias_id) DO UPDATE SET minnex_item_id = excluded.minnex_item_id, merged_at = excluded.merged_at;
        UPDATE minnex_items SET has_user_intent = MAX(has_user_intent, $retiredIntent), updated_at = $now WHERE id = $survivor;
        DELETE FROM minnex_items WHERE id = $retired;
        """;
    command.Parameters.AddWithValue("$survivor", survivorId);
    command.Parameters.AddWithValue("$retired", retired.Id);
    command.Parameters.AddWithValue("$retiredIntent", retired.HasUserIntent ? 1 : 0);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    ForgetDerivedRows(command, survivorId, retired.Id);
  }

  /// <summary>
  /// The rows the engine derived for one minnex item alone: its readings, places, weather, people, trip and
  /// neighbours. None is user intent, which the intent carriers move; each is made again for the survivor.
  /// The day an item is counted on is left for the day summaries, which take the merged-away item off that day.
  /// </summary>
  internal static readonly string[] DerivedPerItem =
  {
    "effective_values", "item_time_zones", "item_places", "item_inferred_places", "item_at_places", "item_weather",
    "item_weather_waits", "activity_links", "trip_items", "item_people", "similar_items", "face_detections", "face_readings", "pet_detections",
    "image_embeddings", "copy_descriptors", "image_readings", "item_species", "text_in_photos", "sensitivity_detector_readings", "item_sensitivity", "pick_scores",
    "color_profiles", "color_swatches", "stack_levels", "item_food",
  };

  /// <summary>
  /// Removes what was derived for a retired minnex item, so no count or list reads it beside its survivor. Its faces
  /// were found on file copies that are the survivor's now, so they become the survivor's with their answers; the
  /// photos it placed are the survivor's to place.
  /// </summary>
  private static void ForgetDerivedRows(SqliteCommand command, string survivorId, string retiredId)
  {
    var tables = ExistingTables(command, DerivedPerItem.Append("faces").Append(Stories.TripGoneItems.Table));
    ForgetDerivedPerItem(command, tables, retiredId);
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$survivor", survivorId);
    command.Parameters.AddWithValue("$retired", retiredId);

    if (tables.Contains("item_inferred_places"))
    {
      command.CommandText = "UPDATE item_inferred_places SET from_minnex_item_id = $survivor WHERE from_minnex_item_id = $retired;";
      command.ExecuteNonQuery();
    }

    if (tables.Contains("faces"))
    {
      command.CommandText = "UPDATE faces SET minnex_item_id = $survivor WHERE minnex_item_id = $retired;";
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>Deletes all <see cref="DerivedPerItem"/> rows for the given minnex items without moving faces.</summary>
  private static void ForgetDerivedPerItem(SqliteCommand command, params string[] minnexItemIds)
  {
    var tables = ExistingTables(command, DerivedPerItem.Append(Stories.TripGoneItems.Table));
    ForgetDerivedPerItem(command, tables, minnexItemIds);
  }

  private static void ForgetDerivedPerItem(SqliteCommand command, HashSet<string> tables, params string[] minnexItemIds)
  {
    foreach (var id in minnexItemIds)
    {
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$item", id);
      if (tables.Contains(Stories.TripGoneItems.Table))
      {
        Stories.TripGoneItems.Note(command, "SELECT $item AS id");
      }

      foreach (var table in DerivedPerItem.Where(tables.Contains))
      {
        command.CommandText = $"DELETE FROM {table} WHERE minnex_item_id = $item;";
        command.ExecuteNonQuery();
      }
    }

    command.Parameters.Clear();
  }

  /// <summary>
  /// The faces found on a file copy follow it to the minnex item it moves to, with their answers: the minnex item
  /// shows them or folds them into the faces of the file it shows. A face the user drew is intent, and the intent
  /// service moves it (<see cref="IntentCarry.MoveDrawnFaces"/>).
  /// </summary>
  private static void MoveFacesOf(SqliteCommand command, string fileCopyId, string minnexItemId)
  {
    if (!ExistingTables(command, new[] { "faces" }).Contains("faces"))
    {
      return;
    }

    command.CommandText = "UPDATE faces SET minnex_item_id = $item WHERE file_copy_id = $fileCopyId AND detection_source <> 'manual';";
    command.Parameters.AddWithValue("$item", minnexItemId);
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The tables among these that the library has.</summary>
  internal static HashSet<string> ExistingTables(SqliteCommand command, IEnumerable<string> names)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN (SELECT value FROM json_each($names));";
    command.Parameters.AddWithValue("$names", System.Text.Json.JsonSerializer.Serialize(names.ToArray()));
    var tables = new HashSet<string>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        tables.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return tables;
  }

  /// <summary>The oldest remaining copy that is present becomes canonical; duplicate detection or the user may choose again.</summary>
  private static void ChooseRemainingCanonicalCopy(SqliteCommand command, string minnexItemId)
  {
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE minnex_items
        SET canonical_file_copy_id = (
            SELECT id FROM file_copies WHERE minnex_item_id = $id
            ORDER BY state = 'present' DESC, first_seen_at, id LIMIT 1)
        WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The values of the canonical copy's active revision, while the minnex item's values come from resolution.</summary>
  private static void ApplyCanonicalValues(SqliteCommand command, string minnexItemId, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT c.id, c.active_revision_id
        FROM minnex_items AS m JOIN file_copies AS c ON c.id = m.canonical_file_copy_id
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    string? fileCopyId = null;
    string? revisionId = null;
    using (var reader = command.ExecuteReader())
    {
      if (reader.Read())
      {
        fileCopyId = reader.GetString(0);
        revisionId = reader.IsDBNull(1) ? null : reader.GetString(1);
      }
    }

    command.Parameters.Clear();
    if (fileCopyId is not null && revisionId is not null)
    {
      FileCopyResolutionStore.ApplyToMinnexItem(command, fileCopyId, revisionId, now);
    }
  }

  private static MinnexItemState? Read(SqliteCommand command, string minnexItemId)
  {
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var id = MinnexItems.ResolveId(connection, minnexItemId, command.Transaction);
    if (id is null)
    {
      return null;
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT id, state, canonical_file_copy_id, has_user_intent, created_at FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    var state = reader.Read()
        ? new MinnexItemState(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3) == 1, reader.GetString(4))
        : null;
    reader.Close();
    command.Parameters.Clear();
    return state;
  }

  private static List<string> ReadCopyIds(SqliteCommand command, string minnexItemId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT id FROM file_copies WHERE minnex_item_id = $id ORDER BY first_seen_at, id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    var ids = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return ids;
  }

  private T Write<T>(Func<SqliteCommand, T> write)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var result = write(command);
    transaction.Commit();
    return result;
  }

  private string Now() => utcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  private sealed record MinnexItemState(string Id, string State, string CanonicalFileCopyId, bool HasUserIntent, string CreatedAt);
}
