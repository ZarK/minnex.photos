using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Join Exact Copies: right after its fingerprint, a file the scan found new whose bytes a photo already has joins that
/// photo as one of its file copies, with its own path and evidence; every other file is a photo of its own. The photo
/// is the oldest other photo with a file of these bytes, an active one before a deleted one, which stays deleted; the
/// lane keeps the photo it found for the bytes, so the many files of one picture never each read all the others. The
/// decision and the join are made in the engine writer, one item after the other, so the bytes end as one photo
/// whatever lanes their files ran on, in this import or an earlier one: a file decides it is a photo only while no other
/// minnex item has its bytes, and copies that joined a file's minnex item before its own decision go with it when another
/// photo of the bytes was decided meanwhile. A file whose read stopped part-way, a file the scan did not find new, a
/// minnex item the user changed or whose pixels a step read, and a file the user said is not that photo stay photos of
/// their own; the copy sweep still sees them. The join never changes the file a photo shows: the bytes are the same.
/// </summary>
internal sealed class JoinExactCopiesStageExecutor : IBatchStageExecutor
{
  /// <summary>The counter of the files that joined a photo.</summary>
  public const string JoinedCounter = "joined";

  /// <summary>The reason a joined file's merge event names.</summary>
  public const string Reason = "same_bytes";

  private const string ItemSavepoint = "join_item";

  /// <summary>Every decision is a few indexed reads in the writer: one lane takes many items at once.</summary>
  private static readonly StageLaneProfile Profile = new(256, 1);

  private readonly string databasePath;
  private readonly ImportDiscoveryRepository discovery;
  private readonly ILibraryChangeSink? changes;
  private readonly Func<DateTimeOffset> clock;

  public JoinExactCopiesStageExecutor(string databasePath, ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.changes = changes;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discovery = new ImportDiscoveryRepository(databasePath);
  }

