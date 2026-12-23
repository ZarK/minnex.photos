using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>What a file of a test folder is: a photo of its own, or a copy of one.</summary>
internal enum PlantedKind
{
  /// <summary>A photo of its own.</summary>
  Photo,

  /// <summary>The same bytes as its photo's file, in another folder or under another name.</summary>
  SameBytes,

  /// <summary>Its photo made smaller.</summary>
  Resized,

  /// <summary>Its photo saved again as a JPEG of lower quality.</summary>
  Resaved,

  /// <summary>Its photo turned a quarter, its pixels turned and no orientation tag.</summary>
  Turned,

  /// <summary>The JPEG the camera wrote with its RAW photo: the preview the RAW holds, with the RAW's capture tags.</summary>
  CameraJpeg,

  /// <summary>Its photo cut to its middle: three fifths of the width and of the height.</summary>
  Cropped,
}

/// <summary>A file of a test folder: its full path, the photo it is or belongs to, how it was made and its size in bytes.</summary>
internal sealed record PlantedFile(string Path, string Photo, PlantedKind Kind)
{
  public bool IsCopy => Kind != PlantedKind.Photo;

  public long Size { get; init; }
}

/// <summary>
/// Folders of real photos from the test corpora, with copies planted among them: the same bytes in other folders and
/// under other names, and the same photo made smaller, saved again or turned a quarter.
/// </summary>
internal sealed class PlantedFolder
{
  private readonly string root;
  private readonly string corpora;
  private readonly List<PlantedFile> files = new();

  public PlantedFolder(string root, string repoRoot)
  {
    this.root = root;
    corpora = System.IO.Path.Combine(repoRoot, "testdata", "corpora");
    Directory.CreateDirectory(root);
  }

  public string Path => root;

  public IReadOnlyList<PlantedFile> Files => files;

  /// <summary>Copies a corpus photo into the folder as a photo of its own, named <paramref name="photo"/>.</summary>
  public PlantedFile Photo(string photo, string corpusPath, string relativePath)
  {
    var source = System.IO.Path.Combine(corpora, corpusPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
    if (!File.Exists(source))
    {
      throw new InvalidOperationException($"The test corpus lacks {corpusPath}; materialise the test corpora first.");
    }

    return Add(new PlantedFile(Target(relativePath), photo, PlantedKind.Photo), target => File.Copy(source, target));
  }

  /// <summary>Plants a copy of <paramref name="of"/>, a file of this or another planted folder.</summary>
  public PlantedFile Copy(PlantedFile of, PlantedKind kind, string relativePath) => Add(new PlantedFile(Target(relativePath), of.Photo, kind), target =>
  {
    if (kind == PlantedKind.SameBytes)
    {
      File.Copy(of.Path, target);
      return;
    }

    if (kind == PlantedKind.CameraJpeg)
    {
      WriteCameraJpeg(of.Path, target);
      return;
    }

    LibvipsRuntime.EnsureConfigured();
    using var image = Image.NewFromFile(of.Path);
    switch (kind)
    {
      case PlantedKind.Resized:
        using (var smaller = image.Resize(0.5, kernel: Enums.Kernel.Lanczos3))
        {
          smaller.Jpegsave(target, q: 90);
        }

        break;
      case PlantedKind.Resaved:
        image.Jpegsave(target, q: 70);
        break;
      case PlantedKind.Turned:
        using (var upright = image.Autorot())
        using (var turned = upright.Rot90())
        {
          turned.Jpegsave(target, q: 92);
        }

        break;
      case PlantedKind.Cropped:
        using (var cropped = image.Crop(image.Width / 5, image.Height / 5, image.Width * 3 / 5, image.Height * 3 / 5))
        {
          cropped.Jpegsave(target, q: 90);
        }

        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(kind));
    }
  });

