using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What changed for the photos held back since the last read (<see cref="ImportFollowUpHolds.Refresh"/>):
/// <paramref name="Released"/>, the photos no import holds any longer, because the import was done with them or ended;
/// <paramref name="Ended"/>, those of them whose import ended; whether another import, or another job of one, started,
/// so every photo a follow-up names must be looked up again; and <paramref name="Merged"/>, the photos looked up before
/// that took in the files of another photo since, which are looked up again.
/// </summary>
internal sealed record ImportHoldsChange(IReadOnlyCollection<string> Released, IReadOnlySet<string> Ended, bool ImportStarted, IReadOnlyCollection<string> Merged);

/// <summary>
/// The photos an import that has not ended still works on, whose follow-ups the engine holds back: a follow-up that ran
/// for such a photo would redo the import's own steps for it. A photo is held while one of the items the import made of
/// it (<see cref="ImportPhotoItems"/>) has a row open in the photo's own steps (<see cref="PipelineJobPlan.PhotoSubtaskIds"/>),
/// in the import or in a rerun that goes on with it, so a photo with two files waits for both. A photo whose files were
/// merged waits for the items of every photo merged into it, as a photo of the library waits while the import still
/// works on a file that joined it; an item an import made before the engine numbered them holds nothing back.
/// Only the photos a follow-up names are looked up, each once while the same imports run, and looked at again when an
/// item of theirs is done, a merge gave them other files, or the import or a job of it ended: holding back costs nothing
/// while no import runs, a few index reads per photo named or item done while one does, and one look-up in memory to
/// tell whether a photo is held.
/// </summary>
internal sealed class ImportFollowUpHolds
{
  private const string UnfinishedStates = "('creating', 'pending', 'running', 'paused', 'resuming', 'cancelling')";

  /// <summary>The most photos one look-up reads (<see cref="Check"/>), so a pass that looks up many stays short.</summary>
  public const int PhotosPerCheck = 50_000;

  // The most photos one statement looks up.
  private const int PhotosPerRead = 10_000;

  // Whether item p of job $job has a row open in one of the steps the JSON array $steps names; row ids follow
  // PipelineItemIds. An item numbered done has none: its rows there never open again in the job.
  private const string OpenItemSql = """
      NOT EXISTS (SELECT 1 FROM job_items_done AS done WHERE done.job_id = $job AND done.item_index = p.item_index)
      AND EXISTS (SELECT 1 FROM json_each($steps) AS step
                  JOIN job_subtask_items AS r ON r.id = step.value || ':' || p.item_index
                  WHERE r.state IN ('ready', 'queued', 'active'))
      """;

  // The photos named, each by itself or by an id merged into it, that job $job made an item of with a row still open in
  // the photo's own steps. The ids merged into a photo are read first (CROSS JOIN keeps that order), so no look-up
  // reads the job's other items.
  private const string HeldSql = $"""
      WITH asked(id) AS (SELECT DISTINCT value FROM json_each($ids)),
      photos AS (
          SELECT asked.id AS asked, COALESCE(alias.minnex_item_id, asked.id) AS photo
          FROM asked LEFT JOIN minnex_item_aliases AS alias ON alias.alias_id = asked.id)
      SELECT photos.asked, photos.photo
      FROM photos
      WHERE EXISTS (SELECT 1 FROM job_photo_items AS p WHERE p.job_id = $job AND p.minnex_item_id = photos.photo AND {OpenItemSql})
         OR EXISTS (SELECT 1 FROM minnex_item_aliases AS merged
                    CROSS JOIN job_photo_items AS p ON p.job_id = $job AND p.minnex_item_id = merged.alias_id
                    WHERE merged.minnex_item_id = photos.photo AND {OpenItemSql});
      """;

  private readonly Dictionary<string, RunningImport> imports = new(StringComparer.Ordinal);

  // The ids follow-ups named that are held back, with how many running imports hold each.
  private readonly Dictionary<string, int> held = new(StringComparer.Ordinal);

  // Ids looked up that no running import holds; forgotten when another import or job of one starts.
  private readonly HashSet<string> free = new(StringComparer.Ordinal);

  // The last identity event a read saw while imports ran; null while none runs.
  private long? eventsSeen;

