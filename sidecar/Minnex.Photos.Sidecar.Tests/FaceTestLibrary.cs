using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>Records every library change the people service publishes.</summary>
internal sealed class RecordingChangeSink : ILibraryChangeSink
{
  private readonly List<LibraryChange> changes = new();

  public IReadOnlyList<LibraryChange> Changes
  {
    get
    {
      lock (changes)
      {
        return changes.ToList();
      }
    }
  }

  public void Publish(LibraryChange change)
  {
    lock (changes)
    {
      changes.Add(change);
    }
  }
}

/// <summary>
/// A library for the face stage tests: a real database with the library schema, minnex items seeded
/// as a scan writes them, faces seeded as detection writes them (with embeddings the test makes),
/// the intent service over the library identity records with the face evidence, and the people
/// service that learns from it all.
/// </summary>
internal sealed class FaceTestLibrary : IDisposable
{
  private readonly string root;
  private DateTimeOffset now = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);
  private int nextId;
  private PeopleService? people;
  private PeopleQueries? queries;

  /// <param name="copyOf">A library database to start from, copied; a new empty library otherwise.</param>
  public FaceTestLibrary(string? copyOf = null)
  {
    root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex.photos", "face-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    SourceRoot = System.IO.Path.Combine(root, "photos");
    Directory.CreateDirectory(SourceRoot);
    Path = System.IO.Path.Combine(root, "library.sqlite");
    if (copyOf is not null)
    {
      File.Copy(copyOf, Path);
    }

    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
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

    (Intent, _) = LibraryIdentityIntent.Create(
        Path,
        "host_test",
        () => now = now.AddSeconds(1),
        new CombinedIntentEvidence(new IIntentEvidence[] { new PeopleIntentEvidence() }));
  }

  public string Path { get; }

  public string SourceRoot { get; }

  public string Root => root;

  public IntentService Intent { get; }

  public RecordingChangeSink Sink { get; } = new();

  public PeopleService People => people ??= new PeopleService(Path, Sink, startWorker: false) { Intent = Intent };

  public PeopleQueries Queries => queries ??= new PeopleQueries(Path, People);

  /// <summary>A people service that opens the library afresh, as the next start of the engine does.</summary>
  public PeopleService Reopen()
  {
    people?.Dispose();
    people = null;
    queries = null;
    return People;
  }

  /// <summary>A minnex item as a scan writes it, with a capture time when given.</summary>
  public string AddItem(string key, string? capturedAt = null, double aspectRatio = 1.5)
  {
    var row = LibraryTestRecords.AddFile(Path, null, SourceRoot, $"IMG_{key}.jpg", key);
    Execute(
        "UPDATE minnex_items SET captured_at = $at, captured_at_precision = $precision, aspect_ratio = $ratio WHERE id = $id;",
        ("$at", capturedAt),
        ("$precision", capturedAt is null ? null : capturedAt.Length > 10 ? "datetime" : "date"),
        ("$ratio", aspectRatio),
        ("$id", row.MinnexItemId));
    return row.MinnexItemId;
  }

  /// <summary>
  /// Another file copy of a minnex item, <c>IMG_{key}.jpg</c>, joined to it as a merge joins a copy, with no fold of
  /// faces. Returns the file copy's revision, the one its faces are found on.
  /// </summary>
  public string AddCopy(string minnexItemId, string key)
  {
    var row = LibraryTestRecords.AddFile(Path, null, SourceRoot, $"IMG_{key}.jpg", key);
    var survivor = new MinnexItemService(Path).Merge(minnexItemId, row.MinnexItemId, "test");
    FaceStageTests.Require(survivor == minnexItemId, "The minnex item created first keeps its id.");
    return row.RevisionId;
  }

  /// <summary>
  /// Stores a thumbnail artifact row for a minnex item's shown revision (or a specific revision), simulating
  /// <c>Generate Thumbnails</c> having finished for that photo.
  /// </summary>
  public void AddThumbnail(string minnexItemId, string tier = "large", string? revisionId = null, string? filePath = null)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    var revision = revisionId ?? FaceRecords.Scalar(command, "SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId)) as string;
    if (string.IsNullOrEmpty(revision))
    {
      return;
    }

    InsertThumbnailIfMissing(command, revision, tier, filePath ?? $"thumbs/{revision}_{tier}.jpg");
  }

  private static void InsertThumbnailIfMissing(SqliteCommand command, string? revision, string tier = "large", string? filePath = null)
  {
    if (string.IsNullOrEmpty(revision))
    {
      return;
    }

    FaceRecords.Execute(
        command,
        """
        INSERT OR IGNORE INTO thumbnail_artifacts (
          id, revision_id, size_tier, file_path, width, height, file_size_bytes, format,
          generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage
        )
        VALUES (
          $id, $revision, $tier, $path, 1024, 768, 1024, 'jpeg',
          $now, 'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 85, '{}', '{}'
        );
        """,
        ("$id", $"thumb_{revision}_{tier}"),
        ("$revision", revision),
        ("$tier", tier),
        ("$path", filePath ?? $"thumbs/{revision}_{tier}.jpg"),
        ("$now", "2026-09-29T10:00:00.000Z"));
  }

  /// <summary>
  /// A detected face of a minnex item as detection writes it, with its int8 embedding: on the revision the minnex item
  /// shows, recorded as its detection, or found on another file's <paramref name="revisionId"/>.
  /// </summary>
  public string AddFace(string minnexItemId, sbyte[] embedding, double x = 0.5, double y = 0.4, double w = 0.2, double h = 0.25, int px = 120, double score = 0.95, int sharpness = 300, double yaw = 0.05, string? faceId = null, string? revisionId = null)
  {
    faceId ??= $"face_{Interlocked.Increment(ref nextId).ToString("D32", CultureInfo.InvariantCulture)}";
    using var connection = Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var shownRevision = FaceRecords.Scalar(command, "SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId)) as string;
    var revision = revisionId ?? shownRevision;
    InsertThumbnailIfMissing(command, revision);
    if (revisionId is not null)
    {
      InsertThumbnailIfMissing(command, shownRevision);
    }
    FaceRecords.Execute(
        command,
        """
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, picture_width, picture_height, pixel_scale, px, score, sharpness, yaw, detector_model, created_at, updated_at)
        VALUES ($id, $item, CASE WHEN $copy THEN (SELECT file_copy_id FROM file_copy_revisions WHERE id = $revision) END, $revision, 'auto', 'current',
                $x, $y, $w, $h, 1024, 768, 1, $px, $score, $sharpness, $yaw, $detector, $now, $now);
        """,
        ("$id", faceId),
        ("$item", minnexItemId),
        ("$copy", revisionId is null ? 0 : 1),
        ("$revision", revision),
        ("$x", x),
        ("$y", y),
        ("$w", w),
        ("$h", h),
        ("$px", px),
        ("$score", score),
        ("$sharpness", sharpness),
        ("$yaw", yaw),
        ("$detector", DetectFacesStageExecutor.DetectorModelId),
        ("$now", "2026-09-29T10:00:00.000Z"));
    var ordinal = Convert.ToInt64(FaceRecords.Scalar(command, "SELECT ordinal FROM faces WHERE id = $id;", ("$id", faceId)), CultureInfo.InvariantCulture);
    FaceRecords.Execute(
        command,
        "INSERT INTO face_embeddings (face_ordinal, model, vector) VALUES ($ordinal, $model, $vector);",
        ("$ordinal", ordinal),
        ("$model", DetectFacesStageExecutor.EmbeddingModelId),
        ("$vector", FaceRecords.EmbeddingBlob(embedding)));
    if (revisionId is null)
    {
      FaceRecords.Execute(
          command,
          """
          INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detector_model, embedding_model, detected_at)
          VALUES ($item, $revision, 'detected', 1, $detector, $embedding, $now)
          ON CONFLICT (minnex_item_id) DO UPDATE SET face_count = face_count + 1;
          """,
          ("$item", minnexItemId),
          ("$revision", revision),
          ("$detector", DetectFacesStageExecutor.DetectorModelId),
          ("$embedding", DetectFacesStageExecutor.EmbeddingModelId),
          ("$now", "2026-09-29T10:00:00.000Z"));
    }

    transaction.Commit();
    return faceId;
  }

  /// <summary>
  /// An animal face as animal detection writes it: a face of kind animal of a species with an embedding of the animal
  /// model (384 int8 values), on the revision the minnex item shows, with its detection recorded.
  /// </summary>
  public string AddAnimalFace(string minnexItemId, string species, sbyte[] embedding, double x = 0.5, double y = 0.5, double w = 0.4, double h = 0.4, double score = 0.9)
  {
    var faceId = $"face_{Interlocked.Increment(ref nextId).ToString("D32", CultureInfo.InvariantCulture)}";
    using var connection = Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var revision = FaceRecords.Scalar(command, "SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId)) as string;
    InsertThumbnailIfMissing(command, revision);
    FaceRecords.Execute(
        command,
        """
        INSERT INTO faces (id, minnex_item_id, revision_id, detection_source, state, kind, species, box_x, box_y, box_w, box_h, picture_width, picture_height, px, score, detector_model, created_at, updated_at)
        VALUES ($id, $item, $revision, 'auto', 'current', 'animal', $species, $x, $y, $w, $h, 1024, 768, $px, $score, $detector, $now, $now);
        """,
        ("$id", faceId),
        ("$item", minnexItemId),
        ("$revision", revision),
        ("$species", species),
        ("$x", x),
        ("$y", y),
        ("$w", w),
        ("$h", h),
        ("$px", (int)Math.Round(Math.Max(w * 1024, h * 768))),
        ("$score", score),
        ("$detector", DetectPetsStageExecutor.DetectorModelId),
        ("$now", "2026-09-29T10:00:00.000Z"));
    var ordinal = Convert.ToInt64(FaceRecords.Scalar(command, "SELECT ordinal FROM faces WHERE id = $id;", ("$id", faceId)), CultureInfo.InvariantCulture);
    FaceRecords.Execute(
        command,
        "INSERT INTO face_embeddings (face_ordinal, model, vector) VALUES ($ordinal, $model, $vector);",
        ("$ordinal", ordinal),
        ("$model", DetectPetsStageExecutor.EmbeddingModelId),
        ("$vector", FaceRecords.EmbeddingBlob(embedding)));
    FaceRecords.Execute(
        command,
        """
        INSERT INTO pet_detections (minnex_item_id, revision_id, state, crop_count, detector_model, embedding_model, detected_at)
        VALUES ($item, $revision, 'detected', 1, $detector, $embedding, $now)
        ON CONFLICT (minnex_item_id) DO UPDATE SET crop_count = crop_count + 1;
        """,
        ("$item", minnexItemId),
        ("$revision", revision),
        ("$detector", DetectPetsStageExecutor.DetectorModelId),
        ("$embedding", DetectPetsStageExecutor.EmbeddingModelId),
        ("$now", "2026-09-29T10:00:00.000Z"));
    transaction.Commit();
    return faceId;
  }

  /// <summary>Runs the match sweep and then the learn sweep over minnex items, each pass committed as the engine writer commits it.</summary>
  public void Sweep(params string[] minnexItemIds)
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"item_{index}", index, null, null, id)).ToList();
    PipelineEngineTestSupport.RunLaneBatch(new MatchFacesStageExecutor(Path, People), Path, "job_faces", "subtask_match", Minnex.Photos.Pipeline.FaceStageContracts.MatchFacesStageId, items, default);
    PipelineEngineTestSupport.RunLaneBatch(new LearnPeopleStageExecutor(People), Path, "job_faces", "subtask_learn", Minnex.Photos.Pipeline.FaceStageContracts.LearnPeopleStageId, items, default);
  }

  public IntentCommandResult Run(string command, object? payload = null, string[]? targets = null, string surface = "face_review", string? group = null) =>
      Intent.Execute(new IntentCommandRequest(command, targets ?? Array.Empty<string>(), payload is null ? default : JsonSerializer.SerializeToElement(payload), surface, group));

  public IntentValidationException Fails(string command, object? payload, string[]? targets, string field)
  {
    try
    {
      Run(command, payload, targets);
    }
    catch (IntentValidationException exception)
    {
      FaceStageTests.Require(exception.Field == field, $"{command} should fail on {field} but failed on {exception.Field}: {exception.Message}");
      return exception;
    }

    throw new InvalidOperationException($"{command} should fail validation on {field}.");
  }

  public string Person(string name) => Run("people.create", new { name }, surface: "people_page").Created["personId"]!.GetValue<string>();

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
    return result is null or DBNull ? default! : (T)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
  }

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

  public void Execute(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    FaceRecords.Execute(command, sql, parameters);
  }

  public SqliteConnection Open()
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
    connection.Open();
    return connection;
  }

  public void Dispose()
  {
    people?.Dispose();
    SqliteConnection.ClearAllPools();

    // A large database can stay open for a moment after its last connection (a virus scan of the
    // new file); try again briefly rather than leave it behind.
    for (var attempt = 0; attempt < 10 && Directory.Exists(root); attempt++)
    {
      try
      {
        Directory.Delete(root, recursive: true);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        Thread.Sleep(500);
      }
    }
  }
}