  private PlantedFile Add(PlantedFile file, Action<string> write)
  {
    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file.Path)!);
    write(file.Path);
    var written = file with { Size = new FileInfo(file.Path).Length };
    files.Add(written);
    return written;
  }

  /// <summary>
  /// Writes the preview the RAW holds to <paramref name="target"/> and copies the RAW's camera, time and settings onto it,
  /// as the test corpus derives its RAW+JPEG pair. Skips the group when exiftool is not on the PATH.
  /// </summary>
  internal static void WriteCameraJpeg(string raw, string target)
  {
    using (var output = File.Create(target))
    {
      using var preview = StartExiftool("-b", "-PreviewImage", raw);
      preview.StandardOutput.BaseStream.CopyTo(output);
      EndExiftool(preview, $"exiftool reads the preview of {raw}");
    }

    Require(new FileInfo(target).Length > 0, $"{raw} holds a preview.");
    using var tags = StartExiftool(
        "-overwrite_original", "-q", "-q", "-tagsfromfile", raw,
        "-IFD0:Make", "-IFD0:Model", "-ExifIFD:DateTimeOriginal", "-ExifIFD:ExposureTime", "-ExifIFD:FNumber", "-ExifIFD:ISO", "-ExifIFD:FocalLength",
        target);
    tags.StandardOutput.ReadToEnd();
    EndExiftool(tags, $"exiftool copies the capture tags of {raw}");
  }

  private static Process StartExiftool(params string[] arguments)
  {
    var start = new ProcessStartInfo("exiftool") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    try
    {
      return Process.Start(start)!;
    }
    catch (System.ComponentModel.Win32Exception)
    {
      throw new GroupSkippedException("exiftool on the PATH");
    }
  }

  private static void EndExiftool(Process tool, string what)
  {
    var error = tool.StandardError.ReadToEnd();
    tool.WaitForExit();
    Require(tool.ExitCode == 0, $"{what}: {error}");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private string Target(string relativePath) => System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar)));
}

/// <summary>
/// One minnex item as the library database holds it at one moment: the file it shows, whether its shown file has a
/// preview, its sensitivity check (1 checked, 0 waiting, -1 none yet), whether it has merged values and among them a place.
/// </summary>
internal sealed record SnapshotPhoto(string Id, long Ordinal, string ShownFileCopyId, bool HasThumbnail, int Assessed, bool Merged, bool HasPlace);

/// <summary>
/// One work item of a job: its step, the minnex item and file it ran for, how it ended, and when its last run started
/// (before it read anything) and ended, by the engine's clock.
/// </summary>
internal sealed record SnapshotWork(string Stage, string? MinnexItemId, string? FileCopyId, string State, string? Output, string? CompletedAt, string? StartedAt)
{
  /// <summary>
  /// Whether the step did its work for the item: it ended (completed or failed) and did not say it skipped the item.
  /// A step that leaves a file to the photo it belongs to either makes no work item for it or says so in its output.
  /// </summary>
  public bool DidWork => State is "completed" or "failed" && !Skipped;

  public bool Skipped => Output is { } output && JsonNode.Parse(output) is JsonObject fields && fields.ContainsKey("skipped");

  public bool Ended => State is "completed" or "failed" or "blocked";
}

/// <summary>The library database at one moment, read in one transaction.</summary>
internal sealed record LibrarySnapshot(
    IReadOnlyDictionary<string, SnapshotPhoto> Photos,
    IReadOnlyDictionary<string, string> PhotoOfFile,
    IReadOnlyDictionary<string, string> FileOfPath,
    IReadOnlyList<SnapshotWork> Work,
    string JobState,
    bool Undone)
{
  public string? PhotoOf(PlantedFile file) =>
      FileOfPath.TryGetValue(EngineImportLibrary.PathKey(file.Path), out var copy) && PhotoOfFile.TryGetValue(copy, out var photo) ? photo : null;

  public IEnumerable<SnapshotWork> WorkOf(string stage) => Work.Where(work => work.Stage == stage);
}

/// <summary>What the Library showed at one moment, and the library database right after it.</summary>
internal sealed record LibrarySample(double Seconds, long ItemCount, IReadOnlySet<string> InView, LibrarySnapshot Database);

