using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Join Near-Duplicates: right after its previews, a file the scan found new that is the same photo as one the library
/// has, made smaller, saved again or turned, joins that photo as one of its file copies, with its own path and evidence,
/// before any step reads its pixels for itself. The check is the copy sweep's for one file over the dHash index
/// (<see cref="CopyPartners.Pictures"/>): the media-content face veto, the aligned pixel test on the large tiers and complete-link
/// joining, all on the lane. The engine writer joins only while every file of the two photos is as the check read it, and
/// otherwise lets the item run again. A new file whose own decision is still to make is no photo of the library yet
/// (<see cref="UndecidedNearDuplicates"/>): a file joins the one photo of its picture the library has, whatever new files
/// of that picture wait beside it, and of new files alone it joins the one holding the richest file of their picture,
/// or, holding it itself, is decided the photo they join. A file whose decision commits before or with another's is a
/// photo to that other file, so files of one picture end as one photo whatever lanes and claims they ran in. A file joins
/// one photo only: a file that would bring two photos together, that reaches a photo only through another file, that the
/// scan did not find new, a minnex item the user changed and a file the user said is not that photo stay photos of their
/// own, and the copy sweep still sees every file. A file never joins a deleted photo. The photo shows the joined file when
/// it is the richer file, the user chose none and no richer file of its picture waits for its own decision; its picture
/// steps then read it once more through the joined file's work items. A file is a photo of its own only while its minnex item shows it: one that another file's join or a copy
/// sweep brought into a photo that shows another file is decided a copy of that photo, so the picture steps read each
/// photo's shown file once. While the dHash index of a library made before it is being filled, the items wait for it.
/// </summary>
internal sealed class JoinNearDuplicatesStageExecutor : IBatchStageExecutor
{
  /// <summary>The counter of the files that joined a photo.</summary>
  public const string JoinedCounter = "joined";

  /// <summary>The counter of the joined files a photo shows now.</summary>
  public const string ShownCounter = "shown";

  /// <summary>The reason a joined file's merge event names.</summary>
  public const string Reason = "same_picture";

  private const string JoinSavepoint = "near_join";

  /// <summary>Each check reads the pictures of its pairs: a lane takes a few items at once.</summary>
  private static readonly StageLaneProfile Profile = new(4, int.MaxValue);

  private readonly string databasePath;
  private readonly MinnexItemService minnexItems;
  private readonly IFileCopyCaptureSource captures;
  private readonly ImportDiscoveryRepository discovery;
  private readonly ILibraryChangeSink? changes;
  private readonly Func<DateTimeOffset> clock;
  private int highThresholdIndexBuilds;

  public JoinNearDuplicatesStageExecutor(string databasePath, MinnexItemService minnexItems, IFileCopyCaptureSource captures, ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.minnexItems = minnexItems ?? throw new ArgumentNullException(nameof(minnexItems));
    this.captures = captures ?? throw new ArgumentNullException(nameof(captures));
    this.changes = changes;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discovery = new ImportDiscoveryRepository(databasePath);
  }

  public StageId StageId => CopyStageContracts.JoinNearDuplicatesStageId;

  public StageLaneProfile LaneProfile => Profile;