  public StageId StageId => CopyStageContracts.JoinExactCopiesStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new JoinLane(this, context, CopyStageSupport.ChangeCauseOf(databasePath, context.JobId));
  }

  /// <summary>What one file is: a photo of its own, or a copy of the photo it joined.</summary>
  private sealed record Decision(string Value, string MinnexItemId, bool Joined = false);

  private sealed class JoinLane : IStageLane
  {
    private readonly JoinExactCopiesStageExecutor executor;
    private readonly StageLaneContext context;
    private readonly LibraryChangeCause cause;
    private readonly PhotosOfBytes photos = new();

    public JoinLane(JoinExactCopiesStageExecutor executor, StageLaneContext context, LibraryChangeCause cause)
    {
      this.executor = executor;
      this.context = context;
      this.cause = cause;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();
      IReadOnlyDictionary<string, DiscoveredFileRow> files;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        files = executor.discovery.LoadDiscoveredFiles(connection, context.JobId, items);
      }

      return command =>
      {
        var now = MinnexItems.FormatTimestamp(executor.clock());
        var results = new List<StageItemResult>(items.Count);
        var changed = new List<string>();
        var joined = 0;
        using var statements = new Statements(command);
        foreach (var item in items)
        {
          if (!files.TryGetValue(item.ItemId, out var file))
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: $"No discovered file was found for item '{item.ItemId}'.")));
            continue;
          }

          try
          {
            var decision = Decide(statements, photos, command, file, item.MinnexItemId, now);
            if (decision.Joined)
            {
              joined++;
              changed.Add(decision.MinnexItemId);
              if (item.MinnexItemId is { } fresh)
              {
                changed.Add(fresh);
              }
            }

            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(
                Success: true,
                OutputFields: new Dictionary<string, string>(StringComparer.Ordinal) { [CopyStageContracts.CopyDecisionField.Value] = decision.Value },
                MinnexItemId: decision.MinnexItemId)));
          }
          catch (Exception ex) when (!PipelineEngineWriter.IsInfrastructure(ex))
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: $"The copy decision failed: {ex.Message}", ErrorStack: ex.StackTrace)));
          }
        }

        if (joined > 0)
        {
          SubtaskCounts.Add(command, context.SubtaskId, new[] { new SubtaskCount(JoinedCounter, string.Empty, joined) });
          if (executor.changes is { } sink && results.Count > 0)
          {
            var ids = changed.Distinct(StringComparer.Ordinal).ToArray();
            results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, () => sink.Publish(new LibraryChange(ids, cause, DetectDuplicatesStageExecutor.Dimensions))) };
          }
        }

        return results;
      };
    }

    public void Dispose()
    {
    }
  }

  /// <summary>Decides, and joins, one file in the engine write transaction.</summary>
  private static Decision Decide(Statements statements, PhotosOfBytes photos, SqliteCommand command, DiscoveredFileRow file, string? scannedMinnexItemId, string now)
  {
    var current = statements.ReadCopy(file.FileCopyId) ?? throw new InvalidOperationException($"File copy '{file.FileCopyId}' was not found.");
    var photo = new Decision(CopyDecisions.Photo, current.MinnexItemId);
    if (file.Outcome != "new" || current.ActiveRevisionId != file.RevisionId || current.ContentHash is null)
    {
      return photo;
    }

    // Decided before, in a run that did not finish: the minnex item the scan made for it is an alias of its photo now.
    if (scannedMinnexItemId is not null && scannedMinnexItemId != current.MinnexItemId && statements.AliasOf(scannedMinnexItemId) == current.MinnexItemId)
    {
      return new Decision(CopyDecisions.Copy, current.MinnexItemId);
    }

    if (current.HasUserIntent || current.MinnexItemState != "active")
    {
      return photo;
    }

    var anchor = FindAnchor(statements, photos, current.ContentHash, current.MinnexItemId);
    if (anchor is null)
    {
      // No other minnex item has the bytes: this file is their photo.
      photos.Remember(current.ContentHash, current.MinnexItemId, current.MinnexItemState);
      return photo;
    }

    if (statements.NotThatPhoto(file.FileCopyId, anchor.MinnexItemId))
    {
      return photo;
    }

    // Copies joined this file's minnex item before its own decision while another photo of the bytes was decided: they
    // go to that photo together, so the bytes are one photo.
    var group = current.HasOtherCopies;
    if (group && !statements.OnlyUnreadCopies(current.MinnexItemId, current.ContentHash))
    {
      return photo;
    }

    // Only the writes of a join can fail part-way: they are taken back alone, and the item fails.
    var transaction = command.Transaction ?? throw new InvalidOperationException("The join runs inside the engine write transaction.");
    transaction.Save(ItemSavepoint);
    try
    {
      if (group)
      {
        MinnexItemService.JoinCopiesOfPhoto(command, anchor.MinnexItemId, current.MinnexItemId, file.FileCopyId, Reason, now);
      }
      else
      {
        statements.Joins.Join(anchor.MinnexItemId, current.MinnexItemId, file.FileCopyId, Reason, now);
      }

      statements.RecordPair(anchor.FileCopyId, anchor.RevisionId, file.FileCopyId, file.RevisionId, now);
      transaction.Release(ItemSavepoint);
    }
    catch (Exception ex) when (!PipelineEngineWriter.IsInfrastructure(ex))
    {
      transaction.Rollback(ItemSavepoint);
      transaction.Release(ItemSavepoint);
      throw;
    }

    photos.Remember(current.ContentHash, anchor.MinnexItemId, anchor.State);
    return new Decision(CopyDecisions.Copy, anchor.MinnexItemId, Joined: true);
  }

  /// <summary>
  /// The photo a file of these bytes joins, with its file of them: the photo the lane found for the bytes last while it
  /// still has a file of them and is in the same state, else the oldest other minnex item with a file of them read whole,
  /// an active one before a deleted one. The hint keeps many files of the same bytes from each reading all the others.
  /// </summary>
  private static AnchorCopy? FindAnchor(Statements statements, PhotosOfBytes photos, byte[] contentHash, string ownMinnexItemId)
  {
    if (photos.Find(contentHash) is { } known && known.MinnexItemId != ownMinnexItemId
        && statements.CopyOfPhoto(known.MinnexItemId, contentHash) is { } copy && copy.State == known.State)
    {
      return copy;
    }

    return statements.OldestPhoto(contentHash, ownMinnexItemId) is { } oldest ? statements.CopyOfPhoto(oldest, contentHash) : null;
  }

  private sealed record CurrentCopy(string MinnexItemId, string? ActiveRevisionId, byte[]? ContentHash, string MinnexItemState, bool HasUserIntent, bool HasOtherCopies);

  private sealed record AnchorCopy(string MinnexItemId, string State, string FileCopyId, string RevisionId);

  /// <summary>
  /// The photo each set of bytes went to in one lane, in the engine writer: a hint for the next file of the bytes, which
  /// it checks before it uses it. It holds a bounded number of sets of bytes and starts again when full.
  /// </summary>
  private sealed class PhotosOfBytes
  {
    private const int Most = 4096;
    private readonly Dictionary<string, (string MinnexItemId, string State)> photos = new(StringComparer.Ordinal);

    public (string MinnexItemId, string State)? Find(byte[] contentHash) =>
        photos.TryGetValue(Convert.ToHexString(contentHash), out var photo) ? photo : null;

    public void Remember(byte[] contentHash, string minnexItemId, string state)
    {
      if (photos.Count >= Most)
      {
        photos.Clear();
      }

      photos[Convert.ToHexString(contentHash)] = (minnexItemId, state);
    }
  }

  /// <summary>The statements of one commit, each prepared once for the files of its claim.</summary>
  private sealed class Statements : IDisposable
  {
    private readonly SqliteCommand readCopy;
    private readonly SqliteCommand aliasOf;
    private readonly SqliteCommand oldestPhoto;
    private readonly SqliteCommand copyOfPhoto;
    private readonly SqliteCommand notThatPhoto;
    private readonly SqliteCommand onlyUnread;
    private readonly SqliteCommand pair;

    public Statements(SqliteCommand command)
    {
      var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
      SqliteCommand Prepare(string sql)
      {
        var prepared = connection.CreateCommand();
        prepared.Transaction = command.Transaction;
        prepared.CommandText = sql;
        return prepared;
      }

      // The file copy now: its minnex item and whether that holds another file copy, its active revision and its complete
      // content hash.
      readCopy = Prepare("""
          SELECT c.minnex_item_id, c.active_revision_id, CASE WHEN f.hash_status = 'complete' THEN f.content_hash END,
                 m.state, m.has_user_intent, EXISTS (SELECT 1 FROM file_copies AS other WHERE other.minnex_item_id = c.minnex_item_id AND other.id <> c.id)
          FROM file_copies AS c
          JOIN minnex_items AS m ON m.id = c.minnex_item_id
          LEFT JOIN fingerprints AS f ON f.revision_id = c.active_revision_id
          WHERE c.id = $id;
          """);
      aliasOf = Prepare("SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id;");
      // The oldest other minnex item with a file copy whose active revision has these bytes, read whole, an active one
      // before a deleted one: one pass over the files of the bytes, with no sort.
      oldestPhoto = Prepare("""
          SELECT m.id, MIN(CASE WHEN m.state = 'active' THEN '0' ELSE '1' END || m.created_at || m.id)
          FROM fingerprints AS f
          JOIN file_copies AS c ON c.active_revision_id = f.revision_id
          JOIN minnex_items AS m ON m.id = c.minnex_item_id
          WHERE f.content_hash = $hash AND f.hash_status = 'complete' AND c.minnex_item_id <> $own;
          """);
      // A minnex item's state and its file copy with these bytes, read whole: the file it shows when that has them, else
      // the first found among its own file copies.
      copyOfPhoto = Prepare("""
          SELECT m.state, c.id, c.active_revision_id
          FROM minnex_items AS m
          JOIN file_copies AS c ON c.id = m.canonical_file_copy_id
          JOIN fingerprints AS f ON f.revision_id = c.active_revision_id
          WHERE m.id = $item AND f.content_hash = $hash AND f.hash_status = 'complete'
          UNION ALL
          SELECT m.state, c.id, c.active_revision_id
          FROM file_copies AS c
          CROSS JOIN fingerprints AS f ON f.revision_id = c.active_revision_id
          JOIN minnex_items AS m ON m.id = c.minnex_item_id
          WHERE c.minnex_item_id = $item AND f.content_hash = $hash AND f.hash_status = 'complete'
          LIMIT 1;
          """);
      // Whether the user said the file copy is not the same photo as a file copy of the minnex item.
      notThatPhoto = Prepare("""
          SELECT EXISTS (
              SELECT 1 FROM file_copy_pair_decisions AS d
              JOIN file_copies AS other ON other.id = CASE WHEN d.file_copy_a_id = $copy THEN d.file_copy_b_id ELSE d.file_copy_a_id END
              WHERE d.decision = 'not_same_photo' AND (d.file_copy_a_id = $copy OR d.file_copy_b_id = $copy) AND other.minnex_item_id = $item);
          """);
      // Whether every file copy of the minnex item has these bytes and it has no previews yet: no step read its pixels.
      onlyUnread = Prepare("""
          SELECT NOT EXISTS (
                  SELECT 1 FROM file_copies AS c LEFT JOIN fingerprints AS f ON f.revision_id = c.active_revision_id
                  WHERE c.minnex_item_id = $id AND (f.content_hash IS NOT $hash OR f.hash_status IS NOT 'complete'))
             AND NOT EXISTS (
                  SELECT 1 FROM minnex_items AS m JOIN thumbnail_artifacts AS t ON t.revision_id = m.shown_revision_id WHERE m.id = $id);
          """);
      // The pair as the copy sweep records two files of the same bytes: joined, by the bytes, not compared.
      pair = Prepare("""
          INSERT INTO copy_pair_decisions (file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, outcome, signal, compared, decided_at)
          VALUES ($a, $b, $revisionA, $revisionB, 'joined', 'same_bytes', 0, $now)
          ON CONFLICT (file_copy_a_id, file_copy_b_id) DO UPDATE SET
              revision_a_id = excluded.revision_a_id, revision_b_id = excluded.revision_b_id, source = NULL, score = NULL, method = NULL,
              score_version = NULL, outcome = excluded.outcome, signal = excluded.signal, compared = excluded.compared, decided_at = excluded.decided_at;
          """);
      Joins = new MinnexItemService.FreshFileCopyJoins(command);
    }

    public MinnexItemService.FreshFileCopyJoins Joins { get; }

    public CurrentCopy? ReadCopy(string fileCopyId)
    {
      Bind(readCopy, ("$id", fileCopyId));
      using var reader = readCopy.ExecuteReader();
      return reader.Read()
          ? new CurrentCopy(
              reader.GetString(0),
              reader.IsDBNull(1) ? null : reader.GetString(1),
              reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2),
              reader.GetString(3),
              reader.GetInt64(4) == 1,
              reader.GetInt64(5) == 1)
          : null;
    }

    /// <summary>The minnex item an alias resolves to; null for an id that is no alias.</summary>
    public string? AliasOf(string minnexItemId)
    {
      Bind(aliasOf, ("$id", minnexItemId));
      return aliasOf.ExecuteScalar() as string;
    }

    public string? OldestPhoto(byte[] contentHash, string ownMinnexItemId)
    {
      Bind(oldestPhoto, ("$hash", contentHash), ("$own", ownMinnexItemId));
      using var reader = oldestPhoto.ExecuteReader();
      return reader.Read() && !reader.IsDBNull(0) ? reader.GetString(0) : null;
    }

    public AnchorCopy? CopyOfPhoto(string minnexItemId, byte[] contentHash)
    {
      Bind(copyOfPhoto, ("$item", minnexItemId), ("$hash", contentHash));
      using var reader = copyOfPhoto.ExecuteReader();
      return reader.Read() ? new AnchorCopy(minnexItemId, reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
    }

    public bool NotThatPhoto(string fileCopyId, string minnexItemId)
    {
      Bind(notThatPhoto, ("$copy", fileCopyId), ("$item", minnexItemId));
      return Convert.ToInt64(notThatPhoto.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    public bool OnlyUnreadCopies(string minnexItemId, byte[] contentHash)
    {
      Bind(onlyUnread, ("$id", minnexItemId), ("$hash", contentHash));
      return Convert.ToInt64(onlyUnread.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    public void RecordPair(string anchorCopyId, string anchorRevisionId, string fileCopyId, string revisionId, string now)
    {
      var (a, b, revisionA, revisionB) = string.CompareOrdinal(anchorCopyId, fileCopyId) < 0
          ? (anchorCopyId, fileCopyId, anchorRevisionId, revisionId)
          : (fileCopyId, anchorCopyId, revisionId, anchorRevisionId);
      Bind(pair, ("$a", a), ("$b", b), ("$revisionA", revisionA), ("$revisionB", revisionB), ("$now", now));
      pair.ExecuteNonQuery();
    }

    public void Dispose()
    {
      readCopy.Dispose();
      aliasOf.Dispose();
      oldestPhoto.Dispose();
      copyOfPhoto.Dispose();
      notThatPhoto.Dispose();
      onlyUnread.Dispose();
      pair.Dispose();
      Joins.Dispose();
    }

    private static void Bind(SqliteCommand command, params (string Name, object Value)[] values)
    {
      command.Parameters.Clear();
      foreach (var (name, value) in values)
      {
        command.Parameters.AddWithValue(name, value);
      }
    }
  }
}