  /// <summary>Whether a photo is held back for an import that still works on it.</summary>
  public bool Holds(string minnexItemId) => held.ContainsKey(minnexItemId);

  /// <summary>Whether the photo was looked up already, or needs no look-up because no import runs.</summary>
  public bool Known(string minnexItemId) => imports.Count == 0 || free.Contains(minnexItemId) || held.ContainsKey(minnexItemId);

  /// <summary>
  /// Reads which imports and jobs of them run, the items of theirs done and the merges since the last read, and looks
  /// at the photos those concern again. Everything is read before anything changes, so a read that fails leaves the
  /// holds as they were.
  /// </summary>
  public ImportHoldsChange Refresh(SqliteConnection connection)
  {
    var running = ReadRunning(connection);
    var tracked = imports.Values.SelectMany(import => import.Jobs).Select(job => job.JobId).ToHashSet(StringComparer.Ordinal);

    // A job seen for the first time. One of an import held for before reads its done items from the first, as they may
    // end a photo held; an import seen for the first time holds nothing yet, so its jobs start after the items done.
    var added = new List<(string ImportId, TrackedJob Job)>();
    foreach (var (importId, read) in running)
    {
      foreach (var jobId in read.Where(jobId => !tracked.Contains(jobId)))
      {
        added.Add((importId, new TrackedJob(jobId, ReadSteps(connection, jobId), imports.ContainsKey(importId) ? 0 : ImportPhotoItems.LastDone(connection, jobId))));
      }
    }

    var done = new List<(RunningImport Import, TrackedJob Job, long Seq, string MinnexItemId)>();
    foreach (var import in imports.Values.Where(import => running.ContainsKey(import.ImportId)))
    {
      foreach (var job in import.Jobs.Where(job => running[import.ImportId].Contains(job.JobId)))
      {
        done.AddRange(ImportPhotoItems.DoneAfter(connection, job.JobId, job.DoneSeen).Select(item => (import, job, item.Seq, item.MinnexItemId)));
      }
    }

    // The photos that took in another's files since the last read, each with every id merged into it.
    var merges = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
    long? lastEvent = null;
    if (running.Count > 0)
    {
      lastEvent = LastEvent(connection);
      if (eventsSeen is { } seen)
      {
        foreach (var survivor in MergedInto(connection, seen, lastEvent.Value))
        {
          merges[survivor] = MergedIds(connection, survivor);
        }
      }
    }

    var photoOf = Resolve(connection, done.Select(item => item.MinnexItemId).Distinct(StringComparer.Ordinal).ToArray());
    bool HeldBy(RunningImport import, string photo) =>
        import.Held.ContainsKey(photo) || (merges.TryGetValue(photo, out var mergedIds) && mergedIds.Any(import.Held.ContainsKey));

    // The photos held that are looked at again: one with an item done, one a merge gave other files, and every photo of
    // an import one of whose jobs ended while it runs on.
    var again = new Dictionary<RunningImport, HashSet<string>>();
    foreach (var (import, _, _, minnexItemId) in done.Where(item => HeldBy(item.Import, photoOf[item.MinnexItemId])))
    {
      Add(again, import, photoOf[minnexItemId]);
    }

    foreach (var import in imports.Values.Where(import => running.ContainsKey(import.ImportId)))
    {
      var jobEnded = import.Jobs.Any(job => !running[import.ImportId].Contains(job.JobId));
      foreach (var photo in merges.Keys.Where(survivor => HeldBy(import, survivor)).Concat(jobEnded ? import.Held.Keys : Array.Empty<string>()))
      {
        Add(again, import, photo);
      }
    }

    var stillHeld = again.ToDictionary(
        pair => pair.Key,
        pair =>
        {
          var jobs = pair.Key.Jobs.Where(job => running[pair.Key.ImportId].Contains(job.JobId))
              .Concat(added.Where(add => add.ImportId == pair.Key.ImportId).Select(add => add.Job));
          return HeldOf(connection, jobs, pair.Value).Select(found => found.Asked).ToHashSet(StringComparer.Ordinal);
        });

    var released = new List<string>();
    var ended = new HashSet<string>(StringComparer.Ordinal);
    foreach (var import in imports.Values.Where(import => !running.ContainsKey(import.ImportId)).ToArray())
    {
      foreach (var id in import.Held.Values.SelectMany(ids => ids))
      {
        if (Release(id))
        {
          released.Add(id);
          ended.Add(id);
        }
      }

      imports.Remove(import.ImportId);
    }

    var started = added.Count > 0;
    if (started)
    {
      // A photo no import held may be one the new job works on.
      free.Clear();
    }

    foreach (var (importId, read) in running)
    {
      if (!imports.TryGetValue(importId, out var import))
      {
        import = new RunningImport(importId);
        imports[importId] = import;
      }

      import.Jobs.RemoveAll(job => !read.Contains(job.JobId));
      import.Jobs.AddRange(added.Where(add => add.ImportId == importId).Select(add => add.Job));
    }

    foreach (var (_, job, seq, _) in done)
    {
      job.DoneSeen = Math.Max(job.DoneSeen, seq);
    }

    var merged = new List<string>();
    foreach (var (survivor, mergedIds) in merges)
    {
      foreach (var import in imports.Values)
      {
        foreach (var mergedId in mergedIds)
        {
          if (import.Held.Remove(mergedId, out var ids))
          {
            import.Photo(survivor).UnionWith(ids);
          }
        }
      }

      foreach (var id in mergedIds.Append(survivor))
      {
        if (free.Remove(id))
        {
          merged.Add(id);
        }
      }
    }

    foreach (var (import, photos) in again)
    {
      foreach (var photo in photos.Where(photo => !stillHeld[import].Contains(photo)))
      {
        if (!import.Held.Remove(photo, out var ids))
        {
          continue;
        }

        foreach (var id in ids)
        {
          if (Release(id))
          {
            released.Add(id);
          }
        }
      }
    }

    eventsSeen = imports.Count == 0 ? null : lastEvent;
    if (imports.Count == 0)
    {
      free.Clear();
    }
    else
    {
      free.UnionWith(released);
    }

    return new ImportHoldsChange(released, ended, started, merged);
  }

