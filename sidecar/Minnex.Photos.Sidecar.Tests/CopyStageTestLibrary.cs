using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// A library for the copy, merge, burst and similarity stages: a real database with the library
/// schema, file copies seeded the way a scan writes them, their resolved values and hashes as the
/// earlier stages store them, capture facts held in memory, and the intent and minnex item services
/// wired over the identity records. Stages run through their lanes and commit like the engine.
/// </summary>
internal sealed class CopyStageTestLibrary : IDisposable
{
  public const string JobId = "job_copies";
  private readonly string root;
  private DateTimeOffset now = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);
  private int nextIndex;

  public CopyStageTestLibrary()
  {
    root = Path.Combine(System.IO.Path.GetTempPath(), "minnex.photos", "copy-stage-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    DatabasePath = Path.Combine(root, "library.sqlite");
    PhotosRoot = Path.Combine(root, "Photos");
    using (var connection = Open(SqliteOpenMode.ReadWriteCreate))
    {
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

    LibraryTestRecords.EnsureJob(
        DatabasePath,
        JobId,
        CopyStageContracts.DetectDuplicatesStageId.Value,
        CopyStageContracts.FuseMetadataStageId.Value,
        CopyStageContracts.ChooseVisualCopyStageId.Value,
        CopyStageContracts.DetectStacksStageId.Value,
        CopyStageContracts.FindSimilarStageId.Value,
        CopyStageContracts.JoinNearDuplicatesStageId.Value);
    Evidence = new CopiesIntentEvidence();
    (Intent, MinnexItems) = LibraryIdentityIntent.Create(DatabasePath, "host_test", Clock, Evidence);
  }

  public string DatabasePath { get; }

  public string PhotosRoot { get; }

  public IntentService Intent { get; }

  public MinnexItemService MinnexItems { get; }

  public CopiesIntentEvidence Evidence { get; }

  public TestCaptureSource Captures { get; } = new();

  public CopyChangeRecorder Changes { get; } = new();

  /// <summary>The derivations the copy sweeps ask the engine for.</summary>
  public EngineDerivationRequests Derivations { get; } = new();

  public DateTimeOffset Clock()
  {
    now = now.AddSeconds(1);
    return now;
  }

  /// <summary>
  /// A new file found by the job's scan, in its own minnex item <c>minnex_item_{key}</c>, with its
  /// resolved values, hashes and capture facts. Returns the work item the file gives a stage.
  /// </summary>
  public PipelineWorkItem AddFile(string key, string relativePath, FileCopyCapture? capture = null, ResolvedValuesSeed? values = null, string? contentHash = null, long? dhash = null)
  {
    var file = LibraryTestRecords.AddFile(DatabasePath, JobId, PhotosRoot, relativePath, key: key);
    var seed = values ?? new ResolvedValuesSeed();
    if (capture is not null)
    {
      Captures.Set(file.RevisionId, capture);
      seed = seed with
      {
        CapturedAt = seed.CapturedAt ?? capture.Time.Local?[..Math.Min(19, capture.Time.Local.Length)],
        CapturedAtPrecision = seed.CapturedAtPrecision ?? capture.Time.Precision switch
        {
          CapturePrecision.Datetime or CapturePrecision.Date or CapturePrecision.Month or CapturePrecision.Year => capture.Time.Precision,
          _ => null,
        },
        Width = seed.Width ?? capture.Profile.Pixels?[0],
        Height = seed.Height ?? capture.Profile.Pixels?[1],
        CameraMake = seed.CameraMake ?? capture.Profile.Make,
        CameraModel = seed.CameraModel ?? capture.Profile.Model,
      };
    }

    Execute(
        """
        INSERT INTO file_copy_resolutions (
            revision_id, captured_at, captured_at_precision, latitude, longitude, camera_make, camera_model, lens_model,
            width, height, aspect_ratio, duration_seconds, orientation, title, description, keywords, aperture, exposure_time, iso,
            focal_length, flash_fired, display_name, resolution_version, resolved_at)
        VALUES ($revisionId, $capturedAt, $precision, $latitude, $longitude, $make, $model, $lens,
            $width, $height, $aspect, $duration, $orientation, $title, $description, $keywords, $aperture, $exposureTime, $iso,
            $focalLength, $flashFired, $displayName, 'test', $now);
        """,
        ("$revisionId", file.RevisionId),
        ("$capturedAt", seed.CapturedAt),
        ("$precision", seed.CapturedAtPrecision),
        ("$latitude", seed.Latitude),
        ("$longitude", seed.Longitude),
        ("$make", seed.CameraMake),
        ("$model", seed.CameraModel),
        ("$lens", seed.Lens),
        ("$width", seed.Width),
        ("$height", seed.Height),
        ("$aspect", seed.Width is > 0 && seed.Height is > 0 ? (double)seed.Width.Value / seed.Height.Value : null),
        ("$duration", seed.DurationSeconds),
        ("$orientation", seed.Orientation),
        ("$title", seed.Title),
        ("$description", seed.Description),
        ("$keywords", seed.Keywords is null ? null : JsonSerializer.Serialize(seed.Keywords)),
        ("$aperture", seed.Aperture),
        ("$exposureTime", seed.ExposureTime),
        ("$iso", seed.Iso),
        ("$focalLength", seed.FocalLength),
        ("$flashFired", seed.FlashFired),
        ("$displayName", Path.GetFileNameWithoutExtension(relativePath)),
        ("$now", LibraryTestRecords.SeededAt));
    if (contentHash is not null)
    {
      Execute(
          """
          INSERT INTO fingerprints (revision_id, content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, hashed_at)
          VALUES ($revisionId, $blob, $hex, 0, 'complete', 1, $now);
          """,
          ("$revisionId", file.RevisionId),
          ("$blob", Convert.FromHexString(contentHash.PadLeft(64, '0'))),
          ("$hex", contentHash.PadLeft(64, '0')),
          ("$now", LibraryTestRecords.SeededAt));
    }

    if (dhash is not null)
    {
      Execute(
          "INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, hashed_at) VALUES ($revisionId, $dhash, 0, 1, $now);",
          ("$revisionId", file.RevisionId),
          ("$dhash", dhash.Value),
          ("$now", LibraryTestRecords.SeededAt));
    }

    return new PipelineWorkItem($"item_{key}", nextIndex++, file.DiscoveredFilePath, file.DiscoveredFileId, file.MinnexItemId);
  }

  /// <summary>A work item of an enrichment job for a minnex item.</summary>
  public PipelineWorkItem ItemFor(string minnexItemId) => new($"item_{minnexItemId}_{nextIndex}", nextIndex++, null, null, minnexItemId);

  public FuseMetadataStageExecutor FuseStage() => new(DatabasePath, MinnexItems, Captures, Changes, Clock, Derivations);

  public ChooseVisualCopyStageExecutor ChooseVisualCopyStage() => new(DatabasePath, MinnexItems, Changes, Clock, Derivations);

  public DetectDuplicatesStageExecutor DuplicatesStage() => new(DatabasePath, MinnexItems, Captures, Changes, Clock, Derivations);

  public JoinNearDuplicatesStageExecutor NearStage() => new(DatabasePath, MinnexItems, Captures, Changes, Clock);

  public TestPickReadings Readings { get; } = new();

  public DetectStacksStageExecutor StacksStage() => new(DatabasePath, Readings, Changes, Clock);

  public FindStackLevelsStageExecutor LevelsStage() => new(DatabasePath, Readings, Changes, Clock);

  private int embeddingReads;

  /// <summary>Stores the image embedding of a minnex item as the image model stage reads it; each store is a new read.</summary>
  public void SetEmbedding(string minnexItemId, sbyte[] embedding, string modelId = "test-model")
  {
    embeddingReads++;
    Execute(
        """
        INSERT INTO image_embeddings (minnex_item_id, state, model_id, dimension, embedding, source_revision_id, source_tier, stage_version, read_at)
        VALUES ($id, 'read', $model, $dimension, $embedding, 'revision', 'large', 1, $readAt)
        ON CONFLICT (minnex_item_id) DO UPDATE SET model_id = excluded.model_id, dimension = excluded.dimension,
            embedding = excluded.embedding, read_at = excluded.read_at;
        """,
        ("$id", minnexItemId),
        ("$model", modelId),
        ("$dimension", embedding.Length),
        ("$embedding", embedding.Select(value => unchecked((byte)value)).ToArray()),
        ("$readAt", string.Create(CultureInfo.InvariantCulture, $"2026-09-29T10:00:{embeddingReads % 60:D2}.{embeddingReads:D3}Z")));
  }

  /// <summary>Seeds a read face expression on a file copy's active revision so face-expression veto tests exercise the real query.</summary>
  public void SetFaceExpression(string key, int turn, int smile = 60, int pictureWidth = 1024, int pictureHeight = 768)
  {
    var itemId = $"minnex_item_{key}";
    var copyId = $"file_copy_{key}";
    var revisionId = $"{FileCopyRevisions.IdPrefix}{key}";
    var faceId = $"face_{key}";
    Execute(
        """
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, px, score, detector_model, picture_width, picture_height, created_at, updated_at)
        VALUES ($faceId, $itemId, $copyId, $revisionId, 'auto', 'current', 0.40, 0.30, 0.20, 0.20, 120, 0.95, 'test', $w, $h, $now, $now);
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at)
        VALUES ($itemId, $revisionId, 'detected', 1, $now);
        INSERT INTO face_readings (minnex_item_id, revision_id, detected_at, attributes_state, expression_state, read_at)
        VALUES ($itemId, $revisionId, $now, 'read', 'read', $now);
        INSERT INTO face_expressions (face_id, model, state, blink_left, blink_right, smile, sideways, up, turn, tilt, read_at)
        VALUES ($faceId, 'test', 'read', 5, 5, $smile, 8, -10, $turn, 4, $now);
        """,
        ("$faceId", faceId),
        ("$itemId", itemId),
        ("$copyId", copyId),
        ("$revisionId", revisionId),
        ("$w", pictureWidth),
        ("$h", pictureHeight),
        ("$smile", smile),
        ("$turn", turn),
        ("$now", LibraryTestRecords.SeededAt));
  }

  /// <summary>
  /// Stores a picture as the large tier of a file copy's active revision, with the dHash the thumbnail
  /// stage records for it. Returns the dHash.
  /// </summary>
  public long SetTier(string key, NetVips.Image picture)
  {
    var tiers = Path.Combine(root, "tiers");
    Directory.CreateDirectory(tiers);
    var path = Path.Combine(tiers, $"{key}.jpg");
    picture.WriteToFile(path, new NetVips.VOption { { "Q", 92 } });
    var dhash = PerceptualHash.ComputeDhash(PerceptualPixels.From(picture, CancellationToken.None).DhashPixels);
    var revisionId = $"{FileCopyRevisions.IdPrefix}{key}";
    Execute(
        """
        INSERT INTO thumbnail_artifacts (
            id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
            decode_path, encode_path, quality, settings, source_lineage)
        VALUES ($id, $revisionId, 'large', $path, $width, $height, $size, 'jpeg', $now, 'derived_thumbnail',
            'libvips-still', 'libvips-jpeg', 92, '{}', '{}')
        ON CONFLICT (revision_id, size_tier) DO UPDATE SET file_path = excluded.file_path, width = excluded.width, height = excluded.height;
        INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, hashed_at) VALUES ($revisionId, $dhash, 0, 1, $now)
        ON CONFLICT (revision_id) DO UPDATE SET dhash = excluded.dhash;
        """,
        ("$id", $"tier_{key}"),
        ("$revisionId", revisionId),
        ("$path", path),
        ("$width", picture.Width),
        ("$height", picture.Height),
        ("$size", new FileInfo(path).Length),
        ("$dhash", dhash),
        ("$now", LibraryTestRecords.SeededAt));
    return dhash;
  }

  /// <summary>
  /// A gray picture of one scene per seed: a few large light and dark shapes, as a photo has, under
  /// fine texture and noise, so it is never flat and its dHash follows the shapes.
  /// </summary>
  public static NetVips.Image Scene(int width, int height, int seed, (int X, int Y, int Size, int Seed)? patch = null)
  {
    var random = new Random(seed);
    var waves = Enumerable.Range(0, 6).Select(_ => (fx: random.NextDouble() * 0.12, fy: random.NextDouble() * 0.12, phase: random.NextDouble() * 6)).ToArray();
    var shapes = Enumerable.Range(0, 5)
        .Select(_ => (x: random.NextDouble() * width, y: random.NextDouble() * height, sigma: (0.1 + (random.NextDouble() * 0.2)) * width, amplitude: (random.NextDouble() * 140) - 70))
        .ToArray();
    var pixels = new byte[width * height];
    for (var y = 0; y < height; y++)
    {
      for (var x = 0; x < width; x++)
      {
        var shape = shapes.Sum(blob => blob.amplitude * Math.Exp(-(((x - blob.x) * (x - blob.x)) + ((y - blob.y) * (y - blob.y))) / (2 * blob.sigma * blob.sigma)));
        var value = waves.Sum(wave => Math.Sin((wave.fx * x) + (wave.fy * y) + wave.phase));
        pixels[(y * width) + x] = (byte)Math.Clamp(128 + shape + (12 * value) + (random.NextDouble() * 16), 0, 255);
      }
    }

    if (patch is { } moved)
    {
      var other = new Random(moved.Seed);
      for (var y = moved.Y; y < Math.Min(height, moved.Y + moved.Size); y++)
      {
        for (var x = moved.X; x < Math.Min(width, moved.X + moved.Size); x++)
        {
          pixels[(y * width) + x] = (byte)other.Next(0, 256);
        }
      }
    }

    return NetVips.Image.NewFromMemory(pixels, width, height, 1, NetVips.Enums.BandFormat.Uchar);
  }

  /// <summary>Runs a stage's lane over the items and commits the batch, as the engine does.</summary>
  public IReadOnlyList<StageItemResult> Run(IBatchStageExecutor stage, params PipelineWorkItem[] items) =>
      PipelineEngineTestSupport.RunLaneBatch(
          stage,
          DatabasePath,
          JobId,
          LibraryTestRecords.SubtaskId(JobId, stage.StageId.Value),
          stage.StageId,
          items,
          JsonDocument.Parse("{}").RootElement);

  public IntentCommandResult Command(string command, object? payload, params string[] targets) =>
      Intent.Execute(IntentTestLibrary.Request(command, payload, targets, surface: "photo_view"));

  public SqliteConnection Open(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = mode, Pooling = false }.ToString());
    connection.Open();
    return connection;
  }

  public T? Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var result = command.ExecuteScalar();
    return result is null or DBNull ? default : (T)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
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
      rows.Add(reader.IsDBNull(0) ? "null" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
    }

    return rows;
  }

  public void Execute(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    command.ExecuteNonQuery();
  }

  /// <summary>Writes the look-alikes of a minnex item, as the similarity sweep stores them.</summary>
  public void SetSimilar(string minnexItemId, long? group, params (string MinnexItemId, float Cosine)[] neighbors)
  {
    using var connection = Open();
    var ordinals = neighbors.Select(neighbor => (Ordinal: OrdinalOf(connection, neighbor.MinnexItemId), neighbor.Cosine)).ToArray();
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, near_duplicate_group, found_at)
        VALUES ($id, 'test-model', 'revision', $neighbors, $group, $now)
        ON CONFLICT (minnex_item_id) DO UPDATE SET neighbors = excluded.neighbors, near_duplicate_group = excluded.near_duplicate_group;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$neighbors", SimilarItemsStore.Encode(ordinals.Select(entry => (entry.Ordinal, entry.Cosine)).ToArray()));
    command.Parameters.AddWithValue("$group", group is null ? DBNull.Value : group.Value);
    command.Parameters.AddWithValue("$now", LibraryTestRecords.SeededAt);
    command.ExecuteNonQuery();
  }

  public long OrdinalOf(string minnexItemId)
  {
    using var connection = Open();
    return OrdinalOf(connection, minnexItemId);
  }

  private static long OrdinalOf(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT ordinal FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(root);

  /// <summary>
  /// The capture facts of one file copy, from a camera with a model unless said otherwise. Like the frame signals of
  /// a file's DateTimeOriginal, the frame moment follows a camera-source time whatever the origin.
  /// </summary>
  public static FileCopyCapture Capture(
      string? time = "2020-06-03T14:03:22",
      string? subsecond = null,
      string source = CaptureTimeSource.Camera,
      bool standIn = false,
      string precision = CapturePrecision.Datetime,
      string format = "jpeg",
      string kind = CaptureProfiles.PhotoKind,
      int width = 4000,
      int height = 3000,
      string origin = CaptureOrigins.Camera,
      string? make = "Canon",
      string? model = "Canon EOS 5D",
      string? sourceKey = null,
      string sourceKind = "camera",
      FrameMoment? moment = null,
      bool momentFromTime = true,
      FrameCounters? counters = null,
      string? contentId = null,
      string? burstId = null,
      CaptureExposure? exposure = null,
      int? offset = null,
      bool utc = false)
  {
    var local = time is null ? null
        : precision == CapturePrecision.Datetime ? time + (subsecond is null ? string.Empty : "." + subsecond)
        : time[..10];
    var captureTime = time is null
        ? FileCaptureTime.None
        : new FileCaptureTime(local, offset ?? (utc ? 0 : null), utc, precision, source, source == CaptureTimeSource.Camera ? "ExifIFD:DateTimeOriginal" : null, standIn, subsecond, null);
    var frameMoment = moment ?? (momentFromTime && time is not null && source == CaptureTimeSource.Camera && !standIn && precision == CapturePrecision.Datetime ? new FrameMoment(time[..19], subsecond) : null);
    var profile = new CaptureProfile(
        CaptureProfiles.MappingVersion,
        format,
        kind,
        width > 0 && height > 0 ? new[] { width, height } : null,
        make,
        model,
        null,
        null,
        null,
        null,
        Array.Empty<string>(),
        origin,
        null,
        make is not null || model is not null,
        exposure,
        null,
        sourceKey ?? model ?? "No camera data",
        sourceKind);
    return new FileCopyCapture(profile, new FrameSignals(frameMoment, counters ?? new FrameCounters(null, null, null), contentId, burstId, null, model, exposure), captureTime);
  }
}

