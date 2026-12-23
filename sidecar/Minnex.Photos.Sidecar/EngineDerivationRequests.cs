using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Derivations the engine itself asks for, not a user intent change: a copy sweep that gave a
/// minnex item another shown revision asks for the item's pixel products again; new file-name time
/// evidence or changed camera rules ask for capture times and capture profiles again; tag vectors
/// that became ready after items were read ask for their readings again; the time-zone outlines,
/// once loaded, ask for the capture times of items fused without them; a changed day of the
/// location history asks for the places of the photos around it again. The derivation
/// dispatcher takes the pending requests on its next pass and runs each derivation's registered
/// stages as one enrichment job seeded with the minnex items, as it does for user intent.
/// </summary>
/// <remarks>
/// Every request carries its <see cref="EngineReason"/>, and requests of one derivation and reason gather into one
/// job. A request about the whole library (<see cref="SaveForLibrary"/>) names no minnex item: its job is seeded with
/// one that stands for them all and says it is about the whole library, so the stages that work over the library (the
/// days, trips and people) read every item. A request is one row of <c>engine_requests</c> (an empty list of ids for
/// the whole library), written before it is pending, so none is lost when the engine stops: the rows still waiting are
/// pending again at the next start (<see cref="Restore"/>), and a row stays with the job that runs it until the job
/// ended. A stage asks inside its own commit (<see cref="Save"/>), so the request is durable with the stage's writes
/// and never takes a write turn of its own.
/// </remarks>
internal sealed class EngineDerivationRequests
{
  public static LibrarySchemaPart SchemaPart { get; } = new("engine_requests", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS engine_requests (
        request_id TEXT PRIMARY KEY,
        derivation TEXT NOT NULL,
        reason TEXT NOT NULL CHECK (json_valid(reason)),                  -- Why the engine asked (EngineReason)
        minnex_item_ids TEXT NOT NULL CHECK (json_valid(minnex_item_ids)),
        created_at TEXT NOT NULL,
        job_id TEXT                                                       -- The job that runs it; null while it waits
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_engine_requests_job ON engine_requests(job_id);",
  });

  /// <summary>The derivation that makes a minnex item's pixel products again (see <see cref="IntentDerivationRoutes"/>).</summary>
  public const string PixelProducts = "pixel_products";

  /// <summary>
  /// The derivation that resolves a minnex item's capture time again, and what follows it, when
  /// the file-name time evidence its resolution used has changed (<see cref="FileNameTimeStore"/>).
  /// </summary>
  public const string FileNameTimes = "file_name_times";

  /// <summary>The derivation that classifies a minnex item's capture profile again after its rules changed (<see cref="CameraQuirks"/>).</summary>
  public const string CaptureProfile = "capture_profile";

  /// <summary>The derivation that reads a minnex item's image again to add the tags it was read without (<see cref="ReadImageStageExecutor"/>).</summary>
  public const string ImageTags = "image_tags";

  /// <summary>The derivation that puts a small step of photos through recognize_meal (<see cref="MealBackfill"/>).</summary>
  public const string Meals = "meals";

  /// <summary>
  /// The derivation that reads a minnex item's keywords and tags again after their rules changed
  /// (<see cref="ReadImageStageExecutor.StageVersion"/>), with the sensitivity and pick scores that read them.
  /// </summary>
  public const string ImageReadings = "image_readings";

  /// <summary>
  /// The derivation that reads a minnex item's face attributes again after the face attribute reader upgraded
  /// (<see cref="ReadFacesStageExecutor.AttributesRuleVersion"/>).
  /// </summary>
  public const string FaceAttributes = "face_attributes";

  /// <summary>
  /// The derivation that works out again the stacks, places, days, trips and people that held minnex items an undone
  /// import took out (<see cref="ImportUndo"/>), for the items that remain.
  /// </summary>
  public const string ImportUndone = "import_undone";

  /// <summary>
  /// The derivation that merges again the days of the timeline that workouts or location histories an undone import
  /// read had touched, and links, places, sums up and finds the trips of the photos around them again
  /// (<see cref="ImportUndoTracks"/>).
  /// </summary>
  public const string TracksUndone = "tracks_undone";

