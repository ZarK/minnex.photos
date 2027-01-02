using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>Reads one meal: the photos of a meal go in, and what was read or why it was not comes out. It does not throw for a reading that fails.</summary>
public interface IMealReader
{
  Task<MealRead> ReadAsync(IReadOnlyList<byte[]> jpegs, DateTimeOffset takenAt, string batchKey, CancellationToken cancellationToken);
}

/// <summary>What one try to read a meal gave: the reading, why this meal was not read, or why no meal can be read now.</summary>
/// <param name="Reading">What was read; null when the try failed.</param>
/// <param name="Problem">Why the try failed; null with a reading.</param>
/// <param name="ReaderUnable">The reader could not be asked at all, so the meal was not tried.</param>
public sealed record MealRead(MealReading? Reading, string? Problem, bool ReaderUnable)
{
  public static MealRead Of(MealReading reading) => new(reading, null, false);

  public static MealRead Failed(string problem) => new(null, problem, false);

  public static MealRead Unable(string problem) => new(null, problem, true);
}

/// <summary>
/// recognize_meal, the food step of a small follow-up job (<see cref="MealBackfill"/>), never part of an import, so a slow
/// or absent Minnex.Node holds no photo back. A photo gets a row once its facts are there: a camera photo with food in its
/// readings joins its meal, any other is left out for good. A meal that waits for its reading is read whole by its id:
/// Node gets its photos, and the reading is kept only when the meal still has those photos. A reading that fails, for
/// whatever reason, leaves nothing on the meal: <see cref="MealStore.Failed"/> keeps why and says when to try again, and
/// the other meals of the batch go on. When the reader cannot be asked, or two readings in a row fail, no meal is sent
/// for a while (<see cref="MealRetries"/>).
/// </summary>
public sealed class RecognizeMealStageExecutor : IBatchStageExecutor
{
  public const int ItemsPerBatch = 16;

  /// <summary>The most photos of a meal that go to Node.</summary>
  public const int MostPhotos = 8;

  /// <summary>The most meals one batch reads.</summary>
  private const int MostMeals = 4;

  /// <summary>An image to Node is at most this size.</summary>
  private const int MostBytes = 4 * 1024 * 1024;

  /// <summary>Tag words that say a photo may show food; Node's food check decides.</summary>
  private static readonly string[] FoodWords =
  {
    "food", "meal", "dish", "cuisine", "plate", "breakfast", "lunch", "dinner", "brunch", "snack", "dessert", "cake", "pizza", "sushi",
    "burger", "hamburger", "sandwich", "salad", "soup", "pasta", "noodle", "rice", "seafood", "meat", "steak", "bread", "pastry", "fruit",
    "vegetable", "barbecue", "curry", "taco", "omelet", "pancake", "waffle", "fries", "stew",
  };