  /// <summary>Number of in-memory high-threshold dHash indexes built across lanes of this executor.</summary>
  internal int HighThresholdIndexBuilds => Volatile.Read(ref highThresholdIndexBuilds);

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    CopyThresholds thresholds;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      thresholds = CopyThresholds.Read(connection);
    }

    return new NearLane(this, context, CopyStageSupport.ChangeCauseOf(databasePath, context.JobId), thresholds);
  }

  private static readonly IReadOnlyDictionary<string, string> EmptyRoles = new Dictionary<string, string>(StringComparer.Ordinal);

  /// <summary>
  /// What the check of one file read: the file as a photo of its own when it has no sweep; else the sweep, the other minnex
  /// items of the file's group, those the file was joined to by its own pairs, the one holding the richest file of
  /// the group (null when that is the file's own), and the RAW pair roles precomputed on the read lane.
  /// </summary>
  private sealed record NearCheck(
      DiscoveredFileRow File,
      CopySweepResult? Sweep,
      IReadOnlyList<string> Others,
      IReadOnlySet<string> Direct,
      string? Richest,
      IReadOnlyDictionary<string, string> RawRoles)
  {
    public static NearCheck Alone(DiscoveredFileRow file, CopySweepResult? sweep) =>
        new(file, sweep, Array.Empty<string>(), new HashSet<string>(StringComparer.Ordinal), null, EmptyRoles);
  }

  private sealed class NearLane : IStageLane
  {
    private readonly JoinNearDuplicatesStageExecutor executor;
    private readonly StageLaneContext context;
    private readonly LibraryChangeCause cause;
    private readonly CopyThresholds thresholds;
    private readonly HighThresholdDhashCache? highThresholdCache;
    private bool warnedHighThreshold;

    public NearLane(JoinNearDuplicatesStageExecutor executor, StageLaneContext context, LibraryChangeCause cause, CopyThresholds thresholds)
    {
      this.executor = executor;
      this.context = context;
      this.cause = cause;
      this.thresholds = thresholds;
      highThresholdCache = thresholds.PerceptualHamming > CopyCandidates.IndexDhashDistance
          ? new HighThresholdDhashCache(() => Interlocked.Increment(ref executor.highThresholdIndexBuilds))
          : null;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      var checks = new Dictionary<string, NearCheck>(StringComparer.Ordinal);
      var failures = new Dictionary<string, Exception>(StringComparer.Ordinal);
      highThresholdCache?.BeginBatch();
      if (thresholds.PerceptualHamming <= CopyCandidates.IndexDhashDistance && !DhashSegmentStore.AwaitFilled(executor.databasePath, cancellationToken))
      {
        // The index does not hold the library's photos yet: the items wait for it.
        return StageBatch.Results(Array.Empty<StageItemResult>());
      }

      IReadOnlyDictionary<string, DiscoveredFileRow> files;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        files = executor.discovery.LoadDiscoveredFiles(connection, context.JobId, items);
      }

      foreach (var item in items)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (!files.TryGetValue(item.ItemId, out var file))
        {
          continue;
        }

        try
        {
          checks[item.ItemId] = executor.Check(file, context.CpuPermits, thresholds, highThresholdCache, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !PipelineEngineWriter.IsInfrastructure(ex))
        {
          failures[item.ItemId] = ex;
        }
      }

      return command =>
      {
        var now = MinnexItems.FormatTimestamp(executor.clock());
        var results = new List<StageItemResult>(items.Count);
        var changed = new List<string>();
        var joined = false;
        var counts = new List<SubtaskCount>();
        // The minnex items this commit made photos of the library: a file decided a photo of its own, or a photo a file
        // joined. Their decisions are written with this commit, so a file decided after them in it counts them as photos.
        var photosHere = new HashSet<string>(StringComparer.Ordinal);
        void Keep(CopySweepResult? read)
        {
          if (read is not null)
          {
            // Joins no photo: the facts it read and the pairs it refused hold whatever the copy sweep decides later.
            CopyFileFactsStore.Upsert(command, read.NewFacts, now);
            CopyPairDecisionStore.Upsert(command, read.Decisions.Where(decision => decision.Outcome == CopyPairOutcome.Refused), read.Files, now);
            counts.AddRange(read.Counts.Where(count => count.Counter != CopySweep.SweptCounter));
          }
        }

        foreach (var item in items)
        {
          if (failures.TryGetValue(item.ItemId, out var failure))
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: $"The near-duplicate check failed: {failure.Message}", ErrorStack: failure.StackTrace)));
            continue;
          }

          if (!checks.TryGetValue(item.ItemId, out var check))
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: $"No discovered file was found for item '{item.ItemId}'.")));
            continue;
          }

          if (Current(command, check.File.FileCopyId) is not { } current)
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: $"File copy '{check.File.FileCopyId}' was not found.")));
            continue;
          }

          string? photo = null;
          var established = false;
          if (check.Sweep is { } sweep && check.Others.Count > 0)
          {
            var fileItem = sweep.Files[check.File.FileCopyId].MinnexItemId;
            if (current.MinnexItemId != fileItem || !current.Shown || !AllActive(command, check.Others))
            {
              // A file of the group moved to another photo since the check read it: the item runs again.
              continue;
            }

            // The photos of the library in the group: those it had, and those decided since or in this commit. A new
            // file still waiting for its own decision is none of them.
            var undecided = UndecidedNearDuplicates.Items(command, check.Others);
            undecided.ExceptWith(photosHere);
            var photos = check.Others.Where(other => !undecided.Contains(other)).ToArray();
            (photo, established) = photos.Length switch
            {
              1 => (photos[0], true),
              0 => (check.Richest, false),
              _ => (null, false),
            };
            if (photo is not null && !check.Direct.Contains(photo))
            {
              photo = null;
            }

            if (photo is not null && !StillAsRead(command, sweep, fileItem, photo))
            {
              // A file of the two photos changed since the check read them: the item runs again.
              continue;
            }
          }

          if (photo is null || check.Sweep is not { } join)
          {
            Keep(check.Sweep);

            // A photo of its own while it is the file its minnex item shows; a file another file's join or the copy sweep
            // brought into a photo that shows another file is a copy of that photo, whose picture steps run once.
            if (current.Shown)
            {
              photosHere.Add(current.MinnexItemId);
            }

            results.Add(Decided(item, current.Shown ? CopyDecisions.Photo : CopyDecisions.Copy, current.MinnexItemId));
            changed.Add(current.MinnexItemId);
            continue;
          }

          var ownItem = join.Files[check.File.FileCopyId].MinnexItemId;

          // Only the writes of a join can fail part-way: they are taken back alone, and the item fails.
          var transaction = command.Transaction ?? throw new InvalidOperationException("The join runs inside the engine write transaction.");
          transaction.Save(JoinSavepoint);
          bool shown;
          try
          {
            CopyFileFactsStore.Upsert(command, join.NewFacts, now);
            CopyPairDecisionStore.Upsert(command, join.Decisions, join.Files, now);
            var shownBefore = ShownRevision(command, photo);
            MinnexItemService.JoinCopiesOfPhoto(command, photo, ownItem, check.File.FileCopyId, Reason, now);
            // A richer file of the picture still to decide shows the photo when it joins: the file shows it only when it
            // was the richest the check read, so the picture steps read the photo once more only for the richest.
            if (check.Richest is null)
            {
              executor.ShowRicherFile(command, photo, join.Files.Values.Where(file => file.MinnexItemId == ownItem).Select(file => file.FileCopyId).ToHashSet(StringComparer.Ordinal), check.RawRoles, now);
            }
            shown = ShownRevision(command, photo) != shownBefore;
            transaction.Release(JoinSavepoint);
          }
          catch (Exception ex) when (!PipelineEngineWriter.IsInfrastructure(ex))
          {
            transaction.Rollback(JoinSavepoint);
            transaction.Release(JoinSavepoint);
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: $"The join of a near-duplicate failed: {ex.Message}", ErrorStack: ex.StackTrace)));
            continue;
          }

          counts.AddRange(join.Counts.Where(count => count.Counter != CopySweep.SweptCounter));
          counts.Add(new SubtaskCount(JoinedCounter, string.Empty, 1));
          if (shown)
          {
            counts.Add(new SubtaskCount(ShownCounter, string.Empty, 1));
          }

          if (established)
          {
            photosHere.Add(photo);
          }

          joined = true;
          changed.Add(photo);
          changed.Add(ownItem);
          results.Add(Decided(item, shown ? CopyDecisions.Shown : CopyDecisions.Copy, photo));
        }

        if (counts.Count > 0)
        {
          SubtaskCounts.Add(command, context.SubtaskId, counts.GroupBy(count => (count.Counter, count.Label)).Select(group => new SubtaskCount(group.Key.Counter, group.Key.Label, group.Sum(count => count.Total))).ToArray());
        }

        if (changed.Count > 0 && executor.changes is { } sink && results.Count > 0)
        {
          // A photo of its own shows once its decision is made; a joined file's photo shows its files anew.
          var ids = changed.Distinct(StringComparer.Ordinal).ToArray();
          var dimensions = joined ? DetectDuplicatesStageExecutor.Dimensions : null;
          results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, () => sink.Publish(new LibraryChange(ids, cause, dimensions))) };
        }

        if (thresholds.PerceptualHamming > CopyCandidates.IndexDhashDistance && !warnedHighThreshold && results.Count > 0)
        {
          var warning = new StageExecutionWarning(CopyThresholds.HighHammingThresholdWarning, CopyThresholds.HighHammingThresholdMessage(thresholds.PerceptualHamming));
          results[0] = results[0] with
          {
            Result = results[0].Result with
            {
              Warnings = results[0].Result.Warnings is { Count: > 0 } existing ? existing.Append(warning).ToArray() : new[] { warning },
            },
          };
          warnedHighThreshold = true;
        }

        return results;
      };
    }

    public void Dispose()
    {
      highThresholdCache?.Clear();
    }

    private static StageItemResult Decided(PipelineWorkItem item, string decision, string minnexItemId) =>
        new(item.ItemId, new StageExecutionResult(
            Success: true,
            OutputFields: new Dictionary<string, string>(StringComparer.Ordinal) { [CopyStageContracts.NearDuplicateDecisionField.Value] = decision },
            MinnexItemId: minnexItemId));
  }

  /// <summary>
  /// The check of one file on the lane: a file the scan found new that its minnex item shows is swept against the dHash
  /// index; the other minnex items of its group are those the writer can join it to.
  /// </summary>
  private NearCheck Check(
      DiscoveredFileRow file,
      IStageCpuPermits? permits,
      CopyThresholds thresholds,
      HighThresholdDhashCache? highThresholdCache,
      CancellationToken cancellationToken)
  {
    if (file.Outcome != "new" || file.ActiveRevisionId != file.RevisionId)
    {
      return NearCheck.Alone(file, null);
    }

    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      if (!ItemShows(connection, file.FileCopyId))
      {
        return NearCheck.Alone(file, null);
      }
    }

    var sweep = CopySweep.Run(databasePath, new[] { file.FileCopyId }, captures, permits, cancellationToken, sweepAgain: true, CopyPartners.Pictures, thresholds, highThresholdCache);
    if (!sweep.Files.TryGetValue(file.FileCopyId, out var own))
    {
      return NearCheck.Alone(file, null);
    }

    var group = sweep.Components.FirstOrDefault(component => component.Contains(file.FileCopyId, StringComparer.Ordinal)) ?? Array.Empty<string>();
    var others = group.Select(id => sweep.Files[id].MinnexItemId).Where(id => id != own.MinnexItemId).Distinct(StringComparer.Ordinal).ToArray();
    if (others.Length == 0)
    {
      return NearCheck.Alone(file, sweep);
    }

    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      if (HasUserIntent(connection, own.MinnexItemId))
      {
        // A minnex item the user changed keeps its file.
        return NearCheck.Alone(file, sweep);
      }

      var direct = sweep.Decisions
          .Where(decision => decision.Outcome == CopyPairOutcome.Joined && (decision.First == file.FileCopyId || decision.Second == file.FileCopyId))
          .Select(decision => sweep.Files[decision.First == file.FileCopyId ? decision.Second : decision.First].MinnexItemId)
          .Where(others.Contains)
          .ToHashSet(StringComparer.Ordinal);
      var (richest, rawRoles) = RichestOf(connection, sweep, others.Append(own.MinnexItemId).ToArray(), own.MinnexItemId, thresholds.SameShot);
      return new NearCheck(file, sweep, others, direct, richest, rawRoles);
    }
  }

  /// <summary>
  /// The minnex item holding the richest file of the group (<see cref="MinnexItemFusion.ChooseCanonical"/> over the files of
  /// all its minnex items, none of them shown by the one photo they would be yet, whatever file a user chose for one of
  /// them, with the roles of the RAW pairs among them that the copy sweep will store), or null when that file is in
  /// <paramref name="ownItem"/>, together with those precomputed RAW pair roles for the write commit.
  /// </summary>
  private static (string? Richest, IReadOnlyDictionary<string, string> RawRoles) RichestOf(SqliteConnection connection, CopySweepResult sweep, IReadOnlyList<string> minnexItemIds, string ownItem, double sameShotThreshold)
  {
    var roles = CapturePairs.RawRoles(sweep.Files.Values.ToArray(), sameShotThreshold: sameShotThreshold);
    var copies = FusionStore.ReadCopies(connection, minnexItemIds)
        .SelectMany(pair => pair.Value.Select(copy => (Item: pair.Key, Copy: WithRawRole((sweep.Files.TryGetValue(copy.FileCopyId, out var read) && read.Facts is { } facts && facts.RevisionId == copy.RevisionId ? copy with { Facts = facts } : copy) with { Canonical = false }, roles))))
        .ToArray();
    if (copies.Length == 0)
    {
      return (null, roles);
    }

    var missingEvidence = copies.Where(entry => entry.Copy.Evidence is null).Select(entry => entry.Copy).ToArray();
    if (missingEvidence.Length > 0)
    {
      var evidence = VisualCopyEvidence.Read(connection, missingEvidence);
      for (var i = 0; i < copies.Length; i++)
      {
        if (copies[i].Copy.Evidence is null && evidence.TryGetValue(copies[i].Copy.FileCopyId, out var copyEvidence))
        {
          copies[i] = (copies[i].Item, copies[i].Copy with { Evidence = copyEvidence });
        }
      }
    }

    var weights = VisualCopyWeights.Read(connection);
    var richest = MinnexItemFusion.ChooseCanonical(copies.Select(entry => entry.Copy).ToArray(), FusionIntent.None, weights).CanonicalFileCopyId;
    var item = copies.First(entry => entry.Copy.FileCopyId == richest).Item;
    return (item == ownItem ? null : item, roles);
  }

  /// <summary>
  /// Makes the photo show the highest-scoring of the joined files when the user chose no file.
  /// Consumes the RAW pair roles precomputed on the read lane so no image decoding runs inside the write transaction.
  /// </summary>
  private void ShowRicherFile(SqliteCommand command, string photo, IReadOnlySet<string> joinedFiles, IReadOnlyDictionary<string, string> rawRoles, string now)
  {
    var connection = command.Connection!;
    if (!FusionStore.ReadCopies(connection, new[] { photo }, command.Transaction).TryGetValue(photo, out var copies) || copies.Count == 0)
    {
      return;
    }

    var facts = CopyFileFactsStore.Read(connection, copies.Select(copy => copy.FileCopyId), command.Transaction);
    var withFacts = copies.Select(copy => WithRawRole(facts.TryGetValue(copy.FileCopyId, out var fact) && fact.RevisionId == copy.RevisionId ? copy with { Facts = fact } : copy, rawRoles)).ToArray();
    var intent = FusionStore.ReadIntents(connection, new[] { photo }, command.Transaction).GetValueOrDefault(photo) ?? FusionIntent.None;
    if (intent.CanonicalChoice is not null || !withFacts.Any(copy => copy.Canonical))
    {
      return;
    }

    var weights = VisualCopyWeights.Read(connection, command.Transaction);
    var choice = MinnexItemFusion.ChooseCanonical(withFacts, intent, weights);
    if (choice.ChosenBy == CanonicalCopyChooser.ShowScore && joinedFiles.Contains(choice.CanonicalFileCopyId) && !withFacts.Single(copy => copy.FileCopyId == choice.CanonicalFileCopyId).Canonical)
    {
      minnexItems.SetCanonicalCopy(command, photo, choice.CanonicalFileCopyId, now);
    }
  }

  /// <summary>A file copy with the RAW pair role the copy sweep will store for it, while it has no stored role.</summary>
  private static FusionCopy WithRawRole(FusionCopy copy, IReadOnlyDictionary<string, string> roles) =>
      copy.CaptureRole is null && roles.TryGetValue(copy.FileCopyId, out var role) ? copy with { CaptureRole = role } : copy;

  /// <summary>
  /// The minnex item a file copy is in now, and whether that item shows the file: a revision of it, or no revision yet.
  /// </summary>
  private const string CurrentSql = """
      SELECT c.minnex_item_id,
             m.shown_revision_id IS NULL OR EXISTS (SELECT 1 FROM file_copy_revisions AS r WHERE r.id = m.shown_revision_id AND r.file_copy_id = c.id)
      FROM file_copies AS c JOIN minnex_items AS m ON m.id = c.minnex_item_id
      WHERE c.id = $id;
      """;

  private static bool ItemShows(SqliteConnection connection, string fileCopyId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = CurrentSql;
    command.Parameters.AddWithValue("$id", fileCopyId);
    using var reader = command.ExecuteReader();
    return reader.Read() && reader.GetInt64(1) == 1;
  }

  private static (string MinnexItemId, bool Shown)? Current(SqliteCommand command, string fileCopyId)
  {
    command.Parameters.Clear();
    command.CommandText = CurrentSql;
    command.Parameters.AddWithValue("$id", fileCopyId);
    (string, bool)? current = null;
    using (var reader = command.ExecuteReader())
    {
      if (reader.Read())
      {
        current = (reader.GetString(0), reader.GetInt64(1) == 1);
      }
    }

    command.Parameters.Clear();
    return current;
  }

  /// <summary>Whether the minnex items still exist under these ids and are not deleted: none was merged into another.</summary>
  private static bool AllActive(SqliteCommand command, IReadOnlyList<string> minnexItemIds)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM minnex_items WHERE id IN (SELECT value FROM json_each($ids)) AND state = 'active';";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var active = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    command.Parameters.Clear();
    return active == minnexItemIds.Count;
  }

  private static bool HasUserIntent(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT has_user_intent FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is long intent && intent == 1;
  }

  private static string? ShownRevision(SqliteCommand command, string minnexItemId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT shown_revision_id FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    var shown = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    return shown;
  }

  /// <summary>
  /// Whether the two minnex items hold exactly the files the check read, at the revisions it read, both still active,
  /// the file's own without user intent, and no "not the same photo" of the user lies between a file of one and a file
  /// of the other.
  /// </summary>
  private static bool StillAsRead(SqliteCommand command, CopySweepResult sweep, string fileItem, string photo)
  {
    var read = sweep.Files.Values
        .Where(file => (file.MinnexItemId == fileItem || file.MinnexItemId == photo) && file.RevisionId is not null)
        .ToDictionary(file => file.FileCopyId, StringComparer.Ordinal);
    command.Parameters.Clear();
    command.CommandText = """
        SELECT c.id, c.minnex_item_id, c.active_revision_id, m.state, m.has_user_intent
        FROM file_copies AS c JOIN minnex_items AS m ON m.id = c.minnex_item_id
        WHERE c.minnex_item_id IN ($own, $photo) AND c.active_revision_id IS NOT NULL;
        """;
    command.Parameters.AddWithValue("$own", fileItem);
    command.Parameters.AddWithValue("$photo", photo);
    var now = 0;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        now++;
        var item = reader.GetString(1);
        if (!read.TryGetValue(reader.GetString(0), out var file) || file.MinnexItemId != item || file.RevisionId != reader.GetString(2)
            || reader.GetString(3) != "active" || (item == fileItem && reader.GetInt64(4) == 1))
        {
          command.Parameters.Clear();
          return false;
        }
      }
    }

    command.Parameters.Clear();
    if (now != read.Count)
    {
      return false;
    }

    command.CommandText = """
        SELECT EXISTS (
            SELECT 1 FROM file_copies AS a
            JOIN file_copy_pair_decisions AS d ON d.file_copy_a_id = a.id AND d.decision = 'not_same_photo'
            JOIN file_copies AS b ON b.id = d.file_copy_b_id
            WHERE a.minnex_item_id IN ($own, $photo) AND b.minnex_item_id IN ($own, $photo) AND a.minnex_item_id <> b.minnex_item_id);
        """;
    command.Parameters.AddWithValue("$own", fileItem);
    command.Parameters.AddWithValue("$photo", photo);
    var split = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    command.Parameters.Clear();
    return !split;
  }
}
