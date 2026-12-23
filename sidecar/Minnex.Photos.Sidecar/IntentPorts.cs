using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A minnex item as a command sees it: its current id and the file copy that shows it.</summary>
internal sealed record IntentMinnexItem(string Id, string CanonicalFileCopyId);

/// <summary>A file copy, the minnex item it belongs to now, and its file name for history lines.</summary>
internal sealed record IntentFileCopy(string Id, string MinnexItemId, string FileName);

/// <summary>
/// The minnex items and file copies intent is about. The library identity service implements it:
/// it resolves aliases, lists file copies and keeps <c>minnex_items.has_user_intent</c>. Every
/// call runs inside the command's write transaction (<see cref="IntentSqlContext.Command"/>).
/// </summary>
internal interface IIntentTargets
{
  /// <summary>The minnex item an id names now (the item itself, or the one an alias resolves to), or null when unknown.</summary>
  IntentMinnexItem? FindMinnexItem(IntentSqlContext ctx, string id);

  /// <summary>The file copy with this id, or null when unknown.</summary>
  IntentFileCopy? FindFileCopy(IntentSqlContext ctx, string id);

  /// <summary>The file copies of a minnex item, in a stable order.</summary>
  IReadOnlyList<IntentFileCopy> FileCopiesOf(IntentSqlContext ctx, string minnexItemId);

  /// <summary>Sets <c>has_user_intent</c> on minnex items whose intent or whose file copies' intent changed.</summary>
  void MarkHasUserIntent(IntentSqlContext ctx, IReadOnlyCollection<string> minnexItemIds);
}

/// <summary>
/// Moves file copies between minnex items for "Not the same photo" and "It is this photo". The
/// library identity service implements it inside the command's write transaction; the intent
/// service records the pair decisions and carries the intent.
/// </summary>
internal interface IIntentIdentityOperations
{
  /// <summary>Moves the file copy out of its minnex item into a new minnex item and returns the new item's id.</summary>
  string SplitFileCopy(IntentSqlContext ctx, string minnexItemId, string fileCopyId);

  /// <summary>
  /// Moves the file copy into the minnex item. When the minnex item it leaves holds no other file
  /// copy, that item is retired as an alias of <paramref name="minnexItemId"/> and its id is
  /// returned; the intent service then carries its intent by the merge rules.
  /// </summary>
  string? JoinFileCopy(IntentSqlContext ctx, string minnexItemId, string fileCopyId);

  /// <summary>
  /// Merges two minnex items into the oldest without running intent carriers. Returns the surviving
  /// minnex item id, or null when the two are the same item or one is deleted.
  /// </summary>
  string? MergeMinnexItems(IntentSqlContext ctx, string minnexItemId, string otherMinnexItemId);

  /// <summary>Captures a minnex item's identity record before a merge retires it, so undo can restore it.</summary>
  RetiredMinnexItem SnapshotMinnexItem(IntentSqlContext ctx, string minnexItemId);

  /// <summary>Restores a previously retired minnex item with its remaining file copies, aliases and events.</summary>
  void RestoreMinnexItem(IntentSqlContext ctx, string survivorId, RetiredMinnexItem item);
}

/// <summary>An identity event of a minnex item (merged, split, moved, changed, replaced, damaged, found again, missing, displaced value).</summary>
/// <param name="At">UTC ISO time.</param>
/// <param name="Text">The history line, for example "IMG_0412.JPG moved to 2014/Summer".</param>
internal sealed record IntentIdentityEvent(string Id, string Kind, string? FileCopyId, string At, string Text);

/// <summary>The identity events of a minnex item for its history. The library identity service implements it.</summary>
internal interface IMinnexItemEvents
{
  int Count(IntentSqlContext ctx, string minnexItemId);

  /// <summary>The newest events first, at most <paramref name="limit"/>.</summary>
  IReadOnlyList<IntentIdentityEvent> Newest(IntentSqlContext ctx, string minnexItemId, int limit);
}

/// <summary>The inferred place that "Not here" rejects.</summary>
/// <param name="Source">route, copy, visit or nearby.</param>
internal sealed record IntentInferredPlace(string Source, double Latitude, double Longitude);

/// <summary>The time a minnex item took from a look-alike copy, which "Not this time" rejects.</summary>
/// <param name="Value">The local time it took, <c>YYYY-MM-DDTHH:MM:SS</c>.</param>
internal sealed record IntentCopyTime(string SourceMinnexItemId, string Value);

