using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One discovered file of an import job, as the digest parts see it.</summary>
/// <param name="Year">The capture year <c>YYYY</c> of its resolved time, or <c>none</c>.</param>
/// <param name="Previewed">True once its thumbnails were made in this job.</param>
/// <param name="Month">The capture month <c>YYYY-MM</c> when its time is known to the month or better, else null.</param>
/// <param name="Day">The capture day <c>YYYY-MM-DD</c> when its time is known to the day, else null.</param>
internal sealed record ImportDigestItem(string DiscoveredFileId, string FileCopyId, string RevisionId, string MinnexItemId, string Year, bool Previewed, string? Month = null, string? Day = null);

/// <summary>What a digest part reads and where it writes: the job's items that were read, and the digest built so far.</summary>
/// <param name="NeverArriving">
/// The minnex items of the job (as the job knows them and as they are now) that never reach the Incoming view: deleted,
/// flagged, out of sight or showing a hidden person. A part counts nothing of them but how many were set aside.
/// </param>
/// <param name="IdsPerRead">How many of the job's minnex items one statement of a part reads at most.</param>
internal sealed record ImportDigestContext(
    SqliteConnection? Connection,
    string JobId,
    IReadOnlyList<ImportDigestItem> Items,
    JsonObject Digest,
    IReadOnlySet<string>? NeverArriving = null,
    int IdsPerRead = ImportDigestItems.IdsPerRead,
    string? DatabasePath = null)
{
  /// <summary>Whether a minnex item of the job reaches the Incoming view, or still may.</summary>
  public bool Arrives(string minnexItemId) => NeverArriving?.Contains(minnexItemId) != true;

  /// <summary>Runs one bounded read on a fresh short-lived read connection when <see cref="DatabasePath"/> is set, else on <see cref="Connection"/>.</summary>
  public void Read(Action<SqliteConnection> action)
  {
    ArgumentNullException.ThrowIfNull(action);
    if (DatabasePath is not null)
    {
      using var owned = PipelineSqlite.OpenRead(DatabasePath);
      action(owned);
      return;
    }

    action(Connection ?? throw new InvalidOperationException("ImportDigestContext requires a DatabasePath or Connection."));
  }

  /// <summary>Runs one bounded read and returns its result on a fresh short-lived read connection when <see cref="DatabasePath"/> is set, else on <see cref="Connection"/>.</summary>
  public T Read<T>(Func<SqliteConnection, T> action)
  {
    ArgumentNullException.ThrowIfNull(action);
    if (DatabasePath is not null)
    {
      using var owned = PipelineSqlite.OpenRead(DatabasePath);
      return action(owned);
    }

    return action(Connection ?? throw new InvalidOperationException("ImportDigestContext requires a DatabasePath or Connection."));
  }
}

/// <summary>
/// One feature's fields of an import job's digest (14-incoming-and-import 4.1): the AI reading
/// (analyzed, contentTypes, flagged, keywords), grouping (tiles, settled, copiesOfLibrary,
/// copiesWithinImport), places (withPosition is the digest's own; placed, placeDone, places,
/// placeCount, countries, and the towns of each year under <c>years</c>) and faces. A part adds
/// its fields to <see cref="ImportDigestContext.Digest"/> from its own tables.
/// </summary>
internal interface IImportDigestPart
{
  void Fill(ImportDigestContext context, CancellationToken cancellationToken);
}

/// <summary>
/// The import digest and arrival feed of the Incoming view (engine contract 1.28, 3.2
/// <c>jobs.tallies</c> and <c>jobs.arrivals</c>). The counts come from the engine's subtask
/// counters, the job's item rows and the resolved values of the job's revisions; a feature's own
/// fields come from its <see cref="IImportDigestPart"/>. Read rates are measured over the last
/// 20 seconds of reads, never reaching back before the job started. A digest is recomputed at
/// most every four times the time the last one took, so polling a large import stays cheap. With
/// background refresh, a read after the first gets the last digest at once while the next one is
/// worked out behind it, so a poll never waits for the digest's queries.
/// </summary>
internal sealed class ImportDigestService
{
  public const int TopDevices = 14;

  /// <summary>
  /// The most months or days the digest tells: the Incoming view shows an import by its months or days only while
  /// they fit on a screen, and by its years after that.
  /// </summary>
  public const int MostPeriods = 120;

  private const int MonthLength = 7;
  private const int DayLength = 10;
  public const int TopNames = 12;
  private const int MaxNotMediaItems = 50;
  private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(20);

  /// <summary>
  /// How many imports' digests are kept. A page asks for a dozen or so at a time, and an import also starts jobs of
  /// its own for workouts and location histories, so there is room to spare.
  /// </summary>
  private const int MostKept = 32;

  /// <summary>The shortest time a running import's digest is kept before it is worked out again, whatever the last one cost.</summary>
  private static readonly TimeSpan RunningGap = TimeSpan.FromSeconds(3);

  /// <summary>The shortest time before the digest of an import that ended is worked out again after something moved.</summary>
  private static readonly TimeSpan SettledGap = TimeSpan.FromSeconds(60);

  /// <summary>How often the digest of an import that ended is worked out again while photos wait for their weather.</summary>
  private static readonly TimeSpan WeatherGap = TimeSpan.FromSeconds(60);

  /// <summary>
  /// How long the facts of an import that ended are kept after its digest was made: a burst of changes works the digest
  /// out again from them, and only an import nothing has moved in for this long lets them go.
  /// </summary>
  private static readonly TimeSpan FactsKeptFor = TimeSpan.FromMinutes(10);

  private readonly string databasePath;
  private readonly IReadOnlyList<IImportDigestPart> parts;
  private readonly IArrivalAssessments? assessments;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Func<string> baseUrl;
  private readonly object gate = new();
  private readonly Dictionary<string, JobState> jobs = new(StringComparer.Ordinal);
  private readonly HashSet<string> refreshing = new(StringComparer.Ordinal);
  private readonly bool refreshInBackground;
  private readonly Func<long> peopleVersion;

  /// <param name="baseUrl">The sidecar's loopback URL, for the thumbnail URLs of arrivals.</param>
  /// <param name="refreshInBackground">Serve the last digest and work out the next one behind it.</param>
  /// <param name="peopleVersion">
  /// The version of what the engine learned of the people in the library: it moves when faces are recognized or named
  /// without the user doing anything, which changes who an import found.
  /// </param>
  public ImportDigestService(
      string databasePath,
      IEnumerable<IImportDigestPart>? parts = null,
      IArrivalAssessments? assessments = null,
      Func<string>? baseUrl = null,
      Func<DateTimeOffset>? utcNow = null,
      bool refreshInBackground = false,
      Func<long>? peopleVersion = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.parts = parts?.ToArray() ?? Array.Empty<IImportDigestPart>();
    this.assessments = assessments;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.baseUrl = baseUrl ?? (() => string.Empty);
    this.refreshInBackground = refreshInBackground;
    this.peopleVersion = peopleVersion ?? (() => 0);
  }

  /// <summary><c>jobs.tallies</c>: the digest of one job, or null for an unknown job.</summary>
  public JsonObject? Tallies(string jobId, CancellationToken cancellationToken = default) =>
      Read(jobId, cancellationToken) is { } read ? WithLiveFields((JsonObject)read.Digest.DeepClone(), read.FailuresSkipped, read.Computing) : null;

  /// <summary>
  /// The digest of one job when it is not the version the caller already has, else null (also for an unknown job).
  /// The digest is refreshed as a plain read would, but an unchanged one is neither copied nor written out again.
  /// </summary>
  /// <param name="version">The version of the digest the job has now, or -1 for an unknown job.</param>
  public JsonObject? TalliesIfNewer(string jobId, long sinceVersion, out long version, CancellationToken cancellationToken = default)
  {
    var read = Read(jobId, cancellationToken);
    version = read?.Version ?? -1;
    return read is null || read.Version == sinceVersion ? null : WithLiveFields((JsonObject)read.Digest.DeepClone(), read.FailuresSkipped, read.Computing);
  }

  /// <summary>
  /// The digest of one job as text, ready to send, or null for an unknown job. The text of the digest is kept with it;
  /// what is read at every read (and <paramref name="extra"/>) is added in front of its closing brace.
  /// </summary>
  public string? TalliesJson(string jobId, JsonObject? extra = null, CancellationToken cancellationToken = default)
  {
    if (Read(jobId, cancellationToken) is not { } read)
    {
      return null;
    }

    var tail = new JsonObject
    {
      ["failuresSkipped"] = read.FailuresSkipped,
      ["computing"] = read.Computing,
    };
    foreach (var (key, value) in extra ?? [])
    {
      tail[key] = value?.DeepClone();
    }

    return string.Concat(read.Json.AsSpan(0, read.Json.Length - 1), ",", tail.ToJsonString().AsSpan(1));
  }

