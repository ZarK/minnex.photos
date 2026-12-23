using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One row of <c>intent_changes</c>: one key going from a value before to a value after.</summary>
internal sealed record IntentChangeRow(
    long RowId,
    string Id,
    string ChangeSetId,
    int Seq,
    string Actor,
    IntentKey Key,
    string? Before,
    string? After,
    string? Reason,
    string? MinnexItemId,
    string? PersonId,
    string? DisplacedChangeId,
    string? RevertsChangeId,
    string? RevertedByChangeId);

internal enum IntentRevertOutcome
{
  Reverted,

  /// <summary>A later change set the key again; it stays as it is.</summary>
  ChangedSince,

  /// <summary>The key already holds the value it had before the change.</summary>
  AlreadyReverted,
}

/// <summary>What a change set records besides its changes. Without a group, the change set is its own group.</summary>
internal sealed record IntentChangeSetDraft(
    string Command,
    string Action,
    string Surface,
    string? Group,
    string? Session,
    string? TraceId,
    string? SpanId,
    string? RevertsChangeSetId = null);

/// <summary>
/// One intent write transaction: it writes intent values through their stores and records every
/// change in the change log. A command writes one change set; an undo of a group writes one
/// revert change set per change set it reverts.
/// </summary>
/// <remarks>
/// Which change set the current value of a key is the setter of the key. It follows from the
/// newest change of the key: a normal change set it; a revert change restores the value from
/// before the change it reverts, so the setter is the change that one displaced. A change can be
/// reverted only while the key still holds its result; otherwise a later change set the key again
/// and the key stays as it is ("changed since").
/// </remarks>
internal sealed class IntentWriteContext : IntentSqlContext
{
  private const string ChangeColumns = "rowid, id, change_set_id, seq, actor, target_kind, target_id, target_id2, field, before, after, reason, minnex_item_id, person_id, displaced_change_id, reverts_change_id, reverted_by_change_id";

  private readonly Func<string, string> newId;
  private readonly List<string> logIds = new();
  private readonly List<string> changeSetIds = new();
  private readonly List<string> minnexItems = new();
  private readonly HashSet<string> minnexItemSet = new(StringComparer.Ordinal);
  private readonly List<string> persons = new();
  private readonly HashSet<string> personSet = new(StringComparer.Ordinal);
  private readonly List<string> writeKinds = new();
  private readonly Dictionary<string, JsonNode?> created = new(StringComparer.Ordinal);
  private readonly Dictionary<string, string> groups = new(StringComparer.Ordinal);
  private readonly List<string> queuedDerivations = new();
  private readonly HashSet<string> scanItems = new(StringComparer.Ordinal);
  private IntentChangeSetDraft? draft;
  private string? changeSetId;
  private int seq;

  public IntentWriteContext(SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset now, string origin, Func<string, string> newId)
      : base(connection, transaction)
  {
    NowValue = now;
    Now = IntentText.FormatUtc(now);
    Origin = origin;
    this.newId = newId;
  }

  public DateTimeOffset NowValue { get; }

  /// <summary>The time of the transaction as UTC ISO text.</summary>
  public string Now { get; }

  /// <summary>Who made the decision: user, engine or migration.</summary>
  public string Origin { get; }

  public IReadOnlyList<string> LogIds => logIds;

  public IReadOnlyList<string> ChangeSetIds => changeSetIds;

  public IReadOnlyList<string> MinnexItems => minnexItems;

  public IReadOnlyList<string> Persons => persons;

  public IReadOnlyList<string> WriteKinds => writeKinds;

  public IReadOnlyDictionary<string, JsonNode?> Created => created;

  /// <summary>The derivations the written change sets queued, each once, in order.</summary>
  public IReadOnlyList<string> QueuedDerivations => queuedDerivations;

  /// <summary>Minnex items whose manual scan intent or scan rejection changed in this transaction.</summary>
  public IReadOnlyCollection<string> ScanItems => scanItems;