  /// <summary>
  /// The derivation that makes the days and trips of minnex items again after the rules they were made by changed
  /// (<see cref="Stories.StoryRules"/>).
  /// </summary>
  public const string StoryRules = "story_rules";

  /// <summary>
  /// The derivation that reads a minnex item's capture time in the time zone of its place, and what follows the
  /// item's time, for items fused before the zone outlines loaded (<see cref="CaptureTimeZones"/>).
  /// </summary>
  public const string TimeZone = "time_zone";

  /// <summary>
  /// The derivation that places a minnex item without a position of its own again, and what follows its place, when
  /// the location history of its moment changed (<see cref="Stories.MergeTimelineStageExecutor"/>).
  /// </summary>
  public const string TimelinePlaces = "timeline_places";

  /// <summary>
  /// The derivation that names a minnex item's place again, and the day captions and trips that follow its name, after
  /// the naming rules or the geodata changed (<see cref="PlaceNamer.RulesVersion"/>).
  /// </summary>
  public const string PlaceNames = "place_names";

  /// <summary>
  /// The derivation that names the place of a minnex item that the photos around it placed again, and the weather
  /// and day captions that follow its place (<see cref="PlaceInTimeStageExecutor"/>). It never places the item
  /// again itself, so placing the photos around a change never goes round in circles.
  /// </summary>
  public const string NeighbourPlaces = "neighbour_places";

  /// <summary>
  /// The derivation that makes the days and trips of the photos people are in again after a change about the
  /// people themselves (merging two records of one person), once the change has been applied.
  /// </summary>
  public const string PeopleStories = "people_stories";

  /// <summary>
  /// The derivation that makes the days of a person's dates again after they were hidden or shown: everything else
  /// about them is left out or told when a page is read.
  /// </summary>
  public const string HiddenPersonDays = "hidden_person_days";

  /// <summary>
  /// The derivation that makes the days and trips of minnex items again when they were made from items that were
  /// not whole yet (an import that stopped before it fused them) or from items merged away (<see cref="FusionStore"/>).
  /// </summary>
  public const string DaysAndTrips = "days_and_trips";

  /// <summary>
  /// The derivation that makes the days and trips around workouts again after a workout import changed them: a trip
  /// lists the workouts of its days, and a day's caption the workouts of its photos (<see cref="Stories.MergeWorkoutsStageExecutor"/>).
  /// </summary>
  public const string WorkoutStories = "workout_stories";

  /// <summary>
  /// The derivation that folds minnex items into the stacks above bursts again after the rules those stacks were made
  /// by changed, or when the library was made before them (<see cref="StackLevelRules"/>).
  /// </summary>
  public const string StackLevels = "stack_levels";

  /// <summary>
  /// The derivation that recomputes pick scores and then refreshes burst/moment/look-alike/scene covers in sequence
  /// after the pick-score formula version changes (<see cref="PickScoreDerivation.RequestStale"/>).
  /// </summary>
  public const string PickScoresRefresh = "pick_scores_refresh";

  /// <summary>
  /// The derivation that finds the copies of a minnex item's files again after the rules copies are found by changed,
  /// and what follows: the time it takes from its files, its stacks, places, weather, days, trips and people
  /// (<see cref="CopyRules"/>).
  /// </summary>
  public const string CopyRules = "copy_rules";

  /// <summary>
  /// The derivation that gives a minnex item the time of its files again after the rules that choose it changed, when
  /// the time now comes from another file or from none, and what follows its time (<see cref="Sidecar.CopyRules"/>).
  /// </summary>
  public const string CopyTimes = "copy_times";

  /// <summary>
  /// The derivation that fuses a minnex item again whose time the changed time rules keep, so its provenance records
  /// the rules it was chosen by (<see cref="Sidecar.CopyRules"/>).
  /// </summary>
  public const string CopyTimeRules = "copy_time_rules";

  /// <summary>
  /// The derivation that merges a minnex item again after the path of one of its files changed, so its file name and
  /// folder follow the path.
  /// </summary>
  public const string ItemFolders = "item_folders";

  /// <summary>
  /// The derivation that merges a minnex item again whose shown file the rules that choose it changed, and what follows its
  /// values; a photo that shows another file then has its pixel products made again (<see cref="ShownFileRules"/>).
  /// </summary>
  public const string ShownFiles = "shown_files";