  /// <summary>
  /// What a list of imports needs of a digest: where the import stands and how many files it has in each state,
  /// without the years, devices, faces and places. Null for an unknown job.
  /// </summary>
  public JsonObject? Summary(string jobId, CancellationToken cancellationToken = default)
  {
    if (Read(jobId, cancellationToken) is not { } read)
    {
      return null;
    }

    var digest = read.Digest;
    var summary = new JsonObject
    {
      ["jobId"] = jobId,
      ["jobState"] = digest["jobState"]?.DeepClone(),
      ["phase"] = digest["phase"]?.DeepClone(),
      ["watchScan"] = digest["watchScan"]?.DeepClone() ?? false,
      ["sourceFolders"] = digest["sourceFolders"]?.DeepClone(),
      ["found"] = digest["found"]?.DeepClone(),
      ["read"] = digest["read"]?.DeepClone(),
      ["previewed"] = digest["previewed"]?.DeepClone(),
      ["failed"] = digest["failed"]?.DeepClone(),
      ["blocked"] = digest["blocked"]?.DeepClone(),
      ["stepsUnfinished"] = digest["stepsUnfinished"]?.DeepClone() ?? 0L,
      ["liveClips"] = digest["liveClips"]?.DeepClone(),
      ["photos"] = digest["photos"]?.DeepClone(),
      ["scan"] = new JsonObject { ["new"] = digest["scan"]?["new"]?.DeepClone(), ["inTheCloud"] = digest["scan"]?["inTheCloud"]?.DeepClone() },
      ["startedAt"] = digest["startedAt"]?.DeepClone(),
      ["importFinishedAt"] = digest["importFinishedAt"]?.DeepClone(),
      ["continuedBy"] = digest["continuedBy"]?.DeepClone(),
      ["resumedBy"] = digest["resumedBy"]?.DeepClone(),
      ["failuresSkipped"] = read.FailuresSkipped,
      ["weather"] = new JsonObject { ["waiting"] = digest["weather"]?["waiting"]?.DeepClone() ?? 0L },
      ["arrivalSeq"] = digest["arrivalSeq"]?.DeepClone(),
    };
    if (digest["speed"] is { } speed)
    {
      summary["speed"] = speed.DeepClone();
    }

    return summary;
  }

