using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// A library for intent tests: a real database with the engine schema and the intent service,
/// with the library identity, its events and the stages' evidence held in memory.
/// </summary>
internal sealed class IntentTestLibrary : IDisposable
{
  private readonly string root;
  private DateTimeOffset now = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);
  private int nextId;

  public IntentTestLibrary(string? hostId = "host_test")
  {
    root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex.photos", "intent-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    Path = System.IO.Path.Combine(root, "library.sqlite");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
    {
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL;";
      command.ExecuteNonQuery();
      using var transaction = connection.BeginTransaction();
      command.Transaction = transaction;
      command.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
      command.ExecuteNonQuery();
      TestLibrarySchema.Apply(command);
      transaction.Commit();
    }

    Services = new IntentServices(Targets, Identity, Events, Evidence, HostId: hostId);
    Identity.Targets = Targets;
    Service = CreateService(Services);
  }

  public string Path { get; }

  public TestIntentTargets Targets { get; } = new();

  public TestIdentityOperations Identity { get; } = new();

  public TestItemEvents Events { get; } = new();

  public TestEvidence Evidence { get; } = new();

  public IntentServices Services { get; }

  public IntentService Service { get; }

  /// <summary>The time the next command runs at; every command moves it on by one second.</summary>
  public DateTimeOffset Now => now;

  public IntentService CreateService(IntentServices services) => new(Path, services, () => now = now.AddSeconds(1), prefix => $"{prefix}_{Interlocked.Increment(ref nextId).ToString("D6", CultureInfo.InvariantCulture)}");

  /// <summary>A minnex item with file copies named by their file names; the first file copy shows it.</summary>
  public string AddItem(params string[] fileNames)
  {
    var itemId = $"minnex_item_{Interlocked.Increment(ref nextId).ToString("D6", CultureInfo.InvariantCulture)}";
    var names = fileNames.Length == 0 ? new[] { $"IMG_{nextId.ToString("D4", CultureInfo.InvariantCulture)}.JPG" } : fileNames;
    foreach (var name in names)
    {
      var copyId = $"file_copy_{Interlocked.Increment(ref nextId).ToString("D6", CultureInfo.InvariantCulture)}";
      Targets.Add(itemId, copyId, name);
    }

    return itemId;
  }

  public IntentCommandResult Run(string command, object? payload = null, string[]? targets = null, string surface = "photo_view", string? group = null, string? session = null, string? label = null, string origin = IntentActor.User) =>
      Service.Execute(Request(command, payload, targets, surface, group, session, label, origin));

  public static IntentCommandRequest Request(string command, object? payload = null, string[]? targets = null, string surface = "photo_view", string? group = null, string? session = null, string? label = null, string origin = IntentActor.User) =>
      new(command, targets ?? Array.Empty<string>(), payload is null ? default : JsonSerializer.SerializeToElement(payload), surface, group, session, label, Origin: origin);

  /// <summary>Runs a command that must fail validation on <paramref name="field"/>, and checks that it changed nothing.</summary>
  public IntentValidationException Fails(string command, object? payload, string[]? targets, string field, string surface = "photo_view")
  {
    var changesBefore = Scalar<long>("SELECT COUNT(*) FROM intent_changes;");
    try
    {
      Run(command, payload, targets, surface);
    }
    catch (IntentValidationException exception)
    {
      IntentTestSupport.Require(exception.Field == field, $"{command} should fail on {field} but failed on {exception.Field}: {exception.Message}");
      IntentTestSupport.Require(Scalar<long>("SELECT COUNT(*) FROM intent_changes;") == changesBefore, $"A failed {command} must change nothing.");
      return exception;
    }

    throw new InvalidOperationException($"{command} should fail validation on {field}.");
  }

  public T Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var result = command.ExecuteScalar();
    if (result is null or DBNull)
    {
      return default!;
    }

    return (T)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
  }

  /// <summary>Every row of a query as text, columns joined by '|', for comparing table contents.</summary>
  public IReadOnlyList<string> Rows(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var rows = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? "null" : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture))));
    }

    return rows;
  }

  public SqliteConnection Open()
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
    connection.Open();
    return connection;
  }

  public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(root);
}

internal static class IntentTestSupport
{
  public static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}

