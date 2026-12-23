using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// User intent over the library identity records: the intent service with the identity tables
/// as its targets, file copies moved by the minnex item service, and the identity events in a
/// minnex item's history; and the minnex item service that carries intent through the merges and
/// splits it makes.
/// </summary>
internal static class LibraryIdentityIntent
{
  /// <param name="evidence">The derived values the commands check and record, from the stages that compute them.</param>
  public static (IntentService Intent, MinnexItemService MinnexItems) Create(string databasePath, string? hostId, Func<DateTimeOffset>? utcNow = null, IIntentEvidence? evidence = null, IDerivativeRenderer? renderer = null, Studio.IStudioResults? studio = null)
  {
    var intent = new IntentService(
        databasePath,
        new IntentServices(
            new LibraryIdentityIntentTargets(),
            new LibraryIdentityIntentOperations(new MinnexItemService(databasePath, utcNow), utcNow),
            new LibraryIdentityItemEvents(),
            evidence ?? new PlaceIntentEvidence(),
            HostId: hostId,
            Renderer: renderer,
            Studio: studio),
        utcNow);
    var minnexItems = new MinnexItemService(databasePath, utcNow, new IMinnexItemIntentCarrier[] { new FolderRulesCarrier(), new IntentMinnexItemCarrier(intent) });
    return (intent, minnexItems);
  }
}

/// <summary>
/// "Not the same photo" and "It is this photo" through the minnex item service, inside the intent
/// command's write transaction. The intent service records the pair decisions and carries the
/// intent itself, so the moves record neither.
/// </summary>
internal sealed class LibraryIdentityIntentOperations : IIntentIdentityOperations
{
  private readonly MinnexItemService minnexItems;
  private readonly Func<DateTimeOffset> utcNow;

  public LibraryIdentityIntentOperations(MinnexItemService minnexItems, Func<DateTimeOffset>? utcNow = null)
  {
    this.minnexItems = minnexItems;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public string SplitFileCopy(IntentSqlContext ctx, string minnexItemId, string fileCopyId)
  {
    using var command = CommandOf(ctx);
    return minnexItems.MoveToNewMinnexItem(command, minnexItemId, fileCopyId, Now(ctx));
  }

  public string? JoinFileCopy(IntentSqlContext ctx, string minnexItemId, string fileCopyId)
  {
    using var command = CommandOf(ctx);
    return minnexItems.JoinFileCopy(command, minnexItemId, fileCopyId, Now(ctx));
  }

  public string? MergeMinnexItems(IntentSqlContext ctx, string minnexItemId, string otherMinnexItemId)
  {
    using var command = CommandOf(ctx);
    return minnexItems.MergeWithoutCarry(command, minnexItemId, otherMinnexItemId, "user_add_copy", Now(ctx));
  }

  public RetiredMinnexItem SnapshotMinnexItem(IntentSqlContext ctx, string minnexItemId)
  {
    using var command = CommandOf(ctx);
    return MinnexItemService.Snapshot(command, minnexItemId);
  }

  public void RestoreMinnexItem(IntentSqlContext ctx, string survivorId, RetiredMinnexItem item)
  {
    using var command = CommandOf(ctx);
    minnexItems.Restore(command, survivorId, item, Now(ctx));
  }

  private static SqliteCommand CommandOf(IntentSqlContext ctx)
  {
    var command = ctx.Connection.CreateCommand();
    command.Transaction = ctx.Transaction;
    return command;
  }

  /// <summary>The time of the intent command, so the identity events and the intent changes of one command share it.</summary>
  private string Now(IntentSqlContext ctx) => ctx is IntentWriteContext write ? write.Now : IntentText.FormatUtc(utcNow());
}

/// <summary>Carries user intent through the merges and splits the minnex item service makes, in its transaction.</summary>
internal sealed class IntentMinnexItemCarrier : IMinnexItemIntentCarrier
{
  private readonly IntentService intent;

  public IntentMinnexItemCarrier(IntentService intent) => this.intent = intent;

  /// <summary>Carries the retired minnex item's intent and records each value of the surviving item it displaced.</summary>
  public void Merge(SqliteCommand command, string survivingMinnexItemId, string retiredMinnexItemId, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    var (connection, transaction) = TransactionOf(command);
    foreach (var (key, value) in intent.CarryMerge(connection, transaction, survivingMinnexItemId, retiredMinnexItemId))
    {
      MinnexItems.AddEvent(
          command,
          survivingMinnexItemId,
          null,
          MinnexItemEventKinds.DisplacedValue,
          new { field = key.Field, value = JsonNode.Parse(value), fromMinnexItemId = retiredMinnexItemId },
          now);
    }
  }

  public void Split(SqliteCommand command, string originalMinnexItemId, string newMinnexItemId, string movedFileCopyId, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    var (connection, transaction) = TransactionOf(command);
    intent.CarrySplit(connection, transaction, originalMinnexItemId, newMinnexItemId, movedFileCopyId);
  }