  /// <summary>
  /// The derivation after the faces found on other files of a photo folded into the faces of the file it shows
  /// (<see cref="IntentCarry.FoldCopyFaces"/>): the face matching reads the photo's faces again, so the faces that went
  /// leave the learning state, then the owners, suggestions, unknown groups and twins are learnt again.
  /// </summary>
  public const string FoldedFaces = "folded_faces";

  /// <summary>
  /// The derivation that stores the previews of a library made before as paths relative to the library folder, so the
  /// library can be moved (<see cref="LibraryPathRules"/>). It reads every preview of the library, so one minnex item
  /// seeds it.
  /// </summary>
  public const string LibraryPaths = "library_paths";

  /// <summary>
  /// The derivation that makes the previews of a minnex item again when their files are gone, for example after the OS
  /// emptied the cache folder (<see cref="MissingPreviews"/>).
  /// </summary>
  public const string Previews = "previews";

  /// <summary>
  /// The derivation that runs the sensitivity check for photos it did not check (their classifier was not installed,
  /// or it failed), and for photos it checked while the detector was not installed; the engine asks for it by itself
  /// (<see cref="UncheckedPhotos"/>).
  /// </summary>
  public const string SensitivityCheck = "sensitivity_check";

  private readonly string? databasePath;
  private readonly object gate = new();
  private readonly Dictionary<string, Pending> pending = new(StringComparer.Ordinal);

  // The minnex items that became pending since the last TakeFresh.
  private List<string> fresh = new();

  /// <param name="databasePath">The library the requests are kept in; without one they are kept in memory only.</param>
  public EngineDerivationRequests(string? databasePath = null)
  {
    this.databasePath = databasePath;
  }

  /// <summary>Raised after a request added a minnex item that was not pending yet.</summary>
  public event Action? Requested;

  /// <summary>
  /// Which minnex items of a request still need its derivation when its job is about to be made, by the derivation and
  /// the reason: a request waits while another job has its items, and that job may have done the work it asks for.
  /// The items left out are settled without a job. Without a check every item is needed.
  /// </summary>
  public Func<string, EngineReason, IReadOnlyList<string>, IReadOnlyList<string>>? StillNeeded { get; set; }

  /// <summary>
  /// Asks for one derivation of the given minnex items, for a reason. Items already pending for it and the same reason
  /// are asked for once. The request is written to the library first, in a write turn of its own, so it must not be
  /// made while the caller holds a write turn: a stage commit uses <see cref="Save"/>.
  /// </summary>
  public void Request(string derivation, IEnumerable<string> minnexItemIds, EngineReason reason)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(derivation);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    ArgumentNullException.ThrowIfNull(reason);
    var ids = Ids(minnexItemIds);
    if (ids.Count == 0)
    {
      return;
    }

    lock (gate)
    {
      // Items already pending for the reason are held by the rows that asked for them first (a check at every start
      // asks again for what still waits); the reason takes in the new ids it names.
      if (pending.TryGetValue(Key(derivation, reason), out var entry) && ids.All(entry.Names))
      {
        entry.Reason = entry.Reason.Merge(reason);
        return;
      }
    }

    var id = NewId();
    if (databasePath is not null)
    {
      Write(command => Insert(command, id, derivation, reason, ids));
    }