/// <summary>The resolved values seeded for a file copy's revision.</summary>
internal sealed record ResolvedValuesSeed(
    string? CapturedAt = null,
    string? CapturedAtPrecision = null,
    double? Latitude = null,
    double? Longitude = null,
    string? CameraMake = null,
    string? CameraModel = null,
    string? Lens = null,
    int? Width = null,
    int? Height = null,
    string? Title = null,
    string? Description = null,
    string[]? Keywords = null,
    double? Aperture = null,
    int? Iso = null,
    double? ExposureTime = null,
    double? FocalLength = null,
    int? FlashFired = null,
    double? DurationSeconds = null,
    int? Orientation = null);

/// <summary>Capture facts held in memory by revision id.</summary>
internal sealed class TestCaptureSource : IFileCopyCaptureSource
{
  private readonly Dictionary<string, FileCopyCapture> captures = new(StringComparer.Ordinal);

  public int Reads { get; private set; }

  public void Set(string revisionId, FileCopyCapture capture) => captures[revisionId] = capture;

  public IReadOnlyDictionary<string, FileCopyCapture> Read(SqliteConnection connection, IReadOnlyCollection<string> revisionIds, CancellationToken cancellationToken)
  {
    Reads += revisionIds.Count;
    return revisionIds.Where(captures.ContainsKey).ToDictionary(id => id, id => captures[id], StringComparer.Ordinal);
  }
}