  /// <summary>The keywords of the curated list that are food.</summary>
  private static readonly HashSet<string> FoodConcepts = new(StringComparer.Ordinal) { "food", "cake", "pizza", "seafood" };

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, 1);

  private readonly string databasePath;
  private readonly IMealReader reader;
  private readonly ImageReadingVocabularies vocabularies;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly MealRetries retries;
  private readonly Action<string> log;
  private readonly IAiExecutionPolicy? aiPolicy;

  internal RecognizeMealStageExecutor(string databasePath, IMealReader reader, ImageReadingVocabularies vocabularies, Func<DateTimeOffset>? utcNow = null, MealRetries? retries = null, Action<string>? log = null, IAiExecutionPolicy? aiPolicy = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.retries = retries ?? new MealRetries();
    this.log = log ?? Console.WriteLine;
    this.aiPolicy = aiPolicy;
  }

  public StageId StageId => AiStages.RecognizeMealStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new AiBatchLane(Execute);
  }

  private StageBatchCommit Execute(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    if (aiPolicy?.IsLibraryAiPaused == true)
    {
      var pausedReason = aiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.";
      return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, AiResults.Blocked(pausedReason))).ToList());
    }

    var (blocked, resolved) = AiItemResolution.Resolve(databasePath, items);
    var results = new List<StageItemResult>(blocked);
    var decided = new List<(string Id, MealPhoto? Photo)>();
    var waiting = new List<string>();
    var now = utcNow();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var on = MealSettings.IsOn(connection);
      foreach (var (item, id) in resolved)
      {
        var state = "off";
        if (on)
        {
          var look = Decide(connection, id, now);
          state = look.State;
          if (look.State is "meal" or "left_out")
          {
            decided.Add((id, look.Photo));
          }
          else if (look.MealId is { } meal && !waiting.Contains(meal) && retries.MayRead(meal))
          {
            waiting.Add(meal);
          }
        }

        results.Add(new StageItemResult(item.ItemId, AiResults.Completed(id, new Dictionary<string, string>(StringComparer.Ordinal) { [AiStages.MealStateField.Value] = state })));
      }
    }

    // A meal that was there before this batch is read now, before the write, so no lock waits for Node.
    var reads = new List<(string Meal, int Photos, MealReading Reading)>();
    var failed = new List<(string Meal, string Problem)>();
    foreach (var meal in waiting.Take(MostMeals))
    {
      if (aiPolicy?.IsLibraryAiPaused == true || retries.Paused(utcNow()) || !StillOn())
      {
        break;
      }

      var (photos, read) = Read(meal, cancellationToken);
      if (read is null)
      {
        // Nothing of the meal can be sent: its own fault, and the reader was not asked.
        retries.MealFailed(meal);
        failed.Add((meal, "None of its photos can be sent to Minnex Node."));
        continue;
      }

      if (read.Reading is { } reading)
      {
        retries.Read();
        reads.Add((meal, photos, reading));
        continue;
      }

      var problem = read.Problem ?? "The reading failed.";
      if (!read.ReaderUnable)
      {
        retries.MealFailed(meal);
        failed.Add((meal, problem));
      }

      // The first failure may be the meal's own, so the next meal is tried; a second in a row is taken for the reader's.
      if (retries.ReaderFailed(utcNow(), read.ReaderUnable) is { } until)
      {
        if (retries.Pauses == 1)
        {
          log($"The food reading waits until {MealStore.Utc(until)}: {problem}");
        }

        break;
      }
    }

    return command =>
    {
      foreach (var (id, photo) in decided)
      {
        var meal = photo is null ? null : MealStore.Join(command, photo, now - photo.TakenAt > TimeSpan.FromDays(2), now);
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO item_food (minnex_item_id, meal_id, file_sha256, taken_at, looked_at) VALUES ($id, $meal, $sha, $at, $now)
            ON CONFLICT (minnex_item_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$meal", (object?)meal ?? DBNull.Value);
        command.Parameters.AddWithValue("$sha", (object?)photo?.FileSha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", photo is null ? DBNull.Value : MealStore.Utc(photo.TakenAt));
        command.Parameters.AddWithValue("$now", MealStore.Utc(now));
        command.ExecuteNonQuery();
      }

      foreach (var (meal, photos, reading) in reads)
      {
        // A photo that joined meanwhile sends the meal round again; this reading did not see it.
        if (MealStore.PhotoCount(command, meal) == photos)
        {
          MealStore.StoreReading(command, meal, reading, now);
        }
      }

      foreach (var (meal, problem) in failed)
      {
        MealStore.Failed(command, meal, now, problem);
      }

      return results;
    };
  }

  private bool StillOn()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return MealSettings.IsOn(connection);
  }

  /// <summary>What to do with a photo of the batch: its meal, to be read; a meal to join; left out; or not ready yet.</summary>
  private Decision Decide(SqliteConnection connection, string id, DateTimeOffset now)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT values_.captured_at_local, values_.captured_at_offset, values_.captured_at_precision, item.latitude, item.longitude,
               profile.origin_kind, print.content_hash_hex, food.minnex_item_id, food.meal_id, meal.reading, meal.read_again, meal.state, meal.next_try_at,
               sight.assessed, sight.state, EXISTS (SELECT 1 FROM image_readings AS readings WHERE readings.minnex_item_id = item.id), {ShownItems.KeptOut("item.id")}
        FROM minnex_items AS item
        LEFT JOIN effective_values AS values_ ON values_.minnex_item_id = item.id
        LEFT JOIN capture_profiles AS profile ON profile.revision_id = item.shown_revision_id
        LEFT JOIN fingerprints AS print ON print.revision_id = item.shown_revision_id
        LEFT JOIN item_sensitivity AS sight ON sight.minnex_item_id = item.id
        LEFT JOIN item_food AS food ON food.minnex_item_id = item.id
        LEFT JOIN meals AS meal ON meal.id = food.meal_id
        WHERE item.id = $id AND item.state = 'active';
        """;
    command.Parameters.AddWithValue("$id", id);
    using var row = command.ExecuteReader();
    if (!row.Read())
    {
      return new Decision("gone", null, null);
    }

    if (!row.IsDBNull(7))
    {
      // Looked at before: its meal comes back for its reading, when it is due.
      var due = !row.IsDBNull(8) && row.GetString(11) == MealStore.Active && (row.GetString(9) == MealStore.Pending || row.GetInt64(10) == 1)
          && (row.IsDBNull(12) || string.CompareOrdinal(row.GetString(12), MealStore.Utc(now)) <= 0);
      return new Decision("looked_at", null, due ? row.GetString(8) : null);
    }

    var sensitivityOn = SensitivitySettingsStore.Read(connection).Checking;
    // Not decided on what is missing: the photo comes back when its facts are there.
    if (row.IsDBNull(0) || row.IsDBNull(5) || row.IsDBNull(6) || row.GetInt64(15) == 0
        || (sensitivityOn && (row.IsDBNull(13) || row.GetInt64(13) != 1)))
    {
      return new Decision("not_ready", null, null);
    }

    if (row.GetInt64(16) != 0 || (sensitivityOn && row.GetString(14) != "not_sensitive"))
    {
      return new Decision("not_ready", null, null);
    }

    if (row.GetString(5) != "camera" || row.GetString(2) != "datetime" || !ShowsFood(connection, id))
    {
      return new Decision("left_out", null, null);
    }

    var photo = Photo(row, id);
    return photo is null ? new Decision("left_out", null, null) : new Decision("meal", photo, null);
  }

  /// <summary>A photo with its moment: its wall clock less the offset of that time, in UTC.</summary>
  private static MealPhoto? Photo(SqliteDataReader row, string id)
  {
    if (!DateTime.TryParse(row.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
    {
      return null;
    }

    int? offset = row.IsDBNull(1) ? null : row.GetInt32(1);
    var taken = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.FromMinutes(offset ?? 0));
    return new MealPhoto(id, taken.ToUniversalTime(), offset, row.IsDBNull(3) ? null : row.GetDouble(3), row.IsDBNull(4) ? null : row.GetDouble(4), row.GetString(6).ToLowerInvariant());
  }

  /// <summary>Whether the readings of a photo name food: a keyword of the curated list, or a tag with a food word.</summary>
  private bool ShowsFood(SqliteConnection connection, string id)
  {
    if (ImageReadingStore.FindReading(connection, id, vocabularies)?.Reading is not { } reading)
    {
      return false;
    }

    return (reading.Keywords ?? Array.Empty<KeywordReading>()).Any(keyword => FoodConcepts.Contains(keyword.ConceptId))
        || (reading.Tags ?? Array.Empty<int>()).Any(tag => vocabularies.TagLabel(reading.TagVocabularyId, tag) is { } label && FoodWords.Any(word => label.Contains(word, StringComparison.OrdinalIgnoreCase)));
  }

  /// <summary>Reads a meal from the photos it has now that may leave the library, spread over the meal.</summary>
  private (int Photos, MealRead? Read) Read(string mealId, CancellationToken cancellationToken)
  {
    var ids = new List<string>();
    DateTimeOffset? takenAt = null;
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM item_food WHERE meal_id = $id;";
    command.Parameters.AddWithValue("$id", mealId);
    var photos = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    command.CommandText = $"""
        SELECT food.minnex_item_id, food.taken_at
        FROM item_food AS food
        LEFT JOIN item_sensitivity AS sight ON sight.minnex_item_id = food.minnex_item_id
        WHERE food.meal_id = $id
          AND (NOT ({ShownItems.SensitivityEnabled}) OR (sight.assessed = 1 AND sight.state = 'not_sensitive'))
          AND {ShownItems.Where("food.minnex_item_id")}
        ORDER BY food.taken_at, food.minnex_item_id;
        """;
    using (var row = command.ExecuteReader())
    {
      while (row.Read())
      {
        ids.Add(row.GetString(0));
        takenAt ??= DateTimeOffset.Parse(row.GetString(1), CultureInfo.InvariantCulture);
      }
    }

    var jpegs = new List<byte[]>();
    var count = Math.Min(ids.Count, MostPhotos);
    foreach (var index in Enumerable.Range(0, count))
    {
      if (ShownTiers.Find(connection, ids[index * ids.Count / count], ThumbnailTiers.Large)?.TierPath is { } path && Jpeg(path) is { } jpeg)
      {
        jpegs.Add(jpeg);
      }
    }

    if (jpegs.Count == 0)
    {
      return (photos, null);
    }

    try
    {
      return (photos, reader.ReadAsync(jpegs, takenAt!.Value, $"meals-{takenAt:yyyy-MM-dd}", cancellationToken).GetAwaiter().GetResult());
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
      // Whatever a reader throws is the failure of this reading, never of the batch: the meal would come first again.
      return (photos, MealRead.Failed($"The reading stopped: {ex.Message}"));
    }
  }

  private static byte[]? Jpeg(string path)
  {
    try
    {
      using var picture = LibvipsRuntime.Open(path, NetVips.Enums.Access.Sequential);
      var bytes = picture.JpegsaveBuffer(q: 88);
      return bytes.Length <= MostBytes ? bytes : null;
    }
    catch (NetVips.VipsException)
    {
      return null;
    }
  }

  private sealed record Decision(string State, MealPhoto? Photo, string? MealId);
}

/// <summary>The per-library switch "Analyse food", off by default.</summary>
internal static class MealSettings
{
  public static bool IsOn(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", IntentSettings.AnalyseFood);
    return command.ExecuteScalar() as string == "true";
  }
}

/// <summary>
/// Asks Minnex.Node to read a meal through <c>food.recognize</c>. The answers are read as plain JSON (<see cref="NodeJobs"/>),
/// so a failed job says why in whichever shape Node gives its error.
/// </summary>
internal sealed class NodeMealReader : IMealReader
{
  /// <summary>How long one meal may wait for Node before the try counts as failed.</summary>
  private static readonly TimeSpan MostWait = TimeSpan.FromMinutes(10);

  private readonly Func<CancellationToken, Task<Minnex.Node.Client.NodeEndpoint?>> connect;
  private readonly Func<string?> problem;
  private readonly Action<string> lost;
  private readonly TimeSpan poll;
  private readonly IAiExecutionPolicy? aiPolicy;

  public NodeMealReader(NodeLink link, IAiExecutionPolicy? aiPolicy = null)
      : this(async cancellationToken => (await link.ConnectAsync(cancellationToken).ConfigureAwait(false))?.Endpoint, () => link.Problem, link.Lost, poll: null, aiPolicy: aiPolicy)
  {
  }

  /// <param name="connect">Where Node listens now; null when it cannot be reached.</param>
  /// <param name="problem">Why Node cannot be reached.</param>
  /// <param name="lost">Told when a call did not get through, so Node is looked for again.</param>
  /// <param name="poll">The time between two looks at a job.</param>
  internal NodeMealReader(Func<CancellationToken, Task<Minnex.Node.Client.NodeEndpoint?>> connect, Func<string?> problem, Action<string> lost, TimeSpan? poll = null, IAiExecutionPolicy? aiPolicy = null)
  {
    this.connect = connect;
    this.problem = problem;
    this.lost = lost;
    this.poll = poll ?? TimeSpan.FromSeconds(1);
    this.aiPolicy = aiPolicy;
  }

  public async Task<MealRead> ReadAsync(IReadOnlyList<byte[]> jpegs, DateTimeOffset takenAt, string batchKey, CancellationToken cancellationToken)
  {
    if (aiPolicy?.IsLibraryAiPaused == true)
    {
      return MealRead.Unable(aiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.");
    }

    if (await connect(cancellationToken).ConfigureAwait(false) is not { } endpoint)
    {
      return MealRead.Unable(problem() ?? "Minnex Node cannot be reached.");
    }

    try
    {
      using var jobs = new NodeJobs(endpoint);
      var answer = await jobs.CreateAsync(new JsonObject
      {
        ["app"] = NodeLink.AppId,
        ["function"] = $"{NodeLink.AppId}.{NodeLink.FoodReading}",
        ["batchKey"] = batchKey,
        ["input"] = new JsonObject
        {
          ["images"] = new JsonArray(jpegs.Select(jpeg => (JsonNode)new JsonObject { ["base64"] = Convert.ToBase64String(jpeg), ["mediaType"] = "image/jpeg" }).ToArray()),
          ["takenAt"] = MealStore.Utc(takenAt),
        },
      }, cancellationToken).ConfigureAwait(false);
      if (answer.Job is not { } job || NodeJobs.Text(job["id"]) is not { } id)
      {
        return MealRead.Failed($"Minnex Node did not take the meal: {answer.Problem}");
      }

      var until = DateTimeOffset.UtcNow + MostWait;
      while (NodeJobs.Text(job["state"]) is not ("succeeded" or "failed" or "cancelled"))
      {
        if (DateTimeOffset.UtcNow > until)
        {
          await jobs.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
          return MealRead.Failed("The meal waited too long for Minnex Node.");
        }

        await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
        answer = await jobs.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (answer.Job is null)
        {
          return MealRead.Failed($"Minnex Node did not say how the reading went: {answer.Problem}");
        }

        job = answer.Job;
      }

      var state = NodeJobs.Text(job["state"]);
      if (state != "succeeded" || job["result"] is not JsonObject result)
      {
        return MealRead.Failed($"Minnex Node could not read the meal: {NodeJobs.ErrorMessage(job["error"]) ?? $"the job ended as {state} with no result"}");
      }

      // The reader comes after the food check; without a reading the check alone ran.
      var models = (job["record"] as JsonObject)?["models"] as JsonArray;
      var model = models is { Count: > 1 } ? models[1] : models?.FirstOrDefault();
      return MealRead.Of(MealReading.Of(result, NodeJobs.Text(model?["fingerprint"]) ?? NodeJobs.Text(model?["sha256"])));
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
    {
      lost(ex.Message);
      return MealRead.Unable($"Minnex Node did not answer: {ex.Message}");
    }
    catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
    {
      return MealRead.Failed($"The answer of Minnex Node could not be read: {ex.Message}");
    }
  }
}

/// <summary>
/// What the food work remembers while the engine runs, shared by the step that reads meals and the work that asks for
/// steps. A meal is tried at most <see cref="MostTriesPerStart"/> times. After the reader could not be asked, or two
/// readings in a row failed, no meal is sent for a while, each time longer, until a reading succeeds.
/// </summary>
internal sealed class MealRetries
{
  /// <summary>The most tries one meal gets before the engine starts again.</summary>
  public const int MostTriesPerStart = 3;

  private static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(5);
  private static readonly TimeSpan MostPause = TimeSpan.FromHours(6);

  private readonly object gate = new();
  private readonly Dictionary<string, int> tries = new(StringComparer.Ordinal);
  private int failuresInARow;
  private DateTimeOffset pausedUntil = DateTimeOffset.MinValue;

  /// <summary>The pauses since the last reading that succeeded.</summary>
  public int Pauses { get; private set; }

  /// <summary>How many meals have no tries left.</summary>
  public int GivenUp
  {
    get
    {
      lock (gate)
      {
        return tries.Values.Count(count => count >= MostTriesPerStart);
      }
    }
  }

  /// <summary>Whether the meal has tries left.</summary>
  public bool MayRead(string mealId)
  {
    lock (gate)
    {
      return tries.GetValueOrDefault(mealId) < MostTriesPerStart;
    }
  }

  /// <summary>Whether no meal is sent now.</summary>
  public bool Paused(DateTimeOffset now)
  {
    lock (gate)
    {
      return now < pausedUntil;
    }
  }

  /// <summary>A reading succeeded: the reader works.</summary>
  public void Read()
  {
    lock (gate)
    {
      failuresInARow = 0;
      Pauses = 0;
      pausedUntil = DateTimeOffset.MinValue;
    }
  }

  /// <summary>A try of the meal failed.</summary>
  public void MealFailed(string mealId)
  {
    lock (gate)
    {
      tries[mealId] = tries.GetValueOrDefault(mealId) + 1;
    }
  }

  /// <summary>
  /// The reader failed. The end of the pause that starts with it: at once when it could not be asked, else from the
  /// second failure in a row; null when the next meal may be tried.
  /// </summary>
  public DateTimeOffset? ReaderFailed(DateTimeOffset now, bool unable)
  {
    lock (gate)
    {
      failuresInARow++;
      if (!unable && failuresInARow < 2)
      {
        return null;
      }

      Pauses++;
      var wait = TimeSpan.FromMinutes(Math.Min(FirstPause.TotalMinutes * Math.Pow(2, Math.Min(Pauses - 1, 10)), MostPause.TotalMinutes));
      pausedUntil = now + wait;
      return pausedUntil;
    }
  }
}

/// <summary>
/// The food work beside the imports: small steps through recognize_meal, one at a time. Meals that are due for a reading
/// come first, new ones first; then photos not looked at, those added since the last pass first, then newest first. It
/// goes over the library's list only when something changed since it last found nothing. Meals follow what shows.
/// It asks for no meal while the reader pauses, and never for a meal without tries left (<see cref="MealRetries"/>).
/// </summary>
internal sealed class MealBackfill
{
  public const int PhotosPerStep = 64;

  /// <summary>The most meals a step asks to read.</summary>
  private const int MealsPerStep = 4;

  private static readonly TimeSpan Rest = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan StepWait = TimeSpan.FromMinutes(30);

  private readonly string databasePath;
  private readonly EngineDerivationRequests derivations;
  private readonly Action<string> log;
  private readonly MealRetries retries;
  private readonly IAiExecutionPolicy? aiPolicy;
  private string? lastSight;
  private string? nothingLeftAt;
  private string? lastRequestSight;
  private IReadOnlyList<string> lastStep = Array.Empty<string>();
  private long newSince = long.MaxValue;

  public MealBackfill(string databasePath, EngineDerivationRequests derivations, Action<string> log, MealRetries? retries = null, IAiExecutionPolicy? aiPolicy = null)
  {
    this.databasePath = databasePath;
    this.derivations = derivations;
    this.log = log;
    this.retries = retries ?? new MealRetries();
    this.aiPolicy = aiPolicy;
  }

  public async Task RunAsync(CancellationToken stopping)
  {
    while (!stopping.IsCancellationRequested)
    {
      try
      {
        if (!TryRequestNextStep())
        {
          await Task.Delay(Rest, stopping).ConfigureAwait(false);
          continue;
        }

        await WaitForStepAsync(stopping).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
        return;
      }
      catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
      {
        log($"The food step waits: {ex.Message}");
        await Task.Delay(Rest, stopping).ConfigureAwait(false);
      }
    }
  }

  /// <summary>
  /// Requests the next step when there is new work to run. A completed pass that returns the exact same items at the
  /// same library state is not re-queued, and the unlooked-photo scan waits until the library state changes.
  /// </summary>
  internal bool TryRequestNextStep()
  {
    var step = NextStep();
    if (step.Count == 0)
    {
      lastStep = Array.Empty<string>();
      lastRequestSight = null;
      return false;
    }

    if (step.SequenceEqual(lastStep) && lastSight == lastRequestSight)
    {
      nothingLeftAt = lastSight;
      return false;
    }

    derivations.Request(EngineDerivationRequests.Meals, step, new EngineReason { Kind = EngineReason.ChangeKind, Topic = EngineDerivationRequests.Meals, Setting = IntentSettings.AnalyseFood });
    lastStep = step;
    lastRequestSight = lastSight;
    return true;
  }

  /// <summary>The photos of the next step; none while there is nothing to do.</summary>
  internal IReadOnlyList<string> NextStep()
  {
    if (aiPolicy?.IsLibraryAiPaused == true)
    {
      return Array.Empty<string>();
    }

    string sight;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      sight = Stories.ShownTrips.Key(connection);
    }

    if (sight != lastSight)
    {
      using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
      using var write = PipelineSqlite.OpenReadWrite(databasePath);
      using var reconcile = write.CreateCommand();
      MealStore.Reconcile(reconcile, DateTimeOffset.UtcNow);
      lastSight = sight;
    }

    using var read = PipelineSqlite.OpenRead(databasePath);
    if (!MealSettings.IsOn(read))
    {
      return Array.Empty<string>();
    }

    using var command = read.CreateCommand();
    var now = DateTimeOffset.UtcNow;
    var step = new List<string>();
    if (!retries.Paused(now))
    {
      command.CommandText = """
          SELECT meal.id, (SELECT food.minnex_item_id FROM item_food AS food WHERE food.meal_id = meal.id LIMIT 1)
          FROM meals AS meal
          WHERE (meal.reading = 'pending' OR meal.read_again = 1) AND meal.state = 'active' AND (meal.next_try_at IS NULL OR meal.next_try_at <= $now)
          ORDER BY meal.older_photo, meal.started_at DESC LIMIT $limit;
          """;
      command.Parameters.AddWithValue("$now", MealStore.Utc(now));
      command.Parameters.AddWithValue("$limit", MealsPerStep + retries.GivenUp);
      using var due = command.ExecuteReader();
      while (due.Read() && step.Count < MealsPerStep)
      {
        if (!due.IsDBNull(1) && retries.MayRead(due.GetString(0)))
        {
          step.Add(due.GetString(1));
        }
      }
    }

    if (step.Count > 0 || sight == nothingLeftAt)
    {
      return step;
    }

    command.Parameters.Clear();
    if (newSince < long.MaxValue)
    {
      command.CommandText = UnlookedPhotosQuery(incrementalOnly: true);
      command.Parameters.AddWithValue("$since", newSince);
      command.Parameters.AddWithValue("$limit", PhotosPerStep);
      step = Column(command);
    }

    if (step.Count == 0)
    {
      command.Parameters.Clear();
      command.CommandText = UnlookedPhotosQuery(incrementalOnly: false);
      command.Parameters.AddWithValue("$limit", PhotosPerStep);
      step = Column(command);
    }

    if (step.Count == 0)
    {
      nothingLeftAt = sight;
      command.Parameters.Clear();
      command.CommandText = "SELECT COALESCE(MAX(ordinal), 0) FROM minnex_items;";
      newSince = (long)command.ExecuteScalar()!;
    }

    return step;
  }

  /// <summary>
  /// The SQL selecting ready, unlooked photos matching <see cref="RecognizeMealStageExecutor"/>'s readiness checks.
  /// Incremental mode seeks by <c>ordinal &gt; $since</c>; backfill walks <c>idx_mi_captured_at</c> in descending order.
  /// </summary>
  internal static string UnlookedPhotosQuery(bool incrementalOnly) => incrementalOnly
      ? $"""
          SELECT item.id FROM minnex_items AS item
          LEFT JOIN item_sensitivity AS sight ON sight.minnex_item_id = item.id
          WHERE item.ordinal > $since
            AND item.state = 'active'
            AND (NOT ({ShownItems.SensitivityEnabled}) OR (sight.assessed = 1 AND sight.state = 'not_sensitive' AND sight.out_of_sight = 0))
            AND NOT EXISTS (SELECT 1 FROM item_food AS food WHERE food.minnex_item_id = item.id)
            AND EXISTS (SELECT 1 FROM effective_values AS fused WHERE fused.minnex_item_id = item.id AND fused.captured_at_local IS NOT NULL)
            AND EXISTS (SELECT 1 FROM image_readings AS reading WHERE reading.minnex_item_id = item.id)
            AND EXISTS (SELECT 1 FROM capture_profiles AS profile WHERE profile.revision_id = item.shown_revision_id AND profile.origin_kind IS NOT NULL)
            AND EXISTS (SELECT 1 FROM fingerprints AS print WHERE print.revision_id = item.shown_revision_id AND print.content_hash_hex IS NOT NULL)
            AND NOT {ShownItems.KeptOut("item.id")}
          ORDER BY item.ordinal DESC LIMIT $limit;
          """
      : $"""
          SELECT item.id FROM minnex_items AS item INDEXED BY idx_mi_captured_at
          LEFT JOIN item_sensitivity AS sight ON sight.minnex_item_id = item.id
          WHERE item.state = 'active'
            AND (NOT ({ShownItems.SensitivityEnabled}) OR (sight.assessed = 1 AND sight.state = 'not_sensitive' AND sight.out_of_sight = 0))
            AND NOT EXISTS (SELECT 1 FROM item_food AS food WHERE food.minnex_item_id = item.id)
            AND EXISTS (SELECT 1 FROM effective_values AS fused WHERE fused.minnex_item_id = item.id AND fused.captured_at_local IS NOT NULL)
            AND EXISTS (SELECT 1 FROM image_readings AS reading WHERE reading.minnex_item_id = item.id)
            AND EXISTS (SELECT 1 FROM capture_profiles AS profile WHERE profile.revision_id = item.shown_revision_id AND profile.origin_kind IS NOT NULL)
            AND EXISTS (SELECT 1 FROM fingerprints AS print WHERE print.revision_id = item.shown_revision_id AND print.content_hash_hex IS NOT NULL)
            AND NOT {ShownItems.KeptOut("item.id")}
          ORDER BY item.captured_at DESC LIMIT $limit;
          """;

  private static List<string> Column(SqliteCommand command)
  {
    var values = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      values.Add(reader.GetString(0));
    }

    return values;
  }

  private async Task WaitForStepAsync(CancellationToken stopping)
  {
    var until = DateTime.UtcNow + StepWait;
    while (DateTime.UtcNow < until)
    {
      await Task.Delay(TimeSpan.FromSeconds(5), stopping).ConfigureAwait(false);
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT EXISTS (SELECT 1 FROM engine_requests WHERE derivation = $name AND (job_id IS NULL OR job_id IN (SELECT id FROM jobs WHERE state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled'))));";
      command.Parameters.AddWithValue("$name", EngineDerivationRequests.Meals);
      if ((long)command.ExecuteScalar()! == 0)
      {
        return;
      }
    }
  }
}