    Add(id, derivation, ids, reason, null);
  }

  /// <summary>
  /// Writes a request with the caller's command, inside the caller's transaction (a stage commit, a version check
  /// that writes its version stamp in the same transaction, or the dispatcher's write that ends a change's runs), and
  /// returns what makes it pending: the caller runs it once the transaction committed, and never when it rolled back.
  /// </summary>
  /// <param name="workId">The work the request goes on with, such as the change whose job asked for it.</param>
  /// <param name="askingJobId">
  /// The job whose stage asks, batch by batch over a pass of many photos (the weather of every photo): the requests of
  /// the same derivation and reason gather while it runs (<see cref="AskingJobs"/>), so they make one job after it.
  /// </param>
  public Action Save(SqliteCommand command, string derivation, IEnumerable<string> minnexItemIds, EngineReason reason, string? workId = null, string? askingJobId = null)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(derivation);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    ArgumentNullException.ThrowIfNull(reason);
    var ids = Ids(minnexItemIds);
    if (ids.Count == 0)
    {
      return () => { };
    }

    var id = NewId();
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    using (var insert = connection.CreateCommand())
    {
      insert.Transaction = command.Transaction;
      Insert(insert, id, derivation, reason, ids);
    }

    return () => Add(id, derivation, ids, reason, workId, askingJobId);
  }

  /// <summary>
  /// Writes a request about the whole library with the caller's command, as <see cref="Save"/> does, for work over
  /// the library that no minnex item in particular needs (the days, trips and people after an undone import took out
  /// the photos that held them).
  /// </summary>
  public Action SaveForLibrary(SqliteCommand command, string derivation, EngineReason reason)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(derivation);
    ArgumentNullException.ThrowIfNull(reason);
    var id = NewId();
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    using (var insert = connection.CreateCommand())
    {
      insert.Transaction = command.Transaction;
      Insert(insert, id, derivation, reason, Array.Empty<string>());
    }

    return () => Add(id, derivation, Array.Empty<string>(), reason, null);
  }

  /// <summary>
  /// Reads the requests the library keeps once, at the dispatcher's start: those still waiting are pending again, and
  /// those a job took are returned with the key of their derivation and reason, so the dispatcher follows their jobs to
  /// the end and gathers later requests of the same key until those jobs ended.
  /// </summary>
  public IReadOnlyList<(string JobId, string Key, EngineReason Reason, IReadOnlyList<string> MinnexItemIds)> Restore()
  {
    var taken = new List<(string, string, EngineReason, IReadOnlyList<string>)>();
    if (databasePath is null)
    {
      return taken;
    }

    var waiting = new List<(string Id, string Derivation, EngineReason Reason, IReadOnlyList<string> Ids)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT request_id, derivation, reason, minnex_item_ids, job_id FROM engine_requests ORDER BY created_at, request_id;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var reason = EngineReason.FromJson(JsonNode.Parse(reader.GetString(2))!.AsObject());
        var ids = JsonSerializer.Deserialize<string[]>(reader.GetString(3)) ?? Array.Empty<string>();
        if (reader.IsDBNull(4))
        {
          waiting.Add((reader.GetString(0), reader.GetString(1), reason, ids));
        }
        else
        {
          taken.Add((reader.GetString(4), Key(reader.GetString(1), reason), reason, ids));
        }
      }
    }

    foreach (var (id, derivation, reason, ids) in waiting)
    {
      bool known;
      lock (gate)
      {
        known = pending.Values.Any(entry => entry.RowIds.Contains(id));
      }

      if (!known)
      {
        Add(id, derivation, ids, reason, null);
      }
    }

    return taken;
  }

  /// <summary>
  /// Takes the pending requests, each derivation and reason with its minnex items. The items
  /// <paramref name="held"/> names stay pending for a later pass.
  /// </summary>
  public IReadOnlyList<EngineRequestBatch> Take(Func<string, bool> held) => Take(held, _ => true, _ => false);

  /// <summary>
  /// Takes the pending requests that <paramref name="due"/> lets through (by their key: the derivation and the
  /// reason's key), each with its minnex items; the others keep gathering items for a later pass, and those waiting
  /// for a stage stay waiting. The items <paramref name="held"/> names stay pending too, and those
  /// <paramref name="parked"/> names are set aside: no pass looks at them again until <see cref="Unpark"/> brings them
  /// back. A taken request is settled (<see cref="Settle"/>) or given back (<see cref="Return"/>) in the same pass.
  /// </summary>
  public IReadOnlyList<EngineRequestBatch> Take(Func<string, bool> held, Func<string, bool> due, Func<string, bool> parked)
  {
    ArgumentNullException.ThrowIfNull(held);
    ArgumentNullException.ThrowIfNull(due);
    ArgumentNullException.ThrowIfNull(parked);
    var taken = new List<EngineRequestBatch>();
    lock (gate)
    {
      foreach (var (key, entry) in pending.ToArray())
      {
        if (entry.Waiting is not null || !due(key))
        {
          continue;
        }

        var setAside = entry.Items.Where(parked).ToArray();
        entry.Items.ExceptWith(setAside);
        entry.Parked.UnionWith(setAside);
        var ready = entry.Items.Where(id => !held(id)).Order(StringComparer.Ordinal).ToArray();
        if (ready.Length == 0 && !entry.WholeLibrary)
        {
          continue;
        }

        entry.Items.ExceptWith(ready);
        entry.AskingJobs.Clear();
        taken.Add(new EngineRequestBatch(key, entry.Derivation, entry.Reason, entry.WorkId, ready, entry.RowIds.ToArray(), entry.Items.Concat(entry.Parked).ToArray(), entry.WholeLibrary));
        entry.WholeLibrary = false;
        if (entry.Items.Count == 0 && entry.Parked.Count == 0)
        {
          pending.Remove(key);
        }
        else
        {
          // The counts go with the items taken; the items left count again once they are taken.
          entry.Reason = entry.Reason with { Items = null, Workouts = null };
        }
      }
    }

    return taken;
  }

  /// <summary>
  /// Settles a taken request in one write: its rows go with the job that runs it (or are done, without a job), and
  /// the items it left pending, with <paramref name="keep"/>, are a new waiting row.
  /// </summary>
  public void Settle(EngineRequestBatch batch, string? jobId, IReadOnlyCollection<string> keep)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(keep);
    var again = Ids(batch.Held.Concat(keep));
    var reason = batch.Reason with { Items = null, Workouts = null };
    var row = again.Count > 0 ? NewId() : null;
    if (databasePath is not null)
    {
      Write(command =>
      {
        command.CommandText = jobId is null
            ? "DELETE FROM engine_requests WHERE request_id IN (SELECT value FROM json_each($ids));"
            : "UPDATE engine_requests SET job_id = $job WHERE request_id IN (SELECT value FROM json_each($ids));";
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(batch.RowIds));
        command.Parameters.AddWithValue("$job", (object?)jobId ?? DBNull.Value);
        command.ExecuteNonQuery();
        if (row is not null)
        {
          command.Parameters.Clear();
          Insert(command, row, batch.Derivation, reason, again);
        }
      });
    }

    lock (gate)
    {
      if (!pending.TryGetValue(batch.Key, out var entry))
      {
        if (row is null)
        {
          return;
        }

        entry = new Pending(batch.Key, batch.Derivation, reason, batch.WorkId);
        pending[batch.Key] = entry;
      }

      entry.RowIds.ExceptWith(batch.RowIds);
      if (row is not null)
      {
        entry.RowIds.Add(row);
        entry.Items.UnionWith(keep);
      }
    }
  }

  /// <summary>
  /// Gives a taken request back with its rows unchanged: the library was busy (it is taken again on a later pass), or
  /// its job could not be made (it waits, <paramref name="waiting"/>, until the engine starts again).
  /// </summary>
  public void Return(EngineRequestBatch batch, EngineRequestWaiting? waiting = null)
  {
    ArgumentNullException.ThrowIfNull(batch);
    lock (gate)
    {
      if (pending.TryGetValue(batch.Key, out var entry))
      {
        entry.Reason = entry.Reason.Merge(batch.Reason);
        entry.WorkId ??= batch.WorkId;
      }
      else
      {
        entry = new Pending(batch.Key, batch.Derivation, batch.Reason, batch.WorkId);
        pending[batch.Key] = entry;
      }

      entry.Items.UnionWith(batch.MinnexItemIds);
      entry.RowIds.UnionWith(batch.RowIds);
      entry.WholeLibrary |= batch.WholeLibrary;
      entry.Waiting = waiting ?? entry.Waiting;
    }
  }

  /// <summary>
  /// Marks the pending requests of a derivation as waiting for stages that are not available here (a model or a tool
  /// that is missing), or no longer waiting with null. A waiting request stays pending and is taken once its stages
  /// are available; a request whose job could not be made keeps waiting.
  /// </summary>
  public void Wait(string derivation, IReadOnlyList<string>? stageIds)
  {
    lock (gate)
    {
      foreach (var entry in pending.Values.Where(entry => entry.Derivation == derivation && entry.Waiting is not { Code: not null }))
      {
        entry.Waiting = stageIds is { Count: > 0 } ? new EngineRequestWaiting(stageIds, null) : null;
      }
    }
  }

  /// <summary>Gives each pending request without a work the one <paramref name="workOf"/> names for its reason.</summary>
  public void AssignWorks(Func<EngineReason, string> workOf)
  {
    ArgumentNullException.ThrowIfNull(workOf);
    lock (gate)
    {
      foreach (var entry in pending.Values.Where(entry => entry.WorkId is null))
      {
        entry.WorkId = workOf(entry.Reason);
      }
    }
  }

  /// <summary>The pending requests as the work they wait to become, for the Activity's read of the work.</summary>
  public IReadOnlyList<EngineRequestPending> Snapshot()
  {
    lock (gate)
    {
      return pending.Values.Select(entry => new EngineRequestPending(entry.Derivation, entry.Reason, entry.WorkId, entry.Items.Count + entry.Parked.Count, entry.Waiting, entry.WholeLibrary)).ToArray();
    }
  }

  /// <summary>The derivations with requests pending, waiting ones included.</summary>
  public IReadOnlyList<string> PendingDerivations
  {
    get
    {
      lock (gate)
      {
        return pending.Values.Select(entry => entry.Derivation).Distinct(StringComparer.Ordinal).ToArray();
      }
    }
  }

  /// <summary>
  /// The jobs still asking for the pending requests of each key that waits for a pass: the requests a running job's
  /// stage asks for in many batches (<see cref="Save"/>). Those of a request taken for a job, or kept from before the
  /// engine started, are forgotten.
  /// </summary>
  public IReadOnlyDictionary<string, IReadOnlyList<string>> AskingJobs()
  {
    lock (gate)
    {
      return pending.Values
          .Where(entry => entry.Waiting is null && entry.AskingJobs.Count > 0)
          .ToDictionary(entry => entry.Key, entry => (IReadOnlyList<string>)entry.AskingJobs.ToArray(), StringComparer.Ordinal);
    }
  }

  /// <summary>The keys of the requests that wait for a pass (not for a stage).</summary>
  public IReadOnlyList<string> PendingKeys
  {
    get
    {
      lock (gate)
      {
        return pending.Values.Where(entry => entry.Waiting is null).Select(entry => entry.Key).ToArray();
      }
    }
  }

  /// <summary>The minnex items the pending requests name that are not set aside (<see cref="Take(Func{string, bool}, Func{string, bool}, Func{string, bool})"/>), each once.</summary>
  public IReadOnlyList<string> PendingItems()
  {
    lock (gate)
    {
      return pending.Values.SelectMany(entry => entry.Items).Distinct(StringComparer.Ordinal).ToArray();
    }
  }

  /// <summary>The minnex items that became pending since the last call, each once.</summary>
  public IReadOnlyList<string> TakeFresh()
  {
    lock (gate)
    {
      var taken = fresh;
      fresh = new List<string>();
      return taken;
    }
  }

  /// <summary>Brings the set-aside minnex items among these back, so the next pass looks at them again.</summary>
  public void Unpark(IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    if (minnexItemIds.Count == 0)
    {
      return;
    }

    lock (gate)
    {
      foreach (var entry in pending.Values.Where(entry => entry.Parked.Count > 0))
      {
        foreach (var id in minnexItemIds)
        {
          if (entry.Parked.Remove(id))
          {
            entry.Items.Add(id);
          }
        }
      }
    }
  }

  /// <summary>The keys of the pending requests that name one of these minnex items.</summary>
  public IReadOnlySet<string> KeysNaming(IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var keys = new HashSet<string>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return keys;
    }

    lock (gate)
    {
      foreach (var entry in pending.Values.Where(entry => minnexItemIds.Any(entry.Names)))
      {
        keys.Add(entry.Key);
      }
    }

    return keys;
  }

  /// <summary>Whether a request waits for a pass; one that waits for a stage does not.</summary>
  public bool AnyPending
  {
    get
    {
      lock (gate)
      {
        return pending.Values.Any(entry => entry.Waiting is null);
      }
    }
  }

  private static string Key(string derivation, EngineReason reason) => derivation + "\n" + reason.Key;

  private void Add(string rowId, string derivation, IReadOnlyCollection<string> ids, EngineReason reason, string? workId, string? askingJobId = null)
  {
    var key = Key(derivation, reason);
    var added = false;
    lock (gate)
    {
      if (pending.TryGetValue(key, out var entry))
      {
        entry.Reason = entry.Reason.Merge(reason);
        entry.WorkId ??= workId;
      }
      else
      {
        entry = new Pending(key, derivation, reason, workId);
        pending[key] = entry;
      }

      entry.RowIds.Add(rowId);
      if (askingJobId is not null)
      {
        entry.AskingJobs.Add(askingJobId);
      }

      foreach (var id in ids)
      {
        if (!entry.Parked.Contains(id) && entry.Items.Add(id))
        {
          added = true;
          fresh.Add(id);
        }
      }

      // A row that names no minnex item is about the whole library.
      if (ids.Count == 0 && !entry.WholeLibrary)
      {
        entry.WholeLibrary = true;
        added = true;
      }
    }

    if (added)
    {
      Requested?.Invoke();
    }
  }

  private void Write(Action<SqliteCommand> write)
  {
    using var connection = PipelineSqlite.OpenInteractiveWriter(databasePath!);
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath!, WriteTurnPriority.Interactive))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      write(command);
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath!);
    }

    PipelineSqlite.CheckpointInBackgroundIfDue(databasePath!);
  }

  private static void Insert(SqliteCommand command, string id, string derivation, EngineReason reason, IReadOnlyCollection<string> ids)
  {
    command.CommandText = """
        INSERT INTO engine_requests (request_id, derivation, reason, minnex_item_ids, created_at, job_id)
        VALUES ($id, $derivation, $reason, $ids, $now, NULL);
        """;
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$derivation", derivation);
    command.Parameters.AddWithValue("$reason", reason.ToJson().ToJsonString());
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
    command.ExecuteNonQuery();
  }

  private static IReadOnlyList<string> Ids(IEnumerable<string> minnexItemIds) => minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();

  private static string NewId() => $"request_{Guid.CreateVersion7():N}";

  /// <summary>The pending requests of one derivation and one reason, with the rows that hold them.</summary>
  private sealed class Pending(string key, string derivation, EngineReason reason, string? workId)
  {
    public string Key { get; } = key;

    public string Derivation { get; } = derivation;

    public EngineReason Reason { get; set; } = reason;

    public string? WorkId { get; set; } = workId;

    public HashSet<string> Items { get; } = new(StringComparer.Ordinal);

    /// <summary>Items set aside until they are brought back (<see cref="Unpark"/>): no pass looks at them meanwhile.</summary>
    public HashSet<string> Parked { get; } = new(StringComparer.Ordinal);

    public HashSet<string> RowIds { get; } = new(StringComparer.Ordinal);

    /// <summary>The jobs whose stages asked for the requests while they ran (<see cref="Save"/>).</summary>
    public HashSet<string> AskingJobs { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether a request of them is about the whole library (<see cref="SaveForLibrary"/>).</summary>
    public bool WholeLibrary { get; set; }

    public EngineRequestWaiting? Waiting { get; set; }

    /// <summary>Whether the requests name the minnex item, set aside or not.</summary>
    public bool Names(string minnexItemId) => Items.Contains(minnexItemId) || Parked.Contains(minnexItemId);
  }
}

/// <summary>
/// Requests taken for a job: their minnex items, the rows that hold them, the items of those rows left pending
/// (<paramref name="Held"/>), which a job still works on, and whether one of them is about the whole library.
/// </summary>
internal sealed record EngineRequestBatch(string Key, string Derivation, EngineReason Reason, string? WorkId, IReadOnlyList<string> MinnexItemIds, IReadOnlyList<string> RowIds, IReadOnlyList<string> Held, bool WholeLibrary);

/// <summary>What pending requests wait for: stages not available here, or the code of why their job could not be made.</summary>
internal sealed record EngineRequestWaiting(IReadOnlyList<string> StageIds, string? Code);

/// <summary>
/// Requests of one derivation and reason that wait for their job: for <paramref name="Items"/> minnex items, and for the
/// whole library when one of them is about it.
/// </summary>
internal sealed record EngineRequestPending(string Derivation, EngineReason Reason, string? WorkId, int Items, EngineRequestWaiting? Waiting, bool WholeLibrary);