/// <summary>The library changes a stage published.</summary>
internal sealed class CopyChangeRecorder : ILibraryChangeSink
{
  private readonly List<LibraryChange> changes = new();

  public IReadOnlyList<LibraryChange> Changes
  {
    get
    {
      lock (changes)
      {
        return changes.ToArray();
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

  public void Clear()
  {
    lock (changes)
    {
      changes.Clear();
    }
  }
}

/// <summary>Pick scores, sharpness and faces held in memory by minnex item id.</summary>
internal sealed class TestPickReadings : IItemReadings
{
  public Dictionary<string, double> Scores { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, ItemSharpness> SharpnessOf { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, IReadOnlyList<StackFace>> FaceLists { get; } = new(StringComparer.Ordinal);

  public IReadOnlyDictionary<string, double> PickScores(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null) =>
      minnexItemIds.Where(Scores.ContainsKey).ToDictionary(id => id, id => Scores[id], StringComparer.Ordinal);

  public IReadOnlyDictionary<string, ItemSharpness> Sharpness(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds) =>
      (minnexItemIds ?? SharpnessOf.Keys).Where(SharpnessOf.ContainsKey).ToDictionary(id => id, id => SharpnessOf[id], StringComparer.Ordinal);

  public IReadOnlyDictionary<string, IReadOnlyList<StackFace>> Faces(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null) =>
      minnexItemIds.Where(FaceLists.ContainsKey).ToDictionary(id => id, id => FaceLists[id], StringComparer.Ordinal);
}