/// <summary>An AI keyword or tag of a minnex item, as shown, with its concept id when it is a curated keyword.</summary>
internal sealed record IntentAiLabel(string Label, string? ConceptId);

/// <summary>The effective capture time of a minnex item, for moving it by some minutes.</summary>
/// <param name="LocalDateTime"><c>YYYY-MM-DDTHH:MM:SS</c>, local wall-clock time.</param>
/// <param name="HasTimeOfDay">False for a date only, a stand-in time or a rough date: such items are not moved.</param>
internal sealed record IntentCaptureTime(string LocalDateTime, bool HasTimeOfDay);

/// <summary>
/// Derived values that commands check and record: what a rejection rejects, what an override
/// replaces, the labels and stacks of an item, face owners. The stage that computes each value
/// implements its member; a library without that stage has no such values.
/// </summary>
internal interface IIntentEvidence
{
  /// <summary>The inferred place of a minnex item without a position (place inference).</summary>
  IntentInferredPlace? InferredPlace(IntentSqlContext ctx, string minnexItemId);

  /// <summary>The camera time a minnex item takes from a look-alike (the look-alike time rule).</summary>
  IntentCopyTime? CopyTime(IntentSqlContext ctx, string minnexItemId);

  /// <summary>The effective capture time of a minnex item.</summary>
  IntentCaptureTime? CaptureTime(IntentSqlContext ctx, string minnexItemId);

  /// <summary>The classifier's state for a minnex item (not, blurred or review), or null when it is not assessed.</summary>
  string? ClassifierState(IntentSqlContext ctx, string minnexItemId);

  /// <summary>The AI keyword or tag of a minnex item with this label, letter case ignored, or null.</summary>
  IntentAiLabel? AiLabel(IntentSqlContext ctx, string minnexItemId, string label);

  /// <summary>The stack a minnex item is in, or null.</summary>
  string? StackOf(IntentSqlContext ctx, string minnexItemId);

  /// <summary>The stack a minnex item is in at a level of the stack slider, or null.</summary>
  string? StackOf(IntentSqlContext ctx, string minnexItemId, StackLevel level);

  /// <summary>The minnex items of a stack of any level, by its text form; empty for an unknown stack.</summary>
  IReadOnlyList<string> StackMembers(IntentSqlContext ctx, string stackId);

  /// <summary>The person a face is named as now, or null.</summary>
  string? FaceOwner(IntentSqlContext ctx, string faceId);

  /// <summary>True when a person is in at least one minnex item.</summary>
  bool PersonHasPhotos(IntentSqlContext ctx, string personId);

  /// <summary>The name of an engine place for history lines, or null.</summary>
  string? PlaceName(IntentSqlContext ctx, string placeId);
}

/// <summary>What a kind of write makes the engine compute again, in order (engine contract 4.4).</summary>
internal interface IIntentDerivationPlan
{
  IReadOnlyList<string> For(string writeKind);
}

/// <summary>
/// A connection, the transaction it runs in (if any) and a statement cache. Commands and the
/// services they call run their statements through <see cref="Command"/>.
/// </summary>
internal class IntentSqlContext : IDisposable
{
  private readonly Dictionary<string, SqliteCommand> commands = new(StringComparer.Ordinal);

  public IntentSqlContext(SqliteConnection connection, SqliteTransaction? transaction = null)
  {
    Connection = connection;
    Transaction = transaction;
  }

  public SqliteConnection Connection { get; }

  public SqliteTransaction? Transaction { get; }

  /// <summary>A prepared command for this SQL text, with no parameters bound yet.</summary>
  public SqliteCommand Command(string sql)
  {
    if (!commands.TryGetValue(sql, out var command))
    {
      command = Connection.CreateCommand();
      command.Transaction = Transaction;
      command.CommandText = sql;
      commands[sql] = command;
    }

    command.Parameters.Clear();
    return command;
  }

  public void Dispose()
  {
    foreach (var command in commands.Values)
    {
      command.Dispose();
    }

    commands.Clear();
  }
}

/// <summary>The services a command may use besides the database. Only the targets are required.</summary>
internal sealed record IntentServices(
    IIntentTargets Targets,
    IIntentIdentityOperations? Identity = null,
    IMinnexItemEvents? Events = null,
    IIntentEvidence? Evidence = null,
    IIntentDerivationPlan? Derivations = null,
    string? HostId = null,
    IDerivativeRenderer? Renderer = null,
    Studio.IStudioResults? Studio = null)
{
  public IIntentDerivationPlan DerivationPlan => Derivations ?? IntentDerivationPlan.Default;
}