/// <summary>The library identity in memory: minnex items, their file copies, aliases and has_user_intent.</summary>
internal sealed class TestIntentTargets : IIntentTargets
{
  public Dictionary<string, List<string>> ItemCopies { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, string> CopyItem { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, string> CopyNames { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, string> Aliases { get; } = new(StringComparer.Ordinal);

  public HashSet<string> HasUserIntent { get; } = new(StringComparer.Ordinal);

  public void Add(string itemId, string copyId, string fileName)
  {
    if (!ItemCopies.TryGetValue(itemId, out var copies))
    {
      ItemCopies[itemId] = copies = new List<string>();
    }

    copies.Add(copyId);
    CopyItem[copyId] = itemId;
    CopyNames[copyId] = fileName;
  }

  public string CopyOf(string itemId, int index = 0) => ItemCopies[itemId][index];

  public IntentMinnexItem? FindMinnexItem(IntentSqlContext ctx, string id)
  {
    var current = Aliases.GetValueOrDefault(id) ?? id;
    return ItemCopies.TryGetValue(current, out var copies) && copies.Count > 0 ? new IntentMinnexItem(current, copies[0]) : null;
  }

  public IntentFileCopy? FindFileCopy(IntentSqlContext ctx, string id) =>
      CopyItem.TryGetValue(id, out var itemId) ? new IntentFileCopy(id, itemId, CopyNames[id]) : null;

  public IReadOnlyList<IntentFileCopy> FileCopiesOf(IntentSqlContext ctx, string minnexItemId) =>
      ItemCopies.TryGetValue(minnexItemId, out var copies) ? copies.Select(copy => new IntentFileCopy(copy, minnexItemId, CopyNames[copy])).ToArray() : Array.Empty<IntentFileCopy>();

  public void MarkHasUserIntent(IntentSqlContext ctx, IReadOnlyCollection<string> minnexItemIds) => HasUserIntent.UnionWith(minnexItemIds);
}

/// <summary>Moves file copies between minnex items in memory, the way the library identity service does.</summary>
internal sealed class TestIdentityOperations : IIntentIdentityOperations
{
  private int splits;

  public TestIntentTargets Targets { get; set; } = null!;

  public string SplitFileCopy(IntentSqlContext ctx, string minnexItemId, string fileCopyId)
  {
    var newItemId = $"minnex_item_split_{++splits}";
    Targets.ItemCopies[minnexItemId].Remove(fileCopyId);
    Targets.ItemCopies[newItemId] = new List<string> { fileCopyId };
    Targets.CopyItem[fileCopyId] = newItemId;
    return newItemId;
  }

  public string? JoinFileCopy(IntentSqlContext ctx, string minnexItemId, string fileCopyId)
  {
    var from = Targets.CopyItem[fileCopyId];
    Targets.ItemCopies[from].Remove(fileCopyId);
    Targets.ItemCopies[minnexItemId].Add(fileCopyId);
    Targets.CopyItem[fileCopyId] = minnexItemId;
    if (Targets.ItemCopies[from].Count > 0)
    {
      return null;
    }

    Targets.ItemCopies.Remove(from);
    Targets.Aliases[from] = minnexItemId;
    return from;
  }

  public string? MergeMinnexItems(IntentSqlContext ctx, string minnexItemId, string otherMinnexItemId)
  {
    var left = Targets.FindMinnexItem(ctx, minnexItemId)?.Id;
    var right = Targets.FindMinnexItem(ctx, otherMinnexItemId)?.Id;
    if (left is null || right is null || left == right)
    {
      return null;
    }

    var (survivor, retired) = string.CompareOrdinal(left, right) <= 0 ? (left, right) : (right, left);
    foreach (var copy in Targets.ItemCopies[retired].ToArray())
    {
      Targets.ItemCopies[survivor].Add(copy);
      Targets.CopyItem[copy] = survivor;
    }

    Targets.ItemCopies.Remove(retired);
    Targets.Aliases[retired] = survivor;
    foreach (var key in Targets.Aliases.Where(entry => entry.Value == retired).Select(entry => entry.Key).ToArray())
    {
      Targets.Aliases[key] = survivor;
    }

    return survivor;
  }

  public RetiredMinnexItem SnapshotMinnexItem(IntentSqlContext ctx, string minnexItemId)
  {
    var id = Targets.FindMinnexItem(ctx, minnexItemId)?.Id ?? minnexItemId;
    var copies = Targets.ItemCopies[id].ToArray();
    var aliases = Targets.Aliases.Where(entry => entry.Value == id).Select(entry => entry.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
    return new RetiredMinnexItem(id, 0, "2026-01-01T00:00:00.000Z", Targets.CopyNames[copies[0]], copies[0], Targets.HasUserIntent.Contains(id), copies, aliases, Array.Empty<long>());
  }

  public void RestoreMinnexItem(IntentSqlContext ctx, string survivorId, RetiredMinnexItem item)
  {
    var returning = item.FileCopyIds.Where(copy => Targets.CopyItem.GetValueOrDefault(copy) == survivorId).ToList();
    if (returning.Count == 0)
    {
      return;
    }

    Targets.ItemCopies[item.Id] = returning;
    foreach (var copy in returning)
    {
      Targets.ItemCopies[survivorId].Remove(copy);
      Targets.CopyItem[copy] = item.Id;
    }

    Targets.Aliases.Remove(item.Id);
    foreach (var alias in item.AliasIds)
    {
      if (Targets.Aliases.GetValueOrDefault(alias) == survivorId)
      {
        Targets.Aliases[alias] = item.Id;
      }
    }
  }
}

/// <summary>Identity events of minnex items in memory.</summary>
internal sealed class TestItemEvents : IMinnexItemEvents
{
  public List<(string MinnexItemId, IntentIdentityEvent Event)> All { get; } = new();

  public int Count(IntentSqlContext ctx, string minnexItemId) => All.Count(item => item.MinnexItemId == minnexItemId);

  public IReadOnlyList<IntentIdentityEvent> Newest(IntentSqlContext ctx, string minnexItemId, int limit) =>
      All.Where(item => item.MinnexItemId == minnexItemId).Select(item => item.Event).OrderByDescending(item => item.At, StringComparer.Ordinal).Take(limit).ToArray();
}

/// <summary>The stages' derived values in memory: inferred places, look-alike times, classifier states, AI labels, stacks, faces.</summary>
internal sealed class TestEvidence : IIntentEvidence
{
  public Dictionary<string, IntentInferredPlace> InferredPlaces { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, IntentCopyTime> CopyTimes { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, IntentCaptureTime> CaptureTimes { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, string> ClassifierStates { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, List<IntentAiLabel>> AiLabels { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, List<string>> Stacks { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, string> FaceOwners { get; } = new(StringComparer.Ordinal);

  public HashSet<string> PeopleInPhotos { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, string> PlaceNames { get; } = new(StringComparer.Ordinal);

  public IntentInferredPlace? InferredPlace(IntentSqlContext ctx, string minnexItemId) => InferredPlaces.GetValueOrDefault(minnexItemId);

  public IntentCopyTime? CopyTime(IntentSqlContext ctx, string minnexItemId) => CopyTimes.GetValueOrDefault(minnexItemId);

  public IntentCaptureTime? CaptureTime(IntentSqlContext ctx, string minnexItemId) => CaptureTimes.GetValueOrDefault(minnexItemId);

  public string? ClassifierState(IntentSqlContext ctx, string minnexItemId) => ClassifierStates.GetValueOrDefault(minnexItemId);

  public IntentAiLabel? AiLabel(IntentSqlContext ctx, string minnexItemId, string label) =>
      AiLabels.GetValueOrDefault(minnexItemId)?.FirstOrDefault(item => string.Equals(item.Label, label, StringComparison.OrdinalIgnoreCase));

  public string? StackOf(IntentSqlContext ctx, string minnexItemId) => Stacks.FirstOrDefault(stack => stack.Value.Contains(minnexItemId)).Key;

  public string? StackOf(IntentSqlContext ctx, string minnexItemId, StackLevel level) => level == StackLevel.Bursts ? StackOf(ctx, minnexItemId) : null;

  public IReadOnlyList<string> StackMembers(IntentSqlContext ctx, string stackId) => Stacks.GetValueOrDefault(stackId) ?? new List<string>();

  public string? FaceOwner(IntentSqlContext ctx, string faceId) => FaceOwners.GetValueOrDefault(faceId);

  public bool PersonHasPhotos(IntentSqlContext ctx, string personId) => PeopleInPhotos.Contains(personId);

  public string? PlaceName(IntentSqlContext ctx, string placeId) => PlaceNames.GetValueOrDefault(placeId);
}