  /// <summary>The group of a change set this transaction wrote.</summary>
  public string GroupOf(string changeSetId) => groups[changeSetId];

  /// <summary>The number of changes of the current change set.</summary>
  public int ChangeCount => seq;

  public string? CurrentChangeSetId => changeSetId;

  public string NewId(string prefix) => newId(prefix);

  public void StartChangeSet(IntentChangeSetDraft changeSet)
  {
    if (draft is not null)
    {
      throw new InvalidOperationException("A change set is already open.");
    }

    draft = changeSet;
    changeSetId = newId("intent_change_set");
    seq = 0;
  }

  /// <summary>
  /// Writes the change set row when it holds changes and returns its id; an empty change set
  /// leaves no row. <paramref name="action"/> replaces the draft's action when the command chose
  /// a more precise one while it ran.
  /// </summary>
  public string? FinishChangeSet(string label, IReadOnlyList<string> derivations, string? action = null)
  {
    var open = draft ?? throw new InvalidOperationException("No change set is open.");
    var id = changeSetId!;
    var count = seq;
    draft = null;
    changeSetId = null;
    seq = 0;
    if (count == 0)
    {
      return null;
    }

    var insert = Command("""
        INSERT INTO intent_change_sets (id, command, action, label, surface, origin, group_id, session_id, reverts_change_set_id, derivations, trace_id, span_id, created_at, change_count)
        VALUES ($id, $command, $action, $label, $surface, $origin, $group, $session, $reverts, $derivations, $traceId, $spanId, $createdAt, $count);
        """);
    insert.Parameters.AddWithValue("$id", id);
    insert.Parameters.AddWithValue("$command", open.Command);
    insert.Parameters.AddWithValue("$action", action ?? open.Action);
    insert.Parameters.AddWithValue("$label", label);
    insert.Parameters.AddWithValue("$surface", open.Surface);
    insert.Parameters.AddWithValue("$origin", Origin);
    var group = open.Group ?? id;
    insert.Parameters.AddWithValue("$group", group);
    insert.Parameters.AddWithValue("$session", (object?)open.Session ?? DBNull.Value);
    insert.Parameters.AddWithValue("$reverts", (object?)open.RevertsChangeSetId ?? DBNull.Value);
    insert.Parameters.AddWithValue("$derivations", IntentJson.Text(new JsonArray(derivations.Select(derivation => (JsonNode?)derivation).ToArray())));
    insert.Parameters.AddWithValue("$traceId", (object?)open.TraceId ?? DBNull.Value);
    insert.Parameters.AddWithValue("$spanId", (object?)open.SpanId ?? DBNull.Value);
    insert.Parameters.AddWithValue("$createdAt", Now);
    insert.Parameters.AddWithValue("$count", count);
    insert.ExecuteNonQuery();
    changeSetIds.Add(id);
    groups[id] = group;
    foreach (var derivation in derivations)
    {
      if (!queuedDerivations.Contains(derivation, StringComparer.Ordinal))
      {
        queuedDerivations.Add(derivation);
      }
    }

    return id;
  }

  /// <summary>The current value of a key as canonical JSON text, or null.</summary>
  public string? Read(IntentKey key) => IntentStoreRegistry.For(key).Read(this, key);

  public JsonNode? ReadNode(IntentKey key) => IntentJson.Parse(Read(key));

  /// <summary>
  /// Sets a key to a value (null removes the user value) and records the change. Returns the
  /// change id, or null when the key already holds the value.
  /// </summary>
  /// <param name="minnexItemId">The minnex item whose history shows the change.</param>
  /// <param name="personId">The person whose history shows the change.</param>
  /// <param name="reason">The reason kind and evidence of a decision taken from a suggestion.</param>
  /// <param name="actor">Who made this change, when it differs from the change set's origin (intent the engine carries).</param>
  public string? Set(IntentKey key, JsonNode? after, string? minnexItemId = null, string? personId = null, JsonNode? reason = null, string? actor = null) =>
      SetCanonical(key, Canonical(key, after), minnexItemId, personId, reason is null ? null : IntentJson.Text(reason), actor);