  /// <summary>
  /// Looks up the photos among these not looked up before (<see cref="Known"/>), at most <see cref="PhotosPerCheck"/>
  /// of them; false when some are left for a later look-up, until which they are not known.
  /// </summary>
  public bool Check(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var unknown = minnexItemIds.Where(minnexItemId => !Known(minnexItemId)).Distinct(StringComparer.Ordinal).Take(PhotosPerCheck + 1).ToArray();
    if (unknown.Length == 0)
    {
      return true;
    }

    var all = unknown.Length <= PhotosPerCheck;
    if (!all)
    {
      unknown = unknown[..PhotosPerCheck];
    }

    var found = imports.Values.Select(import => (Import: import, Held: HeldOf(connection, import.Jobs, unknown))).ToArray();
    foreach (var (import, pairs) in found)
    {
      foreach (var (asked, photo) in pairs)
      {
        if (import.Photo(photo).Add(asked))
        {
          held[asked] = held.GetValueOrDefault(asked) + 1;
        }
      }
    }

    free.UnionWith(unknown.Where(minnexItemId => !held.ContainsKey(minnexItemId)));
    return all;
  }

  /// <summary>Lets one import's hold of an id go; true when no import holds it any longer.</summary>
  private bool Release(string minnexItemId)
  {
    var holders = held.GetValueOrDefault(minnexItemId) - 1;
    if (holders > 0)
    {
      held[minnexItemId] = holders;
      return false;
    }

    held.Remove(minnexItemId);
    return true;
  }

  private static void Add(Dictionary<RunningImport, HashSet<string>> photos, RunningImport import, string photo)
  {
    if (!photos.TryGetValue(import, out var set))
    {
      set = new HashSet<string>(StringComparer.Ordinal);
      photos[import] = set;
    }

    set.Add(photo);
  }

  /// <summary>The ids named, with the photo each is now, that one of the jobs still works on (<see cref="HeldSql"/>).</summary>
  private static HashSet<(string Asked, string Photo)> HeldOf(SqliteConnection connection, IEnumerable<TrackedJob> jobs, IReadOnlyCollection<string> minnexItemIds)
  {
    var found = new HashSet<(string, string)>();
    using var command = connection.CreateCommand();
    command.CommandText = HeldSql;
    var ids = command.Parameters.Add("$ids", SqliteType.Text);
    var job = command.Parameters.Add("$job", SqliteType.Text);
    var steps = command.Parameters.Add("$steps", SqliteType.Text);
    foreach (var tracked in jobs)
    {
      job.Value = tracked.JobId;
      steps.Value = tracked.Steps;
      foreach (var chunk in minnexItemIds.Chunk(PhotosPerRead))
      {
        ids.Value = JsonSerializer.Serialize(chunk);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          found.Add((reader.GetString(0), reader.GetString(1)));
        }
      }
    }