  /// <summary>The digest of one job as it stands, worked out first when none is kept, or null for an unknown job.</summary>
  private DigestRead? Read(string jobId, CancellationToken cancellationToken)
  {
    JobState state;
    lock (gate)
    {
      if (!jobs.TryGetValue(jobId, out state!))
      {
        // A new state is the newest read, so it is never the one that makes room for itself.
        state = new JobState { LastRead = utcNow() };
        jobs[jobId] = state;
        while (jobs.Count > MostKept)
        {
          jobs.Remove(jobs.Where(pair => !ReferenceEquals(pair.Value, state)).MinBy(pair => pair.Value.LastRead).Key);
        }
      }
    }

    lock (state)
    {
      var now = utcNow();
      state.LastRead = now;
      // After a restart the digest last made answers at once, and a new one is made behind it.
      if (state.Digest is null && refreshInBackground && !state.StoredRead)
      {
        state.StoredRead = true;
        if (ReadStored(jobId) is { } stored)
        {
          state.Digest = stored;
          state.Json = null;
          state.FreshUntil = DateTimeOffset.MinValue;
          state.Stamp = null;
          state.Version++;
        }
      }

      using var connection = PipelineSqlite.OpenRead(databasePath);
      // A resume or a try again that started or ended since the digest was made changes what the import is. With
      // background refresh, update those fields and answer at once while the digest is made again behind it.
      if (state.Digest is { } last && ContinuationOf(connection, jobId) is var continuation && continuation != (last["resumedBy"]?.GetValue<string>(), last["continuedBy"]?.GetValue<string>()))
      {
        if (refreshInBackground)
        {
          last["resumedBy"] = continuation.ResumedBy;
          last["continuedBy"] = continuation.ContinuedBy;
          state.Json = null;
          state.Version++;
          state.FreshUntil = DateTimeOffset.MinValue;
          state.Stamp = null;
        }
        else
        {
          state.Digest = null;
        }
      }

      // A digest made while the import ran is made again at once when the import ended, so it never says it still reads.
      // While it runs or is paused, the digest says the state it is in now, also before the digest is made again.
      var live = JobStateOf(connection, jobId);
      if (live is null)
      {
        return null;
      }

      if (state.Digest?["jobState"]?.GetValue<string>() is { } madeIn && madeIn != live)
      {
        if (!PipelineJobStateValues.IsTerminal(madeIn) && PipelineJobStateValues.IsTerminal(live))
        {
          if (refreshInBackground)
          {
            state.Digest!["jobState"] = live;
            state.Digest["phase"] = "finished";
            state.Json = null;
            state.Version++;
            state.FreshUntil = DateTimeOffset.MinValue;
            state.Stamp = null;
          }
          else
          {
            state.Digest = null;
          }
        }
        else if (!PipelineJobStateValues.IsTerminal(live))
        {
          state.Digest!["jobState"] = live;
          state.Json = null;
          state.Version++;
          state.FreshUntil = DateTimeOffset.MinValue;
        }
      }

      if (state.Digest is not null)
      {
        var fresh = IsFresh(state, now, connection, jobId);
        if (fresh)
        {
          LetGoOfIdleFacts(state, now);
        }

        if (!fresh && refreshInBackground && StartRefresh(jobId))
        {
          _ = Task.Run(() =>
          {
            using var _ = PipelineSqlite.BeginBackgroundScope();
            Refresh(jobId, state);
          });
        }

        if (fresh || refreshInBackground)
        {
          var computing = refreshInBackground && (!fresh || IsRefreshing(jobId));
          return ReadOf(state, connection, jobId, computing);
        }
      }

      if (state.Digest is null && refreshInBackground)
      {
        if (SynthesizeFastHeaderDigest(connection, jobId) is not { } fast)
        {
          return null;
        }

        if (StartRefresh(jobId))
        {
          _ = Task.Run(() =>
          {
            using var _ = PipelineSqlite.BeginBackgroundScope();
            Refresh(jobId, state);
          });
        }

        if (state.Version == 0)
        {
          state.Version = 1;
        }

        return new DigestRead(fast, fast.ToJsonString(), state.Version, ImportProblems.FailuresSkipped(connection, jobId), Computing: true);
      }
    }

    // The digest's queries run under the job's compute gate only, so reads of the last digest never wait for them.
    lock (state.ComputeGate)
    {
      if (ComputeAndKeep(jobId, state, cancellationToken) is null)
      {
        return null;
      }
    }

    lock (state)
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      return ReadOf(state, connection, jobId, computing: false);
    }
  }

  /// <summary>The digest a state keeps, with its text made once per version, and what is read afresh at every read.</summary>
  private static DigestRead ReadOf(JobState state, SqliteConnection connection, string jobId, bool computing)
  {
    var digest = state.Digest!;
    state.Json ??= digest.ToJsonString();
    return new DigestRead(digest, state.Json, state.Version, ImportProblems.FailuresSkipped(connection, jobId), computing);
  }

  private sealed record DigestRead(JsonObject Digest, string Json, long Version, bool FailuresSkipped, bool Computing);

  /// <summary>
  /// Synthesizes an immediate header-only import digest from <c>jobs</c>, <c>job_subtasks</c>, <c>job_source_folders</c>,
  /// <c>source_folders</c>, and <c>subtask_counts</c> so HTTP requests never block on a full digest compute.
  /// </summary>
  private static JsonObject? SynthesizeFastHeaderDigest(SqliteConnection connection, string jobId)
  {
    var job = ReadJob(connection, jobId);
    if (job is null)
    {
      return null;
    }

    var subtasks = new Dictionary<string, (string Id, string State, string? CompletedAt, long Total, long Completed, long Failed, long Blocked)>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT id, stage_id, state, completed_at, total_items, completed_items, failed_items, blocked_items
          FROM job_subtasks
          WHERE job_id = $jobId;
          """;
      command.Parameters.AddWithValue("$jobId", jobId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        subtasks[reader.GetString(1)] = (
            reader.GetString(0),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7));
      }
    }

    SubtaskRow? ToSubtaskRow(string stageId) =>
        subtasks.TryGetValue(stageId, out var row) ? new SubtaskRow(row.Id, row.State, row.CompletedAt) : null;

    var discovery = ToSubtaskRow(PipelineReferenceStages.DiscoveryStageId.Value);
    var extraction = job.EnabledStages.Contains(PipelineReferenceStages.MetadataExtractionStageId.Value)
        ? ToSubtaskRow(PipelineReferenceStages.MetadataExtractionStageId.Value)
        : null;
    var thumbnails = job.EnabledStages.Contains(PipelineReferenceStages.GenerateThumbnailsStageId.Value)
        ? ToSubtaskRow(PipelineReferenceStages.GenerateThumbnailsStageId.Value)
        : null;

    var scan = new Dictionary<string, long>(StringComparer.Ordinal);
    var skippedFilesByKind = new Dictionary<string, long>(StringComparer.Ordinal);
    var skippedBytesByKind = new Dictionary<string, long>(StringComparer.Ordinal);
    if (discovery is not null)
    {
      foreach (var count in SubtaskCounts.Read(connection, discovery.Id))
      {
        if (count.Label.Length == 0)
        {
          scan[count.Counter] = count.Total;
        }
        else if (count.Counter == "skipped_files")
        {
          skippedFilesByKind[count.Label] = count.Total;
        }
        else if (count.Counter == "skipped_bytes")
        {
          skippedBytesByKind[count.Label] = count.Total;
        }
      }
    }

    var found = scan.GetValueOrDefault("new") + scan.GetValueOrDefault("changed");
    if (found == 0 && subtasks.TryGetValue(PipelineReferenceStages.DiscoveryStageId.Value, out var discoveryCounts))
    {
      found = discoveryCounts.Completed;
    }

    var hasExtractionCounts = extraction is not null && subtasks.TryGetValue(PipelineReferenceStages.MetadataExtractionStageId.Value, out _);
    var extractionCounts = hasExtractionCounts ? subtasks[PipelineReferenceStages.MetadataExtractionStageId.Value] : default;
    var hasThumbnailCounts = thumbnails is not null && subtasks.TryGetValue(PipelineReferenceStages.GenerateThumbnailsStageId.Value, out _);
    var thumbnailCounts = hasThumbnailCounts ? subtasks[PipelineReferenceStages.GenerateThumbnailsStageId.Value] : default;

    long read = hasExtractionCounts ? extractionCounts.Completed + extractionCounts.Failed : 0L;
    long previewed = hasThumbnailCounts ? thumbnailCounts.Completed : 0L;
    long failed = (hasExtractionCounts ? extractionCounts.Failed : 0L) + (hasThumbnailCounts ? thumbnailCounts.Failed : 0L);
    long blocked = hasThumbnailCounts ? thumbnailCounts.Blocked : 0L;

    var perFileSubtasks = new[] { discovery, extraction, thumbnails }.Where(subtask => subtask is not null).ToArray();
    var importFinishedAt = job.ContinuedBy is null && perFileSubtasks.Length > 0 && perFileSubtasks.All(subtask => PipelineItemStore.IsTerminalSubtaskState(subtask!.State))
        ? perFileSubtasks.Select(subtask => subtask!.CompletedAt).Append(job.ResumeEndedAt).Max(StringComparer.Ordinal)
        : null;

    long skippedTotalFiles = 0;
    long skippedTotalBytes = 0;
    JsonObject? skippedFiles = null;
    if (discovery is not null)
    {
      var skippedKinds = new JsonArray();
      foreach (var kind in skippedFilesByKind
          .Select(pair => (Kind: pair.Key, Files: pair.Value, Bytes: skippedBytesByKind.GetValueOrDefault(pair.Key)))
          .OrderByDescending(entry => entry.Files)
          .ThenByDescending(entry => entry.Bytes)
          .ThenBy(entry => entry.Kind, StringComparer.Ordinal))
      {
        skippedTotalFiles += kind.Files;
        skippedTotalBytes += kind.Bytes;
        skippedKinds.Add((JsonNode?)new JsonObject
        {
          ["kind"] = kind.Kind,
          ["files"] = kind.Files,
          ["bytes"] = kind.Bytes,
        });
      }

      skippedFiles = new JsonObject
      {
        ["files"] = skippedTotalFiles,
        ["bytes"] = skippedTotalBytes,
        ["companionSidecars"] = scan.GetValueOrDefault("companion_sidecars"),
        ["trackFiles"] = scan.GetValueOrDefault("track_files"),
        ["notMedia"] = new JsonObject
        {
          ["count"] = scan.GetValueOrDefault("not_media_files"),
          ["bytes"] = scan.GetValueOrDefault("not_media_bytes"),
          ["items"] = new JsonArray(),
        },
        ["hiddenFiles"] = new JsonObject
        {
          ["count"] = scan.GetValueOrDefault("hidden_files"),
          ["bytes"] = scan.GetValueOrDefault("hidden_bytes"),
        },
        ["inSkippedFolders"] = scan.GetValueOrDefault("in_skipped_folders"),
        ["kinds"] = skippedKinds,
      };
    }

    return new JsonObject
    {
      ["jobId"] = jobId,
      ["jobState"] = job.State,
      ["watchScan"] = job.WatchScan,
      ["continuedBy"] = job.ContinuedBy,
      ["resumedBy"] = job.ResumedBy,
      ["startedAt"] = job.StartedAt,
      ["importFinishedAt"] = importFinishedAt,
      ["phase"] = Phase(job.State, discovery, extraction, importFinishedAt),
      ["sourceFolders"] = SourceFolders(connection, jobId),
      ["hasNewOrChanged"] = found > 0,
      ["found"] = found,
      ["discoveredFiles"] = found,
      ["skipped"] = discovery is null ? null : skippedTotalFiles,
      ["skippedFiles"] = skippedFiles,
      ["resumed"] = scan.GetValueOrDefault("unchanged"),
      ["scan"] = new JsonObject
      {
        ["checked"] = scan.GetValueOrDefault("checked"),
        ["new"] = scan.GetValueOrDefault("new"),
        ["changed"] = scan.GetValueOrDefault("changed"),
        ["unchanged"] = scan.GetValueOrDefault("unchanged"),
        ["moved"] = scan.GetValueOrDefault("moved"),
        ["missing"] = scan.GetValueOrDefault("missing"),
        ["foundAgain"] = scan.GetValueOrDefault("found_again"),
        ["inTheCloud"] = scan.GetValueOrDefault("in_the_cloud"),
      },
      ["read"] = extraction is null ? null : read,
      ["liveClips"] = 0L,
      ["datedByCamera"] = 0L,
      ["datedBySidecar"] = 0L,
      ["datedByName"] = 0L,
      ["datedByFile"] = 0L,
      ["datedByFileFolderMismatch"] = 0L,
      ["previewed"] = thumbnails is null ? null : previewed,
      ["failed"] = failed,
      ["blocked"] = blocked,
      ["stepsUnfinished"] = 0L,
      ["bytes"] = new JsonObject { ["found"] = 0L, ["read"] = extraction is null ? null : 0L },
      ["readRate"] = null,
      ["thumbnailRate"] = null,
      ["withPosition"] = 0L,
      ["devices"] = new JsonArray(),
      ["otherDevices"] = 0,
      ["otherDeviceFiles"] = 0L,
      ["photosWithNames"] = 0L,
      ["namesInFiles"] = new JsonArray(),
      ["arrivalSeq"] = ImportArrivals.NewestSeq(connection, jobId),
      ["years"] = new JsonObject(),
      ["months"] = new JsonObject(),
      ["days"] = new JsonObject(),
      ["photos"] = new JsonObject
      {
        ["total"] = found,
        ["previewed"] = previewed,
      },
      ["places"] = new JsonArray(),
      ["countries"] = new JsonArray(),
      ["placeCount"] = 0L,
      ["contentTypes"] = new JsonObject(),
      ["keywords"] = new JsonArray(),
      ["faces"] = new JsonObject
      {
        ["faces"] = 0L,
        ["photosWithFaces"] = 0L,
        ["photosLooked"] = 0L,
        ["recognized"] = new JsonArray(),
        ["groups"] = new JsonArray(),
        ["newGroupCount"] = 0L,
      },
    };
  }

  /// <summary>
  /// Whether the digest kept is good to answer with. A running import's digest is made again after a time that
  /// grows with what it cost to make. An import that ended can only change by what the user does (the library's
  /// change log), by photos still arriving, or by the weather of photos waiting for it: its digest is made again
  /// only when one of those moved, and then not before a short while has passed.
  /// </summary>
  private bool IsFresh(JobState state, DateTimeOffset now, SqliteConnection connection, string jobId)
  {
    if (now < state.FreshUntil)
    {
      return true;
    }

    if (!state.Settled || state.Stamp is null)
    {
      return false;
    }

    var age = now - state.MadeAt;
    if (age < SettledGap)
    {
      return true;
    }

    return !(state.WaitsForWeather && age >= WeatherGap) && state.Stamp == StampOf(connection, jobId);
  }

  /// <summary>The job's state now, read through its key; null when it cannot be read.</summary>
  private static string? JobStateOf(SqliteConnection connection, string jobId)
  {
    try
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT state FROM jobs WHERE id = $jobId;";
      command.Parameters.AddWithValue("$jobId", jobId);
      return command.ExecuteScalar() as string;
    }
    catch (SqliteException)
    {
      return null;
    }
  }

  /// <summary>
  /// What can change the digest of an import that ended: its newest arrival, the newest change the user made in the
  /// library, the newest job that ended (later enrichment writes readings and sensitivity), and what the engine learned
  /// of the people since (recognized and named faces). All of them are indexed or counted, never scanned.
  /// </summary>
  private string StampOf(SqliteConnection connection, string jobId)
  {
    try
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT COALESCE((SELECT MAX(seq) FROM job_arrivals WHERE job_id = $jobId), 0),
                 COALESCE((SELECT MAX(rowid) FROM intent_change_sets), 0),
                 COALESCE((SELECT MAX(completed_at) FROM jobs), '');
          """;
      command.Parameters.AddWithValue("$jobId", jobId);
      using var reader = command.ExecuteReader();
      reader.Read();
      return $"{reader.GetInt64(0)}:{reader.GetInt64(1)}:{reader.GetString(2)}:{peopleVersion()}";
    }
    catch (SqliteException)
    {
      return string.Empty;
    }
  }

  /// <summary>
  /// Lets the facts of an import that ended go once nothing has moved in it for a while (and its photos wait for no
  /// weather): a large import keeps a fact per file, and only a burst of changes needs them again soon. A digest being
  /// worked out holds them, and is left alone.
  /// </summary>
  private static void LetGoOfIdleFacts(JobState state, DateTimeOffset now)
  {
    if (!state.Settled || state.WaitsForWeather || state.FactsLetGo || now - state.MadeAt < FactsKeptFor || !Monitor.TryEnter(state.ComputeGate))
    {
      return;
    }

    try
    {
      state.Facts.Clear();
      state.FactsLetGo = true;
    }
    finally
    {
      Monitor.Exit(state.ComputeGate);
    }
  }

  /// <summary>How many facts of an import's files are kept, for tests.</summary>
  internal int FactsKept(string jobId)
  {
    lock (gate)
    {
      return jobs.TryGetValue(jobId, out var state) ? state.Facts.Count : 0;
    }
  }

  private bool StartRefresh(string jobId)
  {
    lock (gate)
    {
      return refreshing.Add(jobId);
    }
  }

  private bool IsRefreshing(string jobId)
  {
    lock (gate)
    {
      return refreshing.Contains(jobId);
    }
  }

  /// <summary>Adds fields read afresh at every read (<c>failuresSkipped</c> and <c>computing</c>).</summary>
  private static JsonObject WithLiveFields(JsonObject digest, bool skipped, bool computing)
  {
    digest["failuresSkipped"] = skipped;
    digest["computing"] = computing;
    return digest;
  }

  private void Refresh(string jobId, JobState state)
  {
    try
    {
      lock (state.ComputeGate)
      {
        ComputeAndKeep(jobId, state, CancellationToken.None);
      }
    }
    catch (Exception exception) when (exception is SqliteException or InvalidOperationException or IOException)
    {
      // The next read tries again.
    }
    finally
    {
      lock (gate)
      {
        refreshing.Remove(jobId);
      }
    }
  }

  private JsonObject? ReadStored(string jobId)
  {
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT digest FROM job_digests WHERE job_id = $jobId;";
      command.Parameters.AddWithValue("$jobId", jobId);
      return command.ExecuteScalar() is string text ? JsonNode.Parse(text) as JsonObject : null;
    }
    catch (Exception exception) when (exception is SqliteException or JsonException)
    {
      return null;
    }
  }

  /// <summary>Keeps the digest for the next start, in the background so no reader waits for the write.</summary>
  private void Store(string jobId, JsonObject digest, DateTimeOffset madeAt)
  {
    var text = digest.ToJsonString();
    _ = Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      try
      {
        using var connection = PipelineSqlite.OpenReadWrite(databasePath);
        using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO job_digests (job_id, digest, made_at) VALUES ($jobId, $digest, $madeAt)
            ON CONFLICT (job_id) DO UPDATE SET digest = excluded.digest, made_at = excluded.made_at;
            """;
        command.Parameters.AddWithValue("$jobId", jobId);
        command.Parameters.AddWithValue("$digest", text);
        command.Parameters.AddWithValue("$madeAt", madeAt.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
      }
      catch (SqliteException)
      {
        // The digest is made again at the next start.
      }
    });
  }

  private JsonObject? ComputeAndKeep(string jobId, JobState state, CancellationToken cancellationToken)
  {
    var now = utcNow();
    var clock = Stopwatch.StartNew();
    // What can change an import that ended is taken before its digest is worked out, so a change during the work
    // is seen as a change at the next read.
    string stamp;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      stamp = StampOf(connection, jobId);
    }

    var digest = Compute(jobId, state, now, cancellationToken);
    if (digest is null)
    {
      return null;
    }

    var settled = PipelineJobStateValues.IsTerminal(digest["jobState"]!.GetValue<string>()) && digest["continuedBy"] is null;
    lock (state)
    {
      state.Digest = digest;
      state.Json = null;
      state.Version++;
      state.MadeAt = now;
      state.Stamp = stamp;
      state.Settled = settled;
      state.WaitsForWeather = (digest["weather"]?["waiting"]?.GetValue<long>() ?? 0) > 0;
      var wait = clock.Elapsed * 4;
      state.FreshUntil = now + (refreshInBackground && wait < RunningGap ? RunningGap : wait);
    }

    state.FactsLetGo = false;
    if (refreshInBackground)
    {
      Store(jobId, digest, now);
    }

    return digest;
  }

  /// <summary><c>jobs.arrivals</c>: the newest at most 400 arrivals after <paramref name="after"/> and the feed's newest sequence number.</summary>
  public JsonObject? Arrivals(string jobId, long after)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (!JobExists(connection, jobId))
    {
      return null;
    }

    return new JsonObject
    {
      ["jobId"] = jobId,
      ["newestSeq"] = ImportArrivals.NewestSeq(connection, jobId),
      ["arrivals"] = new JsonArray(ImportArrivals.After(connection, jobId, after, assessments).Select(arrival => (JsonNode?)ToJson(arrival, baseUrl())).ToArray()),
    };
  }

  /// <summary>An arrival as the view reads it, with the loopback URL of its small thumbnail tier.</summary>
  public static JsonObject ToJson(Arrival arrival, string baseUrl) => new()
  {
    ["seq"] = arrival.Seq,
    ["minnexItemId"] = arrival.MinnexItemId,
    ["year"] = arrival.Year,
    ["capturedAt"] = arrival.CapturedAt,
    ["contentType"] = arrival.ContentType,
    ["pickScore"] = arrival.PickScore,
    ["source"] = arrival.Source,
    ["town"] = arrival.Town,
    ["thumbnailUrl"] = arrival.ThumbnailVersion is null
        ? null
        : $"{baseUrl}/api/app/minnex-items/{Uri.EscapeDataString(arrival.MinnexItemId)}/thumbnail?size={ThumbnailTiers.Small}&v={SidecarApi.CacheVersion(arrival.ThumbnailVersion)}",
  };

  private JsonObject? Compute(string jobId, JobState state, DateTimeOffset now, CancellationToken cancellationToken)
  {
    JobRow? job;
    Dictionary<string, SubtaskRow> subtasks;
    SubtaskRow? discovery;
    SubtaskRow? extraction;
    SubtaskRow? thumbnails;
    var scan = new Dictionary<string, long>(StringComparer.Ordinal);
    var skippedFilesByKind = new Dictionary<string, long>(StringComparer.Ordinal);
    var skippedBytesByKind = new Dictionary<string, long>(StringComparer.Ordinal);
    Dictionary<int, string> readStates;
    Dictionary<int, string> thumbnailStates;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      job = ReadJob(connection, jobId);
      if (job is null)
      {
        return null;
      }

      subtasks = ReadSubtasks(connection, jobId);
      discovery = subtasks.GetValueOrDefault(PipelineReferenceStages.DiscoveryStageId.Value);
      extraction = job.EnabledStages.Contains(PipelineReferenceStages.MetadataExtractionStageId.Value)
          ? subtasks.GetValueOrDefault(PipelineReferenceStages.MetadataExtractionStageId.Value)
          : null;
      thumbnails = job.EnabledStages.Contains(PipelineReferenceStages.GenerateThumbnailsStageId.Value)
          ? subtasks.GetValueOrDefault(PipelineReferenceStages.GenerateThumbnailsStageId.Value)
          : null;
      if (discovery is not null)
      {
        foreach (var count in SubtaskCounts.Read(connection, discovery.Id))
        {
          if (count.Label.Length == 0)
          {
            scan[count.Counter] = count.Total;
          }
          else if (count.Counter == "skipped_files")
          {
            skippedFilesByKind[count.Label] = count.Total;
          }
          else if (count.Counter == "skipped_bytes")
          {
            skippedBytesByKind[count.Label] = count.Total;
          }
        }
      }

      // Item states come from index-only reads of the subtasks' rows; the facts of an item (its file
      // and resolved values) are read once, when it has them, and kept.
      readStates = extraction is null ? new Dictionary<int, string>() : States(connection, extraction.Id, "completed", "failed");
      thumbnailStates = thumbnails is null ? new Dictionary<int, string>() : States(connection, thumbnails.Id, "completed", "failed", "blocked");
    }

    if (discovery is not null)
    {
      // A file whose extraction failed has no more to tell than it had: it is not read again.
      var wanted = readStates.Keys.Where(index => !state.Facts.ContainsKey(index))
          .Concat(readStates.Where(pair => pair.Value != "failed" && state.Facts.TryGetValue(pair.Key, out var known) && !known.Final).Select(pair => pair.Key))
          .ToArray();
      ReadFacts(databasePath, state, discovery.Id, wanted, cancellationToken);
    }

    cancellationToken.ThrowIfCancellationRequested();
    if (state.BytesFound is null || discovery is null || !PipelineItemStore.IsTerminalSubtaskState(discovery.State))
    {
      if (discovery is null)
      {
        state.BytesFound = 0;
      }
      else
      {
        using var connection = PipelineSqlite.OpenRead(databasePath);
        state.BytesFound = BytesFound(connection, jobId);
      }
    }

    // What the summary tells of the photos (their years, cameras, dates, positions and names) leaves out
    // those that never reach Incoming, so a hidden photo is not even counted; the progress counts keep them.
    ImportDigestItems.KeptOutSnapshot keptOut;
    HashSet<string> hiddenNames;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      keptOut = ImportDigestItems.ReadKeptOutSnapshot(connection);
      hiddenNames = ImportDigestItems.HiddenNames(connection);
    }

    var neverArriving = ImportDigestItems.NeverArriving(
        databasePath,
        readStates.Keys.Where(state.Facts.ContainsKey).Select(index => state.Facts[index].MinnexItemId),
        keptOut,
        cancellationToken: cancellationToken);
    long read = 0, previewed = 0, failed = 0, blocked = 0, bytesRead = 0;
    long datedByCamera = 0, datedBySidecar = 0, datedByName = 0, datedByFile = 0, datedByFileFolderMismatch = 0, withPosition = 0, photosWithNames = 0;
    var devices = new Dictionary<string, (string Kind, long Count)>(StringComparer.Ordinal);
    var nameCounts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    var nameSpelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var yearPhotos = new SortedDictionary<string, long>(StringComparer.Ordinal);
    var monthPhotos = new SortedDictionary<string, long>(StringComparer.Ordinal);
    var dayPhotos = new SortedDictionary<string, long>(StringComparer.Ordinal);
    var items = new List<ImportDigestItem>(state.Facts.Count);
    foreach (var (index, readState) in readStates)
    {
      read++;
      var thumbnailState = thumbnailStates.GetValueOrDefault(index);
      if (readState == "failed" || thumbnailState == "failed")
      {
        failed++;
      }
      else if (thumbnailState == "blocked")
      {
        blocked++;
      }

      if (!state.Facts.TryGetValue(index, out var facts))
      {
        continue;
      }

      bytesRead += facts.FileSize;
      var isPreviewed = thumbnailState == "completed";
      var arrives = !neverArriving.Contains(facts.MinnexItemId);
      if (isPreviewed)
      {
        previewed++;
      }

      if (isPreviewed && arrives)
      {
        yearPhotos[facts.Year] = yearPhotos.GetValueOrDefault(facts.Year) + 1;
        if (facts.Month is { } month)
        {
          monthPhotos[month] = monthPhotos.GetValueOrDefault(month) + 1;
        }

        if (facts.Day is { } day)
        {
          dayPhotos[day] = dayPhotos.GetValueOrDefault(day) + 1;
        }
      }

      if (facts.Resolved && arrives)
      {
        switch (CaptureTimeSource.OfCategory(facts.CaptureCategory))
        {
          case CaptureTimeSource.Camera:
            datedByCamera++;
            break;
          case CaptureTimeSource.Sidecar:
            datedBySidecar++;
            break;
          case CaptureTimeSource.FileName:
            datedByName++;
            break;
          case CaptureTimeSource.FileDate:
            datedByFile++;
            if (facts.CapturedAt is { } value
                && FileCaptureTimes.FolderMonthDisagreeing(facts.RelativePath, facts.CapturedAtPrecision ?? CapturePrecision.Datetime, value) is not null)
            {
              datedByFileFolderMismatch++;
            }

            break;
        }

        if (facts.HasPosition)
        {
          withPosition++;
        }

        var (label, kind) = DeviceLabels.Of(facts.CameraMake, facts.CameraModel);
        devices[label] = (kind, devices.GetValueOrDefault(label).Count + 1);
      }

      // A name of a person the user hid is never told, nor are the names in a photo that never arrives.
      var names = arrives ? facts.Names.Where(name => !hiddenNames.Contains(EmbeddedPersonNames.Key(name))).ToArray() : [];
      if (names.Length > 0)
      {
        photosWithNames++;
        foreach (var name in names)
        {
          nameCounts[name] = nameCounts.GetValueOrDefault(name) + 1;
          nameSpelling.TryAdd(name, name);
        }
      }

      items.Add(new ImportDigestItem(facts.DiscoveredFileId, facts.FileCopyId, facts.RevisionId, facts.MinnexItemId, facts.Year, isPreviewed, facts.Month, facts.Day));
    }

    // Items that went to thumbnails without an extraction subtask of their own are not in this job's reads.
    if (extraction is null)
    {
      previewed = thumbnailStates.Values.Count(value => value == "completed");
    }

    var found = scan.GetValueOrDefault("new") + scan.GetValueOrDefault("changed");
    long liveClips;
    JsonArray notMediaItems;
    JsonArray sourceFolders;
    long stepsUnfinished;
    long arrivalSeq;
    var notMediaCount = discovery is not null ? scan.GetValueOrDefault("not_media_files") : 0;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      liveClips = discovery is null ? 0 : LiveClips(connection, jobId);
      notMediaItems = notMediaCount > 0 ? ReadNotMediaItems(connection, jobId, MaxNotMediaItems) : new JsonArray();
      sourceFolders = SourceFolders(connection, jobId);
      stepsUnfinished = PipelineJobStateValues.IsTerminal(job.State)
          ? ImportProblems.StepsFailed(connection, jobId).Sum(step => step!["items"]!.GetValue<long>() + step["waiting"]!.GetValue<long>())
          : 0L;
      arrivalSeq = ImportArrivals.NewestSeq(connection, jobId);
    }

    var (readRate, thumbnailRate) = state.Rates(now, job.StartedAt, job.State, read, previewed);
    var perFileSubtasks = new[] { discovery, extraction, thumbnails }.Where(subtask => subtask is not null).ToArray();
    // A paused import that was resumed finished when its resume did, not when it was paused.
    var importFinishedAt = job.ContinuedBy is null && perFileSubtasks.Length > 0 && perFileSubtasks.All(subtask => PipelineItemStore.IsTerminalSubtaskState(subtask!.State))
        ? perFileSubtasks.Select(subtask => subtask!.CompletedAt).Append(job.ResumeEndedAt).Max(StringComparer.Ordinal)
        : null;
    var rankedDevices = devices.OrderByDescending(pair => pair.Value.Count).ThenBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
    long skippedTotalFiles = 0;
    long skippedTotalBytes = 0;
    JsonObject? skippedFiles = null;
    if (discovery is not null)
    {
      var skippedKinds = new JsonArray();
      foreach (var kind in skippedFilesByKind
          .Select(pair => (Kind: pair.Key, Files: pair.Value, Bytes: skippedBytesByKind.GetValueOrDefault(pair.Key)))
          .OrderByDescending(entry => entry.Files)
          .ThenByDescending(entry => entry.Bytes)
          .ThenBy(entry => entry.Kind, StringComparer.Ordinal))
      {
        skippedTotalFiles += kind.Files;
        skippedTotalBytes += kind.Bytes;
        skippedKinds.Add((JsonNode?)new JsonObject
        {
          ["kind"] = kind.Kind,
          ["files"] = kind.Files,
          ["bytes"] = kind.Bytes,
        });
      }

      var notMediaBytes = scan.GetValueOrDefault("not_media_bytes");
      skippedFiles = new JsonObject
      {
        ["files"] = skippedTotalFiles,
        ["bytes"] = skippedTotalBytes,
        ["companionSidecars"] = scan.GetValueOrDefault("companion_sidecars"),
        ["trackFiles"] = scan.GetValueOrDefault("track_files"),
        ["notMedia"] = new JsonObject
        {
          ["count"] = notMediaCount,
          ["bytes"] = notMediaBytes,
          ["items"] = notMediaItems,
        },
        ["hiddenFiles"] = new JsonObject
        {
          ["count"] = scan.GetValueOrDefault("hidden_files"),
          ["bytes"] = scan.GetValueOrDefault("hidden_bytes"),
        },
        ["inSkippedFolders"] = scan.GetValueOrDefault("in_skipped_folders"),
        ["kinds"] = skippedKinds,
      };
    }

    var digest = new JsonObject
    {
      ["jobId"] = jobId,
      ["jobState"] = job.State,
      ["watchScan"] = job.WatchScan,
      ["continuedBy"] = job.ContinuedBy,
      ["resumedBy"] = job.ResumedBy,
      ["startedAt"] = job.StartedAt,
      ["importFinishedAt"] = importFinishedAt,
      ["phase"] = Phase(job.State, discovery, extraction, importFinishedAt),
      ["sourceFolders"] = sourceFolders,
      ["hasNewOrChanged"] = found > 0,
      ["found"] = found,
      ["skipped"] = discovery is null ? null : skippedTotalFiles,
      ["skippedFiles"] = skippedFiles,
      ["resumed"] = scan.GetValueOrDefault("unchanged"),
      ["scan"] = new JsonObject
      {
        ["checked"] = scan.GetValueOrDefault("checked"),
        ["new"] = scan.GetValueOrDefault("new"),
        ["changed"] = scan.GetValueOrDefault("changed"),
        ["unchanged"] = scan.GetValueOrDefault("unchanged"),
        ["moved"] = scan.GetValueOrDefault("moved"),
        ["missing"] = scan.GetValueOrDefault("missing"),
        ["foundAgain"] = scan.GetValueOrDefault("found_again"),
        ["inTheCloud"] = scan.GetValueOrDefault("in_the_cloud"),
      },
      ["read"] = extraction is null ? null : read,
      ["liveClips"] = liveClips,
      ["datedByCamera"] = datedByCamera,
      ["datedBySidecar"] = datedBySidecar,
      ["datedByName"] = datedByName,
      ["datedByFile"] = datedByFile,
      ["datedByFileFolderMismatch"] = datedByFileFolderMismatch,
      ["previewed"] = thumbnails is null ? null : previewed,
      ["failed"] = failed,
      ["blocked"] = blocked,
      // The photos whose other steps did not finish (failed, or waiting for the model runtime), once the import ended.
      ["stepsUnfinished"] = stepsUnfinished,
      ["bytes"] = new JsonObject { ["found"] = state.BytesFound, ["read"] = extraction is null ? null : bytesRead },
      ["readRate"] = readRate,
      ["thumbnailRate"] = thumbnailRate,
      ["withPosition"] = withPosition,
      ["devices"] = new JsonArray(rankedDevices.Take(TopDevices).Select(pair => (JsonNode?)new JsonObject
      {
        ["label"] = pair.Key,
        ["kind"] = pair.Value.Kind,
        ["count"] = pair.Value.Count,
      }).ToArray()),
      ["otherDevices"] = Math.Max(0, rankedDevices.Length - TopDevices),
      ["otherDeviceFiles"] = rankedDevices.Skip(TopDevices).Sum(pair => pair.Value.Count),
      ["photosWithNames"] = photosWithNames,
      ["namesInFiles"] = new JsonArray(nameCounts
          .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
          .Take(TopNames)
          .Select(pair => (JsonNode?)new JsonObject { ["name"] = nameSpelling[pair.Key], ["count"] = pair.Value })
          .ToArray()),
      ["arrivalSeq"] = arrivalSeq,
    };

    var knownYears = new Dictionary<string, string>(state.Facts.Count, StringComparer.Ordinal);
    var knownMonths = monthPhotos.Count <= MostPeriods ? new Dictionary<string, string>(state.Facts.Count, StringComparer.Ordinal) : null;
    var knownDays = dayPhotos.Count <= MostPeriods ? new Dictionary<string, string>(state.Facts.Count, StringComparer.Ordinal) : null;
    foreach (var facts in state.Facts.Values)
    {
      knownYears[facts.MinnexItemId] = facts.Year;
      if (knownMonths is not null && facts.Month is { } month)
      {
        knownMonths[facts.MinnexItemId] = month;
      }

      if (knownDays is not null && facts.Day is { } day)
      {
        knownDays[facts.MinnexItemId] = day;
      }
    }

    var samples = ImportArrivals.YearSamplesOf(databasePath, jobId, assessments, knownYears, yearPhotos, neverArriving, cancellationToken);
    var years = new JsonObject();
    foreach (var year in yearPhotos.Keys.Union(samples.Keys, StringComparer.Ordinal).OrderByDescending(key => key == "none" ? string.Empty : key, StringComparer.Ordinal))
    {
      years[year] = new JsonObject
      {
        ["photos"] = yearPhotos.GetValueOrDefault(year),
        ["towns"] = new JsonArray(),
        ["samples"] = new JsonArray(samples.GetValueOrDefault(year, Array.Empty<Arrival>()).Select(arrival => (JsonNode?)ToJson(arrival, baseUrl())).ToArray()),
      };
    }

    digest["years"] = years;
    // The photos and videos of the import as the library counts them: one per minnex item, a Live Photo's clip
    // and a copy of a photo already counted with it. One that has a preview from any of its files is shown.
    var byItem = items.GroupBy(item => item.MinnexItemId, StringComparer.Ordinal).ToArray();
    digest["photos"] = new JsonObject
    {
      ["total"] = byItem.Length,
      ["previewed"] = byItem.Count(group => group.Any(item => item.Previewed)),
    };
    digest["months"] = Periods(databasePath, jobId, assessments, monthPhotos, MonthLength, baseUrl(), knownMonths, neverArriving, cancellationToken);
    digest["days"] = Periods(databasePath, jobId, assessments, dayPhotos, DayLength, baseUrl(), knownDays, neverArriving, cancellationToken);
    foreach (var part in parts)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var context = new ImportDigestContext(Connection: null, jobId, items, digest, neverArriving, DatabasePath: databasePath);
      part.Fill(context, cancellationToken);
    }

    return digest;
  }

  /// <summary>
  /// The months or days of an import (keys of <paramref name="length"/> characters), newest first, each with its
  /// previewed photos, its newest arrivals and room for its towns; null when there are more than <see cref="MostPeriods"/>.
  /// </summary>
  private static JsonObject? Periods(
      string databasePath,
      string jobId,
      IArrivalAssessments? assessments,
      SortedDictionary<string, long> photos,
      int length,
      string baseUrl,
      IReadOnlyDictionary<string, string>? knownPeriods,
      IReadOnlySet<string> neverArriving,
      CancellationToken cancellationToken)
  {
    if (photos.Count > MostPeriods)
    {
      return null;
    }

    var samples = photos.Count == 0
        ? new Dictionary<string, IReadOnlyList<Arrival>>(StringComparer.Ordinal)
        : ImportArrivals.PeriodSamplesOf(databasePath, jobId, assessments, length, knownPeriods, photos, neverArriving, cancellationToken);
    var periods = new JsonObject();
    foreach (var (key, count) in photos.Reverse())
    {
      periods[key] = new JsonObject
      {
        ["photos"] = count,
        ["towns"] = new JsonArray(),
        ["samples"] = new JsonArray(samples.GetValueOrDefault(key, Array.Empty<Arrival>()).Select(arrival => (JsonNode?)ToJson(arrival, baseUrl)).ToArray()),
      };
    }

    return periods;
  }

  /// <summary>
  /// The first unfinished step of the import (14-incoming-and-import 2.3): scanning while Discovery
  /// runs, reading while extraction runs, finishing the previews after that, and finished once the
  /// import finished, even while later stages of the job still work.
  /// </summary>
  private static string Phase(string jobState, SubtaskRow? discovery, SubtaskRow? extraction, string? importFinishedAt)
  {
    if (importFinishedAt is not null || PipelineJobStateValues.IsTerminal(jobState))
    {
      return "finished";
    }

    if (discovery is not null && !PipelineItemStore.IsTerminalSubtaskState(discovery.State))
    {
      return "scanning";
    }

    if (extraction is not null && !PipelineItemStore.IsTerminalSubtaskState(extraction.State))
    {
      return "reading";
    }

    return "finishing";
  }

  private static JsonArray ReadNotMediaItems(SqliteConnection connection, string jobId, int limit)
  {
    var scopes = new List<(string SourceFolderId, string RelativeRoot)>();
    using (var scopeCommand = connection.CreateCommand())
    {
      scopeCommand.CommandText = """
          SELECT source_folder_id, relative_root
          FROM job_source_folders
          WHERE job_id = $jobId
          ORDER BY position;
          """;
      scopeCommand.Parameters.AddWithValue("$jobId", jobId);
      using var reader = scopeCommand.ExecuteReader();
      while (reader.Read())
      {
        scopes.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    var items = new JsonArray();
    var seen = new HashSet<(string SourceFolderId, string RelativePath)>();
    foreach (var (sourceFolderId, relativeRoot) in scopes)
    {
      if (items.Count >= limit)
      {
        break;
      }

      using var command = connection.CreateCommand();
      if (string.IsNullOrEmpty(relativeRoot))
      {
        command.CommandText = """
            SELECT relative_path, size, reason
            FROM not_media_files
            WHERE source_folder_id = $sourceFolderId
            ORDER BY relative_path
            LIMIT $limit;
            """;
      }
      else
      {
        command.CommandText = """
            SELECT relative_path, size, reason
            FROM not_media_files
            WHERE source_folder_id = $sourceFolderId
              AND (relative_path = $root OR relative_path LIKE $prefix ESCAPE '\')
            ORDER BY relative_path
            LIMIT $limit;
            """;
        var escaped = relativeRoot.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        command.Parameters.AddWithValue("$root", relativeRoot);
        command.Parameters.AddWithValue("$prefix", escaped + "/%");
      }

      command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
      command.Parameters.AddWithValue("$limit", limit - items.Count);
      using var reader = command.ExecuteReader();
      while (reader.Read() && items.Count < limit)
      {
        var relativePath = reader.GetString(0);
        if (!seen.Add((sourceFolderId, relativePath)))
        {
          continue;
        }

        var rawReason = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
        items.Add((JsonNode?)new JsonObject
        {
          ["relativePath"] = relativePath,
          ["size"] = reader.GetInt64(1),
          ["reason"] = string.IsNullOrWhiteSpace(rawReason) ? MediaContentCheck.DefaultNonMediaReason : rawReason,
        });
      }
    }

    return items;
  }

  private static JsonArray SourceFolders(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.name, j.selected_path FROM job_source_folders AS j JOIN source_folders AS f ON f.id = j.source_folder_id
        WHERE j.job_id = $jobId ORDER BY j.position;
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    var folders = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      folders.Add(new JsonObject { ["name"] = reader.GetString(0), ["location"] = reader.GetString(1) });
    }

    return folders;
  }

  private static bool JobExists(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT 1 FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    return command.ExecuteScalar() is not null;
  }

  /// <summary>The newest job an import went on in, and that job again while it has not ended.</summary>
  private static (string? ResumedBy, string? ContinuedBy) ContinuationOf(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, state FROM jobs WHERE source_job_id = $jobId ORDER BY created_at DESC LIMIT 1;";
    command.Parameters.AddWithValue("$jobId", jobId);
    using var reader = command.ExecuteReader();
    return reader.Read() ? (reader.GetString(0), PipelineJobStateValues.IsTerminal(reader.GetString(1)) ? null : reader.GetString(0)) : (null, null);
  }

  private static JobRow? ReadJob(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    // An import that goes on, or tries its failed files again, does so in a job of its own; while that job has not
    // ended, the import is as running (or paused) as it is.
    command.CommandText = """
        SELECT j.state, j.started_at, j.completed_at, j.enabled_stages, c.id, c.state,
               (SELECT MAX(r.completed_at) FROM jobs AS r WHERE r.source_job_id = j.id AND r.rerun_scope = 'pending'),
               j.job_params
        FROM jobs AS j
        LEFT JOIN jobs AS c ON c.id = (SELECT id FROM jobs WHERE source_job_id = j.id ORDER BY created_at DESC LIMIT 1)
        WHERE j.id = $jobId;
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    using var stages = JsonDocument.Parse(reader.GetString(3));
    var watchScan = false;
    if (!reader.IsDBNull(7))
    {
      try
      {
        using var jobParams = JsonDocument.Parse(reader.GetString(7));
        if (jobParams.RootElement.ValueKind == JsonValueKind.Object
            && jobParams.RootElement.TryGetProperty("watchScan", out var watchScanElement)
            && watchScanElement.ValueKind == JsonValueKind.True)
        {
          watchScan = true;
        }
      }
      catch (JsonException)
      {
        watchScan = false;
      }
    }

    var continued = !reader.IsDBNull(4) && !PipelineJobStateValues.IsTerminal(reader.GetString(5));
    return new JobRow(
        continued ? reader.GetString(5) : reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        continued ? null : reader.IsDBNull(2) ? null : reader.GetString(2),
        stages.RootElement.EnumerateArray().Select(stage => stage.GetString()!).ToHashSet(StringComparer.Ordinal),
        continued ? reader.GetString(4) : null,
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        watchScan);
  }

  private static Dictionary<string, SubtaskRow> ReadSubtasks(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, stage_id, state, completed_at FROM job_subtasks WHERE job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var subtasks = new Dictionary<string, SubtaskRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      subtasks[reader.GetString(1)] = new SubtaskRow(reader.GetString(0), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    return subtasks;
  }

  /// <summary>The item indexes of a subtask's rows in the given states, from the claim index alone.</summary>
  private static Dictionary<int, string> States(SqliteConnection connection, string subtaskId, params string[] states)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM jobs WHERE source_job_id = (SELECT job_id FROM job_subtasks WHERE id = $subtaskId));";
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    var retried = (long)command.ExecuteScalar()! == 1;
    command.Parameters.Clear();
    // A file a later try of the import's failed files took through this step counts as done; an import never tried
    // again reads its own states only.
    command.CommandText = !retried ? "SELECT item_index, state FROM job_subtask_items WHERE subtask_id = $subtaskId AND state IN (SELECT value FROM json_each($states));" : """
        SELECT item_index, state FROM (
            SELECT i.item_index,
                   CASE WHEN i.state <> 'completed' AND EXISTS (
                       SELECT 1 FROM jobs AS r
                       CROSS JOIN job_subtasks AS rs
                       CROSS JOIN job_subtask_items AS ri
                       WHERE r.source_job_id = i.job_id AND rs.job_id = r.id AND rs.stage_id = s.stage_id
                         AND ri.subtask_id = rs.id AND ri.state = 'completed' AND ri.item_index = i.item_index)
                   THEN 'completed' ELSE i.state END AS state
            FROM job_subtask_items AS i JOIN job_subtasks AS s ON s.id = i.subtask_id
            WHERE i.subtask_id = $subtaskId)
        WHERE state IN (SELECT value FROM json_each($states));
        """;
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    command.Parameters.AddWithValue("$states", JsonSerializer.Serialize(states));
    var result = new Dictionary<int, string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      result[reader.GetInt32(0)] = reader.GetString(1);
    }

    return result;
  }

  /// <summary>
  /// Reads the facts of the given items of a job: the discovered file, its file copy, the
  /// resolved values and capture time source of its revision, and the names written in its files.
  /// The Discovery row of an item gives its discovered file (the rows of a source item share its
  /// index in every subtask of an import). Evidence is parsed once per item.
  /// </summary>
  private static void ReadFacts(string databasePath, JobState state, string discoverySubtaskId, IReadOnlyList<int> indexes, CancellationToken cancellationToken)
  {
    foreach (var chunk in indexes.Chunk(1_000))
    {
      cancellationToken.ThrowIfCancellationRequested();

      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var command = connection.CreateCommand();
      // A file's evidence is parsed for names only when one of the name tags is in it at all: most files have none.
      command.CommandText = """
          SELECT k.value, d.id, d.file_copy_id, d.revision_id, c.minnex_item_id, d.file_size, d.relative_path,
                 r.revision_id IS NOT NULL, r.captured_at, r.captured_at_precision, r.latitude IS NOT NULL AND r.longitude IS NOT NULL,
                 r.camera_make, r.camera_model, json_extract(p.doc, '$.fields.captured_at.category'),
                 CASE WHEN e.revision_id IS NOT NULL AND (instr(e.doc, CAST('RegionName' AS BLOB)) OR instr(e.doc, CAST('PersonInImage' AS BLOB))
                      OR instr(e.doc, CAST('RegionPersonDisplayName' AS BLOB)) OR instr(e.doc, CAST('people' AS BLOB))) THEN json(e.doc) END
          FROM json_each($indexes) AS k
          JOIN job_subtask_items AS g ON g.id = $discovery || ':' || k.value
          JOIN discovered_files AS d ON d.id = g.discovered_file_id
          JOIN file_copies AS c ON c.id = d.file_copy_id
          LEFT JOIN file_copy_resolutions AS r ON r.revision_id = d.revision_id
          LEFT JOIN file_copy_provenance AS p ON p.revision_id = d.revision_id
          LEFT JOIN file_evidence AS e ON e.revision_id = d.revision_id;
          """;
      command.Parameters.AddWithValue("$indexes", JsonSerializer.Serialize(chunk));
      command.Parameters.AddWithValue("$discovery", discoverySubtaskId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var resolved = reader.GetInt64(7) != 0;
        var capturedAt = reader.IsDBNull(8) ? null : reader.GetString(8);
        IReadOnlyList<string> names = Array.Empty<string>();
        if (!reader.IsDBNull(14))
        {
          using var evidence = JsonDocument.Parse(reader.GetString(14));
          names = NamesInFiles.Of(evidence.RootElement);
        }

        state.Facts[reader.GetInt32(0)] = new ItemFacts(
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt64(5),
            reader.GetString(6),
            resolved,
            capturedAt,
            reader.IsDBNull(9) ? null : reader.GetString(9),
            !reader.IsDBNull(10) && reader.GetInt64(10) != 0,
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            names,
            capturedAt is { Length: >= 4 } && char.IsAsciiDigit(capturedAt[0]) ? capturedAt[..4] : "none");
      }
    }
  }

  private static long BytesFound(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(SUM(file_size), 0) FROM discovered_files WHERE job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>File copies of the job that joined a still as its Live Photo clip; only the job's video files are looked at.</summary>
  private static long LiveClips(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COUNT(*) FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id
        WHERE d.job_id = $jobId AND d.file_format IN (SELECT value FROM json_each($formats)) AND c.capture_role = 'motion_clip';
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$formats", VideoFormats);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private static readonly string VideoFormats = JsonSerializer.Serialize(MediaFormatCatalog.CreateDefault().Entries
      .Where(entry => entry.Kind == MediaFormatKind.Video)
      .SelectMany(entry => entry.IntakeExtensions)
      .Select(extension => extension.TrimStart('.'))
      .Distinct(StringComparer.Ordinal));

  /// <param name="ContinuedBy">The job the import goes on in now, while it has not ended.</param>
  /// <param name="ResumedBy">The newest job the import went on in, ended or not.</param>
  /// <param name="ResumeEndedAt">When the newest resume of a paused import ended: the import itself ended then.</param>
  /// <param name="WatchScan">True for an incremental watched-folder scan.</param>
  private sealed record JobRow(string State, string? StartedAt, string? CompletedAt, IReadOnlySet<string> EnabledStages, string? ContinuedBy = null, string? ResumedBy = null, string? ResumeEndedAt = null, bool WatchScan = false);

  private sealed record SubtaskRow(string Id, string State, string? CompletedAt);

  /// <summary>What the digest knows of one item. Facts of a resolved item, or of one whose extraction failed, do not change.</summary>
  private sealed record ItemFacts(
      string DiscoveredFileId,
      string FileCopyId,
      string RevisionId,
      string MinnexItemId,
      long FileSize,
      string RelativePath,
      bool Resolved,
      string? CapturedAt,
      string? CapturedAtPrecision,
      bool HasPosition,
      string? CameraMake,
      string? CameraModel,
      string? CaptureCategory,
      IReadOnlyList<string> Names,
      string Year)
  {
    public bool Final => Resolved;

    /// <summary>The capture month <c>YYYY-MM</c>, when the time is known to the month or better.</summary>
    public string? Month => Year != "none" && CapturedAt is { Length: >= MonthLength } && CapturedAtPrecision is null or CapturePrecision.Datetime or CapturePrecision.Date or CapturePrecision.Month
        ? CapturedAt[..MonthLength]
        : null;

    /// <summary>The capture day <c>YYYY-MM-DD</c>, when the time is known to the day.</summary>
    public string? Day => Year != "none" && CapturedAt is { Length: >= DayLength } && CapturedAtPrecision is null or CapturePrecision.Datetime or CapturePrecision.Date
        ? CapturedAt[..DayLength]
        : null;
  }

  /// <summary>What the digest of one job keeps between reads: rate samples, parsed names and the last digest.</summary>
  private sealed class JobState
  {
    private readonly List<(DateTimeOffset At, long Read, long Previewed)> samples = new();
    private string? lastJobState;

    /// <summary>Held while the digest is worked out: the facts and the rate samples change under it.</summary>
    public object ComputeGate { get; } = new();

    public Dictionary<int, ItemFacts> Facts { get; } = new();

    public long? BytesFound { get; set; }

    public JsonObject? Digest { get; set; }

    /// <summary>The digest as text, made when it is first sent.</summary>
    public string? Json { get; set; }

    /// <summary>Counts the digests this job has had, so a reader can tell whether it has the latest.</summary>
    public long Version { get; set; }

    public DateTimeOffset MadeAt { get; set; }

    /// <summary>What was taken of the library before the digest was made; see <see cref="ImportDigestService.StampOf"/>.</summary>
    public string? Stamp { get; set; }

    /// <summary>Whether the import ended, with nothing going on in it, when the digest was made.</summary>
    public bool Settled { get; set; }

    public bool WaitsForWeather { get; set; }

    /// <summary>Whether the facts were let go since the digest was made.</summary>
    public bool FactsLetGo { get; set; }

    /// <summary>Whether the digest kept from an earlier run was looked for.</summary>
    public bool StoredRead { get; set; }

    public DateTimeOffset FreshUntil { get; set; }

    public DateTimeOffset LastRead { get; set; }

    /// <summary>
    /// Per-second read and thumbnail rates over the samples of the last 20 seconds (at least two
    /// kept), when the window is longer than a second. A job that was resumed starts a new window.
    /// </summary>
    public (long? Read, long? Thumbnails) Rates(DateTimeOffset now, string? startedAt, string jobState, long read, long previewed)
    {
      if (lastJobState is "paused" && jobState != "paused")
      {
        samples.Clear();
      }

      lastJobState = jobState;
      if (PipelineJobStateValues.IsTerminal(jobState) || jobState == "paused")
      {
        samples.Clear();
        return (null, null);
      }

      samples.Add((now, read, previewed));
      while (samples.Count > 2 && now - samples[0].At > RateWindow)
      {
        samples.RemoveAt(0);
      }

      var first = samples[0];
      var seconds = (now - first.At).TotalSeconds;
      if (seconds <= 1)
      {
        return (null, null);
      }

      return ((long)Math.Round((read - first.Read) / seconds), (long)Math.Round((previewed - first.Previewed) / seconds));
    }
  }
}