  /// <summary>
  /// <see cref="Set"/> with a value already in canonical form (<see cref="Canonical"/>), so a
  /// command that gives many keys one value converts it once.
  /// </summary>
  public string? SetCanonical(IntentKey key, string? afterText, string? minnexItemId = null, string? personId = null, string? reasonText = null, string? actor = null)
  {
    RequireOpen();
    var store = IntentStoreRegistry.For(key);
    var beforeText = store.Read(this, key);
    if (beforeText == afterText)
    {
      return null;
    }

    var displaced = Setter(key);
    var changeId = newId("intent_change");
    InsertChange(changeId, actor ?? Origin, key, beforeText, afterText, reasonText, minnexItemId, personId, displaced, reverts: null);
    store.Write(this, key, afterText, changeId, exists: beforeText is not null);
    if (key.TargetKind == IntentTargetKind.MinnexItem && key.FieldName is "scan" or "scan_rejection")
    {
      scanItems.Add(key.TargetId);
    }

    Touch(minnexItemId, personId);
    return changeId;
  }

  /// <summary>The canonical text of a value for a key.</summary>
  public static string? Canonical(IntentKey key, JsonNode? value) => IntentStoreRegistry.For(key).Canonical(value);

  /// <summary>Reverts one change: restores the value from before it, when the key still holds its result.</summary>
  public IntentRevertOutcome Revert(IntentChangeRow change, string? actor = null)
  {
    RequireOpen();
    var expected = ResultOf(change);
    var current = Setter(change.Key);
    if (current != expected)
    {
      return current == change.DisplacedChangeId ? IntentRevertOutcome.AlreadyReverted : IntentRevertOutcome.ChangedSince;
    }

    // A folder put back under its old parent must still fit there: a later change may have made that a cycle or too deep.
    if (change.Key is { TargetKind: IntentTargetKind.AlbumFolder, Field: "parent" } && !IntentAlbumCommands.CanRestoreParent(this, change.Key.TargetId, change.Before))
    {
      return IntentRevertOutcome.ChangedSince;
    }

    var store = IntentStoreRegistry.For(change.Key);
    var beforeText = store.Read(this, change.Key);
    var revertId = newId("intent_change");
    InsertChange(revertId, actor ?? Origin, change.Key, beforeText, change.Before, reason: null, change.MinnexItemId, change.PersonId, displaced: current, reverts: change.Id);
    store.Write(this, change.Key, change.Before, change.DisplacedChangeId, exists: beforeText is not null);
    if (change.Key.TargetKind == IntentTargetKind.MinnexItem && change.Key.FieldName is "scan" or "scan_rejection")
    {
      scanItems.Add(change.Key.TargetId);
    }

    var mark = Command("UPDATE intent_changes SET reverted_by_change_id = $revertId WHERE id = $id;");
    mark.Parameters.AddWithValue("$revertId", revertId);
    mark.Parameters.AddWithValue("$id", change.Id);
    mark.ExecuteNonQuery();
    Touch(change.MinnexItemId, change.PersonId);
    return IntentRevertOutcome.Reverted;
  }

  /// <summary>The change whose value a key holds now, or null when no change set it.</summary>
  public string? Setter(IntentKey key) => SetterOf(this, key);

  /// <summary>The change whose value a key holds now, or null when no change set it.</summary>
  public static string? SetterOf(IntentSqlContext ctx, IntentKey key)
  {
    var command = ctx.Command("""
        SELECT id, reverts_change_id FROM intent_changes
        WHERE target_kind = $kind AND target_id = $id AND field = $field AND target_id2 IS $id2
        ORDER BY rowid DESC LIMIT 1;
        """);
    BindKey(command, key);
    string newest;
    string? reverts;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        return null;
      }