  private static (SqliteConnection Connection, SqliteTransaction Transaction) TransactionOf(SqliteCommand command) =>
      (command.Connection ?? throw new InvalidOperationException("The command has no connection."),
       command.Transaction ?? throw new InvalidOperationException("Intent is carried only inside the transaction that merges or splits."));
}

/// <summary>
/// The identity events of a minnex item (<c>minnex_item_events</c>) as history lines, for example
/// "IMG_0412.JPG moved to 2014/Summer". A file is named by its file copy's current file name.
/// </summary>
internal sealed class LibraryIdentityItemEvents : IMinnexItemEvents
{
  public int Count(IntentSqlContext ctx, string minnexItemId)
  {
    var command = ctx.Command("SELECT COUNT(*) FROM minnex_item_events WHERE minnex_item_id = $id;");
    command.Parameters.AddWithValue("$id", minnexItemId);
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  public IReadOnlyList<IntentIdentityEvent> Newest(IntentSqlContext ctx, string minnexItemId, int limit)
  {
    var command = ctx.Command("""
        SELECT e.id, e.kind, e.file_copy_id, e.detail, e.at, c.relative_path
        FROM minnex_item_events AS e
        LEFT JOIN file_copies AS c ON c.id = e.file_copy_id
        WHERE e.minnex_item_id = $id
        ORDER BY e.at DESC, e.id DESC
        LIMIT $limit;
        """);
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$limit", Math.Max(0, limit));
    var rows = new List<(long Id, string Kind, string? FileCopyId, JsonNode? Detail, string At, string? RelativePath)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add((
            reader.GetInt64(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : JsonNode.Parse(reader.GetString(3)),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5)));
      }
    }

    return rows.Select(row => new IntentIdentityEvent(
        row.Id.ToString(CultureInfo.InvariantCulture),
        row.Kind,
        row.FileCopyId,
        row.At,
        Line(ctx, row.Kind, row.Detail, FileName(row.RelativePath, row.Detail)))).ToArray();
  }

  private static string Line(IntentSqlContext ctx, string kind, JsonNode? detail, string file) => kind switch
  {
    MinnexItemEventKinds.Merged when detail?["fromMinnexItemId"] is not null || detail?["reason"]?.GetValue<string>() == "user_join" => $"{file} joined this photo",
    MinnexItemEventKinds.Merged => "Merged with another copy of this photo",
    MinnexItemEventKinds.Split when detail?["newMinnexItemId"] is not null => $"{file} is not this photo",
    MinnexItemEventKinds.Split when detail?["toMinnexItemId"] is not null => $"{file} joined another photo",
    MinnexItemEventKinds.Split when detail?["reason"]?.GetValue<string>() == "undo_add_copy" => "Joined copy separated again",
    MinnexItemEventKinds.Split => $"{file} split off from another photo",
    MinnexItemEventKinds.Moved => MovedLine(ctx, detail, file),
    MinnexItemEventKinds.Changed => $"{file} changed",
    MinnexItemEventKinds.Replaced => $"{file} holds a different photo now",
    MinnexItemEventKinds.Damaged => detail?["problem"]?.GetValue<string>() switch
    {
      "empty" => $"{file} is damaged: the file is empty",
      "partial" => $"{file} is damaged: the file is cut short",
      "trailing_zeros" => $"{file} is damaged: the file ends in zeros",
      "undecodable" => $"{file} is damaged: its picture cannot be read",
      _ => $"{file} is damaged",
    },
    MinnexItemEventKinds.FoundAgain => $"{file} found again",
    MinnexItemEventKinds.Missing => $"{file} is missing",
    MinnexItemEventKinds.DisplacedValue => $"{FieldLabel(detail?["field"]?.GetValue<string>())} replaced by the one of a merged copy",
    _ => kind,
  };

  /// <summary>"IMG_0412.JPG moved to 2014/Summer", "IMG_0412.JPG renamed to Beach.JPG" or both at once.</summary>
  private static string MovedLine(IntentSqlContext ctx, JsonNode? detail, string file)
  {
    var from = PathKeys.Split(detail?["from"]?["relativePath"]?.GetValue<string>() ?? string.Empty);
    var toPath = detail?["to"]?["relativePath"]?.GetValue<string>();
    if (toPath is null)
    {
      return $"{file} moved";
    }

    var to = PathKeys.Split(toPath);
    var fromName = from.Name.Length > 0 ? from.Name : file;
    var sameFolder = string.Equals(from.Folder, to.Folder, StringComparison.Ordinal)
        && string.Equals(detail?["from"]?["sourceFolderId"]?.GetValue<string>(), detail?["to"]?["sourceFolderId"]?.GetValue<string>(), StringComparison.Ordinal);
    if (sameFolder)
    {
      return $"{fromName} renamed to {to.Name}";
    }

    var folder = to.Folder.Length > 0 ? to.Folder : SourceFolderName(ctx, detail?["to"]?["sourceFolderId"]?.GetValue<string>()) ?? "its source folder";
    return string.Equals(fromName, to.Name, StringComparison.Ordinal)
        ? $"{to.Name} moved to {folder}"
        : $"{fromName} moved to {folder} as {to.Name}";
  }

  private static string? SourceFolderName(IntentSqlContext ctx, string? sourceFolderId)
  {
    if (sourceFolderId is null)
    {
      return null;
    }

    var command = ctx.Command("SELECT name FROM source_folders WHERE id = $id;");
    command.Parameters.AddWithValue("$id", sourceFolderId);
    return command.ExecuteScalar() as string;
  }

  private static string FileName(string? relativePath, JsonNode? detail)
  {
    var path = relativePath ?? detail?["relativePath"]?.GetValue<string>() ?? detail?["to"]?["relativePath"]?.GetValue<string>();
    return path is null ? "A file" : PathKeys.Split(path).Name;
  }

  private static string FieldLabel(string? field) => field switch
  {
    "capture_time" => "Date",
    "place" => "Place",
    "title" => "Title",
    "caption" => "Caption",
    "sensitivity" => "Sensitivity",
    "export" => "Excluded",
    "collage" => "Collage",
    "collage_rejection" => "Not a collage",
    "canonical_copy" => "Shown file",
    { } keyword when keyword.StartsWith("keyword:", StringComparison.Ordinal) => "Keyword",
    { } other => other,
    null => "A value",
  };
}