/// <summary>
/// The device label and kind of a file (14-incoming-and-import 3.5): the camera model with the
/// maker's first word in front, unless the maker is Apple or the model already names the maker;
/// the kind by the first matching word list.
/// </summary>
internal static class DeviceLabels
{
  /// <summary>The label of a file without a camera model. The capture origin (screenshots, scans, apps) refines it once it is known.</summary>
  public const string NoCameraData = "No camera data";

  private static readonly (string Kind, Regex Pattern)[] Kinds =
  {
    ("tablet", new Regex(@"ipad|ipod|tablet|surface", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    ("action", new Regex(@"gopro|hero\d|insta360|dji", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    ("phone", new Regex(@"iphone|android|galaxy|pixel|nokia|lumia|ericsson|htc|motorola|oneplus|huawei|xiaomi|sm-|gt-i", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    ("camera", new Regex(@"canon|nikon|fuji|sony|olympus|panasonic|pentax|leica|kodak|ricoh|hasselblad|sigma", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
  };

  public static (string Label, string Kind) Of(string? make, string? model)
  {
    var cleanModel = model?.Trim();
    if (string.IsNullOrEmpty(cleanModel) || cleanModel == "[None]")
    {
      return (NoCameraData, "other");
    }

    var maker = make?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    var label = maker is null
        || maker.Equals("Apple", StringComparison.OrdinalIgnoreCase)
        || cleanModel.Contains(maker, StringComparison.OrdinalIgnoreCase)
            ? cleanModel
            : $"{maker} {cleanModel}";
    var text = $"{make} {model} {label}";
    var kind = Kinds.FirstOrDefault(entry => entry.Pattern.IsMatch(text)).Kind ?? "other";
    return (label, kind);
  }
}

/// <summary>
/// The person names written in a file and its sidecars: MWG region names, IPTC "person in image"
/// and Microsoft People region names in the tool outputs, and the people of a Takeout sidecar.
/// </summary>
internal static class NamesInFiles
{
  private static readonly string[] NameTags = { "RegionName", "PersonInImage", "RegionPersonDisplayName" };

  /// <summary>The distinct names (letter case ignored, first spelling kept) of one evidence document.</summary>
  public static IReadOnlyList<string> Of(JsonElement evidence)
  {
    var names = new List<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    void Add(JsonElement value)
    {
      if (value.ValueKind == JsonValueKind.Array)
      {
        foreach (var entry in value.EnumerateArray())
        {
          Add(entry);
        }
      }
      else if (value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } name && seen.Add(name))
      {
        names.Add(name);
      }
    }

    void Scan(JsonElement output)
    {
      if (output.ValueKind == JsonValueKind.Array)
      {
        foreach (var entry in output.EnumerateArray())
        {
          Scan(entry);
        }

        return;
      }

      if (output.ValueKind != JsonValueKind.Object)
      {
        return;
      }

      foreach (var property in output.EnumerateObject())
      {
        var tag = property.Name[(property.Name.LastIndexOf(':') + 1)..];
        if (NameTags.Contains(tag, StringComparer.Ordinal) && (tag != "RegionName" || property.Name.Contains("mwg", StringComparison.OrdinalIgnoreCase)))
        {
          Add(property.Value);
        }
        else if (property.Name == "people" && property.Value.ValueKind == JsonValueKind.Array)
        {
          foreach (var person in property.Value.EnumerateArray())
          {
            if (person.ValueKind == JsonValueKind.Object && person.TryGetProperty("name", out var name))
            {
              Add(name);
            }
          }
        }
      }
    }

    if (evidence.TryGetProperty("media", out var media))
    {
      if (media.ValueKind == JsonValueKind.Object)
      {
        foreach (var tool in media.EnumerateObject())
        {
          Scan(tool.Value);
        }
      }
      else
      {
        Scan(media);
      }
    }

    if (evidence.TryGetProperty("sidecars", out var sidecars) && sidecars.ValueKind == JsonValueKind.Array)
    {
      foreach (var sidecar in sidecars.EnumerateArray())
      {
        if (sidecar.ValueKind == JsonValueKind.Object && sidecar.TryGetProperty("output", out var output))
        {
          Scan(output);
        }
      }
    }

    return names;
  }
}