      newest = reader.GetString(0);
      reverts = reader.IsDBNull(1) ? null : reader.GetString(1);
    }

    if (reverts is null)
    {
      return newest;
    }

    var displaced = ctx.Command("SELECT displaced_change_id FROM intent_changes WHERE id = $id;");
    displaced.Parameters.AddWithValue("$id", reverts);
    return displaced.ExecuteScalar() as string;
  }

  /// <summary>The log position of the change that set a key's value (later changes have higher positions), or 0 when none did.</summary>
  public long SetterRowId(IntentKey key)
  {
    if (Setter(key) is not { } setter)
    {
      return 0;
    }

    var command = Command("SELECT rowid FROM intent_changes WHERE id = $id;");
    command.Parameters.AddWithValue("$id", setter);
    return command.ExecuteScalar() is long rowid ? rowid : 0;
  }

  /// <summary>The newest change of a key, or null.</summary>
  public IntentChangeRow? Newest(IntentKey key)
  {
    var command = Command($"""
        SELECT {ChangeColumns} FROM intent_changes
        WHERE target_kind = $kind AND target_id = $id AND field = $field AND target_id2 IS $id2
        ORDER BY rowid DESC LIMIT 1;
        """);
    BindKey(command, key);
    using var reader = command.ExecuteReader();
    return reader.Read() ? ReadChange(reader) : null;
  }

  public IntentChangeRow? Change(string changeId)
  {
    var command = Command($"SELECT {ChangeColumns} FROM intent_changes WHERE id = $id;");
    command.Parameters.AddWithValue("$id", changeId);
    using var reader = command.ExecuteReader();
    return reader.Read() ? ReadChange(reader) : null;
  }

  /// <summary>The changes of a change set in the order they were made.</summary>
  public IReadOnlyList<IntentChangeRow> ChangesOf(string changeSetId)
  {
    var command = Command($"SELECT {ChangeColumns} FROM intent_changes WHERE change_set_id = $id ORDER BY seq;");
    command.Parameters.AddWithValue("$id", changeSetId);
    using var reader = command.ExecuteReader();
    var changes = new List<IntentChangeRow>();
    while (reader.Read())
    {
      changes.Add(ReadChange(reader));
    }

    return changes;
  }

  /// <summary>The change whose value a key holds after this change: the change itself, or for a revert the change the reverted one displaced.</summary>
  public string? ResultOf(IntentChangeRow change)
  {
    if (change.RevertsChangeId is null)
    {
      return change.Id;
    }

    var command = Command("SELECT displaced_change_id FROM intent_changes WHERE id = $id;");
    command.Parameters.AddWithValue("$id", change.RevertsChangeId);
    return command.ExecuteScalar() is string displaced ? displaced : null;
  }

  /// <summary>Queues the derivations of a kind of write (engine contract 4.4).</summary>
  public void Queue(string writeKind)
  {
    if (!writeKinds.Contains(writeKind, StringComparer.Ordinal))
    {
      writeKinds.Add(writeKind);
    }
  }

  /// <summary>Returns an id the command created, for example the id of a new person.</summary>
  public void AddCreated(string name, JsonNode? value) => created[name] = value;

  /// <summary>
  /// Records a reason with the changes the open change set made after its first <paramref name="after"/> changes that
  /// have none, for an identity event that changed several keys: the undo reads from it what to move back.
  /// </summary>
  public void Explain(int after, JsonNode reason)
  {
    RequireOpen();
    ArgumentNullException.ThrowIfNull(reason);
    var update = Command("UPDATE intent_changes SET reason = $reason WHERE change_set_id = $changeSetId AND seq > $after AND reason IS NULL;");
    update.Parameters.AddWithValue("$reason", IntentJson.Text(reason));
    update.Parameters.AddWithValue("$changeSetId", changeSetId);
    update.Parameters.AddWithValue("$after", after);
    update.ExecuteNonQuery();
  }

  /// <summary>Records that the command touched a minnex item or a person, without a change of its own.</summary>
  public void Touch(string? minnexItemId, string? personId)
  {
    if (minnexItemId is not null && minnexItemSet.Add(minnexItemId))
    {
      minnexItems.Add(minnexItemId);
    }

    if (personId is not null && personSet.Add(personId))
    {
      persons.Add(personId);
    }
  }

  public static IntentChangeRow ReadChange(SqliteDataReader reader) => new(
      reader.GetInt64(0),
      reader.GetString(1),
      reader.GetString(2),
      reader.GetInt32(3),
      reader.GetString(4),
      new IntentKey(reader.GetString(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8)),
      reader.IsDBNull(9) ? null : reader.GetString(9),
      reader.IsDBNull(10) ? null : reader.GetString(10),
      reader.IsDBNull(11) ? null : reader.GetString(11),
      reader.IsDBNull(12) ? null : reader.GetString(12),
      reader.IsDBNull(13) ? null : reader.GetString(13),
      reader.IsDBNull(14) ? null : reader.GetString(14),
      reader.IsDBNull(15) ? null : reader.GetString(15),
      reader.IsDBNull(16) ? null : reader.GetString(16));

  public static string SelectChanges => ChangeColumns;

  /// <summary>The columns <see cref="ReadChange"/> reads, qualified with a table alias.</summary>
  public static string ChangeColumnsOf(string alias) =>
      string.Join(", ", ChangeColumns.Split(", ").Select(column => $"{alias}.{column}"));

  private void InsertChange(string id, string actor, IntentKey key, string? before, string? after, string? reason, string? minnexItemId, string? personId, string? displaced, string? reverts)
  {
    seq++;
    var insert = Command("""
        INSERT INTO intent_changes (id, change_set_id, seq, actor, target_kind, target_id, target_id2, field, before, after, reason, minnex_item_id, person_id, displaced_change_id, reverts_change_id)
        VALUES ($id, $changeSetId, $seq, $actor, $kind, $targetId, $targetId2, $field, $before, $after, $reason, $minnexItemId, $personId, $displaced, $reverts);
        """);
    insert.Parameters.AddWithValue("$id", id);
    insert.Parameters.AddWithValue("$changeSetId", changeSetId);
    insert.Parameters.AddWithValue("$seq", seq);
    insert.Parameters.AddWithValue("$actor", actor);
    insert.Parameters.AddWithValue("$kind", key.TargetKind);
    insert.Parameters.AddWithValue("$targetId", key.TargetId);
    insert.Parameters.AddWithValue("$targetId2", (object?)key.TargetId2 ?? DBNull.Value);
    insert.Parameters.AddWithValue("$field", key.Field);
    insert.Parameters.AddWithValue("$before", (object?)before ?? DBNull.Value);
    insert.Parameters.AddWithValue("$after", (object?)after ?? DBNull.Value);
    insert.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
    insert.Parameters.AddWithValue("$minnexItemId", (object?)minnexItemId ?? DBNull.Value);
    insert.Parameters.AddWithValue("$personId", (object?)personId ?? DBNull.Value);
    insert.Parameters.AddWithValue("$displaced", (object?)displaced ?? DBNull.Value);
    insert.Parameters.AddWithValue("$reverts", (object?)reverts ?? DBNull.Value);
    insert.ExecuteNonQuery();
    logIds.Add(id);
  }

  private static void BindKey(SqliteCommand command, IntentKey key)
  {
    command.Parameters.AddWithValue("$kind", key.TargetKind);
    command.Parameters.AddWithValue("$id", key.TargetId);
    command.Parameters.AddWithValue("$field", key.Field);
    command.Parameters.AddWithValue("$id2", (object?)key.TargetId2 ?? DBNull.Value);
  }

  private void RequireOpen()
  {
    if (draft is null)
    {
      throw new InvalidOperationException("Intent changes need an open change set.");
    }
  }
}