    return found;
  }

  /// <summary>
  /// The unfinished jobs of imports, by the import they work for: an import's own job, and a rerun's, which goes on with
  /// its import.
  /// </summary>
  private static Dictionary<string, HashSet<string>> ReadRunning(SqliteConnection connection)
  {
    var running = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT j.id, i.id
        FROM jobs AS j
        JOIN jobs AS i ON i.id = CASE WHEN j.type = 'rerun' THEN j.source_job_id ELSE j.id END
        WHERE j.state IN {UnfinishedStates} AND i.type = 'import';
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var importId = reader.GetString(1);
      if (!running.TryGetValue(importId, out var jobIds))
      {
        jobIds = new HashSet<string>(StringComparer.Ordinal);
        running[importId] = jobIds;
      }

      jobIds.Add(reader.GetString(0));
    }

    return running;
  }

  /// <summary>The photo's own steps of a job, as the JSON array of their subtask ids.</summary>
  private static string ReadSteps(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, stage_id, execution_class FROM job_subtasks WHERE job_id = $job ORDER BY created_at, id;";
    command.Parameters.AddWithValue("$job", jobId);
    var steps = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (PipelineJobPlan.IsPhotoStep(new StageId(reader.GetString(1)), PipelineStateSerialization.DeserializeExecutionClass(reader.GetString(2))))
      {
        steps.Add(reader.GetString(0));
      }
    }

    return JsonSerializer.Serialize(steps);
  }

  private static long LastEvent(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MAX(id), 0) FROM minnex_item_events;";
    return (long)command.ExecuteScalar()!;
  }

  /// <summary>The photos merges after <paramref name="seen"/> up to <paramref name="last"/> gave the files of another.</summary>
  private static List<string> MergedInto(SqliteConnection connection, long seen, long last)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT DISTINCT minnex_item_id FROM minnex_item_events WHERE id > $seen AND id <= $last AND kind = $merged;";
    command.Parameters.AddWithValue("$seen", seen);
    command.Parameters.AddWithValue("$last", last);
    command.Parameters.AddWithValue("$merged", MinnexItemEventKinds.Merged);
    var survivors = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      survivors.Add(reader.GetString(0));
    }

    return survivors;
  }

  /// <summary>The ids merged into a photo.</summary>
  private static List<string> MergedIds(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The photo each id is now: itself, or the photo it was merged into.</summary>
  private static Dictionary<string, string> Resolve(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var photos = new Dictionary<string, string>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return photos;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value, COALESCE((SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = value), value) FROM json_each($ids);";
    var ids = command.Parameters.Add("$ids", SqliteType.Text);
    foreach (var chunk in minnexItemIds.Chunk(PhotosPerRead))
    {
      ids.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        photos[reader.GetString(0)] = reader.GetString(1);
      }
    }

    return photos;
  }

  private sealed class RunningImport(string importId)
  {
    public string ImportId { get; } = importId;

    /// <summary>The unfinished jobs that work for the import: its own, and those of its reruns.</summary>
    public List<TrackedJob> Jobs { get; } = new();

    /// <summary>The photos held, each with the ids follow-ups named it by.</summary>
    public Dictionary<string, HashSet<string>> Held { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Photo(string photo)
    {
      if (!Held.TryGetValue(photo, out var ids))
      {
        ids = new HashSet<string>(StringComparer.Ordinal);
        Held[photo] = ids;
      }

      return ids;
    }
  }

  private sealed class TrackedJob(string jobId, string steps, long doneSeen)
  {
    public string JobId { get; } = jobId;

    /// <summary>The photo's own steps of the job, as a JSON array of their subtask ids.</summary>
    public string Steps { get; } = steps;

    /// <summary>The last item done in the job that a read saw (<see cref="ImportPhotoItems"/>).</summary>
    public long DoneSeen { get; set; } = doneSeen;
  }
}