/// <summary>
/// A library the engine makes itself: the sidecar built next to the tests runs with the installed tools and models on a
/// library of its own and imports folders of real photos, and the test watches the Library and the library database
/// while it works.
/// </summary>
internal sealed class EngineImportLibrary : IAsyncDisposable
{
  private readonly string databasePath;
  private readonly IntentSidecarProcess sidecar;
  private readonly Dictionary<long, string> idOfOrdinal = new();

  private EngineImportLibrary(string databasePath, IntentSidecarProcess sidecar)
  {
    this.databasePath = databasePath;
    this.sidecar = sidecar;
  }

  public HttpClient Http => sidecar.Http;

  public string DatabasePath => databasePath;

  /// <summary>Starts the engine on a new library under <paramref name="root"/>, with the photos to import in its photos folder.</summary>
  public static async Task<EngineImportLibrary> StartAsync(string root, IReadOnlyDictionary<string, string>? environment = null)
  {
    var databasePath = Path.Combine(root, "library", LibraryLocation.DatabaseFileName);
    Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
    Directory.CreateDirectory(PhotosOf(root));
    var sidecar = await IntentSidecarProcess.StartAsync(databasePath, PhotosOf(root), productionTools: true, environment);
    return new EngineImportLibrary(databasePath, sidecar);
  }

  /// <summary>Where the folders to import go.</summary>
  public static string PhotosOf(string root) => Path.Combine(root, "photos");

  public static string PathKey(string path) => Path.GetFullPath(path).Replace('\\', '/').ToUpperInvariant();

  public string Output => sidecar.Output;

  /// <summary>Starts an import of the folder as the Add photos sheet does; returns its job.</summary>
  public async Task<string> ImportAsync(string folder)
  {
    using var response = await Http.PostAsJsonAsync("/api/app/imports", new { folders = new[] { folder }, online = false, speed = "normal" });
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The import of {folder} starts: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!["jobId"]!.GetValue<string>();
  }

  /// <summary>
  /// Reads the Library and the library database every <paramref name="every"/> while the job runs, until it ended and
  /// no job has run for three seconds. Each sample reads the Library first and the database right after it.
  /// </summary>
  public async Task<IReadOnlyList<LibrarySample>> WatchAsync(string jobId, TimeSpan limit, TimeSpan? every = null)
  {
    var samples = new List<LibrarySample>();
    var clock = Stopwatch.StartNew();
    TimeSpan? quietSince = null;
    while (true)
    {
      var sample = await SampleAsync(jobId, clock.Elapsed.TotalSeconds);
      samples.Add(sample);
      var anyUnfinished = Scalar("SELECT COUNT(*) FROM jobs WHERE state IN ('creating', 'pending', 'running', 'paused', 'resuming', 'cancelling');") > 0;
      quietSince = anyUnfinished ? null : quietSince ?? clock.Elapsed;
      if (quietSince is { } quiet && clock.Elapsed - quiet >= TimeSpan.FromSeconds(3))
      {
        return samples;
      }

      Require(clock.Elapsed < limit, $"The import {jobId} and the work after it end within {limit.TotalMinutes:F0} minutes; the import is {sample.Database.JobState}. Engine output:\n{Tail(Output)}");
      await Task.Delay(every ?? TimeSpan.FromMilliseconds(150));
    }
  }