/// <summary>Face embeddings of made-up people: each person a random direction, each face that direction plus noise, as int8.</summary>
internal sealed class SyntheticFaces
{
  private readonly int D;
  private readonly Random random;
  private readonly Dictionary<string, float[]> centres = new(StringComparer.Ordinal);

  /// <param name="dimensions">512 for faces of people, 384 for animal faces.</param>
  public SyntheticFaces(int seed, int dimensions = 512)
  {
    random = new Random(seed);
    D = dimensions;
  }

  /// <summary>A face of an identity; two faces of one identity have a cosine near 1 / (1 + dimensions × noise²), different identities near 0.</summary>
  public sbyte[] Face(string identity, double noise = 0.03)
  {
    var centre = Centre(identity);
    var face = centre.Select(value => value + (float)(Gaussian() * noise)).ToArray();
    var stored = new sbyte[D];
    Int8EmbeddingSet.Quantize(face, stored);
    return stored;
  }

  /// <summary>
  /// Makes an identity that looks like another one: its direction has a cosine of <paramref name="likeness"/> with
  /// the other's (one person at two ages, say).
  /// </summary>
  public void LookAlike(string identity, string of, double likeness)
  {
    var other = Centre(of);
    var own = Centre(identity + "\0own");
    var rest = Math.Sqrt(1 - (likeness * likeness));
    centres[identity] = Unit(other.Zip(own, (a, b) => (float)((a * likeness) + (b * rest))).ToArray());
  }

  private float[] Centre(string identity)
  {
    if (!centres.TryGetValue(identity, out var centre))
    {
      centre = Unit(Enumerable.Range(0, D).Select(_ => (float)Gaussian()).ToArray());
      centres[identity] = centre;
    }

    return centre;
  }

  private static float[] Unit(float[] vector)
  {
    var length = Math.Sqrt(vector.Sum(value => (double)value * value));
    return vector.Select(value => (float)(value / length)).ToArray();
  }

  private double Gaussian()
  {
    var u1 = 1.0 - random.NextDouble();
    var u2 = random.NextDouble();
    return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
  }
}