  /// <summary>The Library as it is now, then the library database.</summary>
  private async Task<LibrarySample> SampleAsync(string jobId, double seconds)
  {
    using var response = await Http.PostAsync("/api/app/query", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The Library answers: {(int)response.StatusCode} {body}");
    var query = JsonNode.Parse(body)!;
    var itemCount = query["itemCount"]!.GetValue<long>();
    var members = query["columns"]?["members"]?.AsArray().Select(value => value!.GetValue<long>()).ToArray() ?? Array.Empty<long>();
    var database = Snapshot(jobId);
    foreach (var photo in database.Photos.Values)
    {
      idOfOrdinal[photo.Ordinal] = photo.Id;
    }

    var inView = members.Select(ordinal => idOfOrdinal.TryGetValue(ordinal, out var id) ? id : $"ordinal:{ordinal}").ToHashSet(StringComparer.Ordinal);
    return new LibrarySample(seconds, itemCount, inView, database);
  }

  /// <summary>The library database now, in one read transaction, with the work items of <paramref name="jobId"/>.</summary>
  public LibrarySnapshot Snapshot(string jobId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var transaction = connection.BeginTransaction(deferred: true);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.Parameters.AddWithValue("$job", jobId);
    var photos = new Dictionary<string, SnapshotPhoto>(StringComparer.Ordinal);
    command.CommandText = """
        SELECT m.id, m.ordinal, m.canonical_file_copy_id,
               EXISTS (SELECT 1 FROM thumbnail_artifacts AS t WHERE t.revision_id = m.shown_revision_id),
               COALESCE((SELECT s.assessed FROM item_sensitivity AS s WHERE s.minnex_item_id = m.id), -1),
               EXISTS (SELECT 1 FROM effective_values AS e WHERE e.minnex_item_id = m.id),
               EXISTS (SELECT 1 FROM effective_values AS e WHERE e.minnex_item_id = m.id AND e.latitude IS NOT NULL)
        FROM minnex_items AS m WHERE m.state = 'active';
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        photos[reader.GetString(0)] = new SnapshotPhoto(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3) == 1, (int)reader.GetInt64(4), reader.GetInt64(5) == 1, reader.GetInt64(6) == 1);
      }
    }

    var photoOfFile = new Dictionary<string, string>(StringComparer.Ordinal);
    var fileOfPath = new Dictionary<string, string>(StringComparer.Ordinal);
    command.CommandText = """
        SELECT c.id, c.minnex_item_id, l.root_path, c.relative_path
        FROM file_copies AS c JOIN source_folder_locations AS l ON l.source_folder_id = c.source_folder_id
        WHERE c.state = 'present';
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        photoOfFile[reader.GetString(0)] = reader.GetString(1);
        fileOfPath[PathKey(Path.Combine(reader.GetString(2), reader.GetString(3)))] = reader.GetString(0);
      }
    }

    var work = new List<SnapshotWork>();
    command.CommandText = """
        SELECT s.stage_id, i.minnex_item_id, d.file_copy_id, i.state, i.output_fields, i.completed_at, i.started_at
        FROM job_subtask_items AS i
        JOIN job_subtasks AS s ON s.id = i.subtask_id
        LEFT JOIN discovered_files AS d ON d.id = i.discovered_file_id
        WHERE i.job_id = $job;
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        work.Add(new SnapshotWork(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6)));
      }
    }

    command.CommandText = "SELECT COALESCE((SELECT state FROM jobs WHERE id = $job), 'gone');";
    var jobState = (string)command.ExecuteScalar()!;
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'import_undos');";
    var undone = false;
    if ((long)command.ExecuteScalar()! == 1)
    {
      command.CommandText = "SELECT EXISTS (SELECT 1 FROM import_undos WHERE job_id = $job);";
      undone = (long)command.ExecuteScalar()! == 1;
    }

    return new LibrarySnapshot(photos, photoOfFile, fileOfPath, work, jobState, undone);
  }

  /// <summary>The steps of a job.</summary>
  public IReadOnlyList<string> StagesOf(string jobId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT stage_id FROM job_subtasks WHERE job_id = $job ORDER BY stage_id;";
    command.Parameters.AddWithValue("$job", jobId);
    var stages = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      stages.Add(reader.GetString(0));
    }

    return stages;
  }

  public string? Text(string sql, params (string Name, object Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    return command.ExecuteScalar() as string;
  }

  public long Scalar(string sql, params (string Name, object Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
  }

  public static string Tail(string output) => output.Length <= 6_000 ? output : output[^6_000..];

  public async ValueTask DisposeAsync()
  {
    await sidecar.StopAsync();
    sidecar.Dispose();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
