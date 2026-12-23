using System.Globalization;
using System.Net;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using static ThumbnailTestSupport;

/// <summary>
/// A library is its folder: the library database and the previews the engine made next to it. Moved to another
/// folder, or made before the library kept the places of its previews relative to its folder, the library shows every
/// preview from where it is now and makes none of them again. Each test makes a library in place, with the photos
/// outside its folder, and starts the engine on it.
/// </summary>
internal static class LibraryMoveTests
{
  /// <summary>The name of the job that brings the previews of a library made before up to date, as Activity shows it.</summary>
  private const string RepairJobName = "Updating preview path references";

  private static readonly string[] Tiers = { ThumbnailTiers.Small, ThumbnailTiers.Medium, ThumbnailTiers.Large, ThumbnailTiers.Display };

  private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

  private static void Require(bool condition, string message) =>
          ThumbnailTestSupport.Require(condition, message);

  public static async Task RunAsync()
  {
    await AMovedLibraryShowsEveryPreviewWithoutMakingItAgainAsync();
    await ALibraryMadeBeforeIsRepairedOnceAtStartAndThenMovesAsync();
    await ARepairStoppedPartWayEndsTheSameAtTheNextStartAsync();
    await ALibraryCopiedBeforeItWasRepairedShowsItsOwnPreviewsAsync();
    await UndoingAnImportAfterAMoveDeletesItsPreviewsAsync();
    await ABlockedUndoAnswersWithTheTableAndKeepsTheImportAsync();
    await AMovedLibraryFindsItsPreviewsInTheCacheAsync();
  }

  /// <summary>
  /// A library whose previews are in the cache folder (the default) keeps its part of the cache when it moves: its
  /// previews were moved there from the library folder at the first start, and are served byte for byte after the move.
  /// </summary>
  private static async Task AMovedLibraryFindsItsPreviewsInTheCacheAsync()
  {
    using var library = await PreviewLibrary.CreateAsync("cache_a", "cache_b");
    library.KeepPreviewsInLibrary(false);
    var before = library.Rows();
    // One computer: the same OS folders before and after the move.
    var system = library.Folder + ".computer";
    var computer = new Dictionary<string, string>
    {
      ["LOCALAPPDATA"] = Path.Combine(system, "local"),
      ["XDG_CACHE_HOME"] = Path.Combine(system, "cache"),
      ["XDG_STATE_HOME"] = Path.Combine(system, "state"),
    };
    string cache;
    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos, environment: computer))
    {
      Require(sidecar.Output.Contains("Moved the previews", StringComparison.Ordinal), "The previews move from the library folder to the cache at the start.");
      using var folders = await GetJsonAsync(sidecar, "/api/app/library-folders");
      cache = folders.RootElement.GetProperty("cache").GetString()!;
      await RequireEveryPreviewServedAsync(sidecar, library, "from the cache");
      await sidecar.StopAsync();
    }

    Require(library.CacheFiles().Count == 0 && Directory.EnumerateFiles(Path.Combine(cache, "thumbnails"), "*", SearchOption.AllDirectories).Count() == library.FilesBefore.Count, "Every preview moved from the library folder to its part of the cache.");
    library.MoveTo("moved");
    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos, environment: computer))
    {
      using var folders = await GetJsonAsync(sidecar, "/api/app/library-folders");
      Require(folders.RootElement.GetProperty("cache").GetString() == cache, $"The moved library keeps its part of the cache; got {folders.RootElement.GetProperty("cache").GetString()}, expected {cache}.");
      await RequireEveryPreviewServedAsync(sidecar, library, "from the cache after the library moved");
      await sidecar.StopAsync();
    }

    Require(library.Rows().SequenceEqual(before), "No preview is made again after the library moved.");
  }

  /// <summary>
  /// A library moved to another folder serves the small, medium and large previews and the display image of every
  /// photo, byte for byte, and makes none of them again.
  /// </summary>
  private static async Task AMovedLibraryShowsEveryPreviewWithoutMakingItAgainAsync()
  {
    using var library = await PreviewLibrary.CreateAsync("move_a", "move_b");
    var before = library.Rows();
    library.MoveTo("moved");

    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      await RequireEveryPreviewServedAsync(sidecar, library, "after the library moved");
      await sidecar.StopAsync();
    }

    Require(library.Rows().SequenceEqual(before), "No preview is made again after the library moved: every preview row stays as it was.");
    Require(library.CacheFiles().SetEquals(library.FilesBefore), "No preview file is added to or taken from the moved library.");
  }

  /// <summary>
  /// A library whose previews name their full paths, as libraries made before kept them, is repaired once at start by a
  /// job that Activity shows: no full path into the library folder remains, a path outside the library is kept and
  /// reported, and a second start repairs nothing again. Moved afterwards, it shows every preview from its new folder.
  /// </summary>
  private static async Task ALibraryMadeBeforeIsRepairedOnceAtStartAndThenMovesAsync()
  {
    using var library = await PreviewLibrary.CreateAsync("old_a", "old_b");
    var outside = await library.AddPhotoWithPreviewsOutsideAsync("old_outside");
    library.StoreFullPaths();
    var outsideRows = library.Rows().Where(row => row.RevisionId == "old_outside").ToArray();
    Require(outsideRows.Length == 3 && outsideRows.All(row => row.FilePath.StartsWith(outside, StringComparison.OrdinalIgnoreCase)), "The photo with previews outside the library names them by their full paths.");
    Require(library.FullPathsIntoTheLibrary() > 0, "A library made before names its previews by their full paths.");

    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      // Reading never waits for the repair: the previews are served from the start.
      await RequireEveryPreviewServedAsync(sidecar, library, "while the library is repaired");
      await WaitForAsync(() => library.FullPathsIntoTheLibrary() == 0, () => $"{library.FullPathsIntoTheLibrary()} previews still name their full path into the library after start.");
      var job = await WaitForRepairJobAsync(library);
      using var listed = await GetJsonAsync(sidecar, "/api/app/jobs?type=enrichment&limit=500");
      Require(
          listed.RootElement.GetProperty("jobs").EnumerateArray().Any(row => row.GetProperty("jobId").GetString() == job.Id && row.GetProperty("name").GetString() == RepairJobName),
          "The repair is a background job with its reason, in the job list Activity reads.");
      Require(job.State is "completed" or "completed_with_errors", $"The repair job ends; it is {job.State}.");
      var warnings = library.Strings($"SELECT COALESCE(details, '') FROM job_warnings WHERE job_id = '{job.Id}';");
      Require(warnings.Any(details => details.Contains("old_outside_large.jpg", StringComparison.Ordinal)), $"A preview stored outside the library is reported by the repair; got {string.Join(" | ", warnings)}.");
      await RequireEveryPreviewServedAsync(sidecar, library, "after the repair");
      await sidecar.StopAsync();
    }

    var repaired = library.Rows();
    foreach (var row in repaired.Where(row => row.RevisionId != "old_outside"))
    {
      Require(row.FilePath == ThumbnailPaths.RelativeFile(row.RevisionId, row.SizeTier, ThumbnailTiers.JpegFormat), $"A preview in the library is stored relative to the library folder; got '{row.FilePath}'.");
    }

    Require(repaired.Where(row => row.RevisionId == "old_outside").SequenceEqual(outsideRows), "A preview outside the library keeps its full path; it is never dropped.");
    Require(library.MigrationRows() == LibraryMigrations.All.Count, "The repaired library keeps the migrations it was made with.");
    Require(!Directory.EnumerateFiles(library.Folder, "*.g*.sqlite").Any(), "The engine opened the library database itself, not a new one next to it.");

    using (var again = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      await RequireEveryPreviewServedAsync(again, library, "at the second start");
      await Task.Delay(TimeSpan.FromSeconds(2));
      await again.StopAsync();
    }

    Require(library.Rows().SequenceEqual(repaired), "A second start changes no preview row.");
    Require(library.Strings($"SELECT id FROM jobs WHERE name = '{RepairJobName}';").Count == 1, "A repaired library asks for no repair again.");

    library.MoveTo("moved");
    using (var moved = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      await RequireEveryPreviewServedAsync(moved, library, "after the repaired library moved");
      await moved.StopAsync();
    }

    Require(library.Rows().SequenceEqual(repaired), "The repaired library moves like a new one: no preview is made again.");
  }

  /// <summary>
  /// A repair that stopped part-way leaves some previews stored relative to the library and the others by their full
  /// paths; the next start repairs the rest, and the library ends as one repaired in one go.
  /// </summary>
  private static async Task ARepairStoppedPartWayEndsTheSameAtTheNextStartAsync()
  {
    using var library = await PreviewLibrary.CreateAsync("part_a", "part_b", "part_c");
    library.StoreFullPaths();
    library.Execute("""
        UPDATE thumbnail_artifacts SET file_path = 'thumbnails/pa/' || revision_id || '_' || size_tier || '.jpg'
        WHERE revision_id = 'part_a' OR (revision_id = 'part_b' AND size_tier IN ('small', 'display'));
        """);
    Require(library.FullPathsIntoTheLibrary() == 6, "The stopped repair left six previews named by their full paths.");

    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      await WaitForAsync(() => library.FullPathsIntoTheLibrary() == 0, () => $"{library.FullPathsIntoTheLibrary()} previews still name their full path into the library after the next start.");
      await WaitForRepairJobAsync(library);
      await sidecar.StopAsync();
    }

    Require(
        library.Rows().All(row => row.FilePath == ThumbnailPaths.RelativeFile(row.RevisionId, row.SizeTier, ThumbnailTiers.JpegFormat)),
        "Every preview ends stored relative to the library folder, as in a repair that never stopped.");
    library.MoveTo("moved");
    using (var moved = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      await RequireEveryPreviewServedAsync(moved, library, "after the library repaired in two starts moved");
      await moved.StopAsync();
    }
  }

  /// <summary>
  /// A library made before, copied to another folder and opened there, names the previews of its first folder by their
  /// full paths. The repair stores them by the places of its own thumbnail cache, where the copy holds the same files,
  /// so the copy shows its own previews once the first folder is gone.
  /// </summary>
  private static async Task ALibraryCopiedBeforeItWasRepairedShowsItsOwnPreviewsAsync()
  {
    using var library = await PreviewLibrary.CreateAsync("copy_a", "copy_b");
    library.StoreFullPaths();
    var first = library.Folder;
    library.CopyTo("copy");
    Require(library.FullPathsIntoTheLibrary() == 0 && library.Rows().All(row => row.FilePath.StartsWith(first, StringComparison.OrdinalIgnoreCase)), "The copy names the previews of the first folder.");

    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      await WaitForAsync(() => library.Rows().All(row => !Path.IsPathRooted(row.FilePath)), () => "The copy still names previews of the first folder after start.");
      await WaitForRepairJobAsync(library);
      await sidecar.StopAsync();
    }

    TestFileSystem.DeleteDirectoryWithRetry(first);
    using (var copy = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      await RequireEveryPreviewServedAsync(copy, library, "from the copy after the first folder is gone");
      await copy.StopAsync();
    }
  }

  /// <summary>
  /// Undoing an import after the library moved deletes the preview files of the photos it takes out, and keeps the
  /// others; the import's tallies, and the pages that follow them, are told what it took out and when.
  /// </summary>
  private static async Task UndoingAnImportAfterAMoveDeletesItsPreviewsAsync()
  {
    using var library = await PreviewLibrary.CreateAsync(new[] { ("undo_kept", "job_import_kept"), ("undo_gone", "job_import_gone") });
    library.MoveTo("moved");
    var gone = Tiers.Select(tier => library.PreviewFile("undo_gone", tier)).ToArray();
    var kept = Tiers.Select(tier => library.PreviewFile("undo_kept", tier)).ToArray();
    Require(gone.Concat(kept).All(File.Exists), "Both photos have their previews in the moved library.");

    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      using var response = await sidecar.Http.PostAsync("/api/app/imports/job_import_gone/undo", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
      Require(response.IsSuccessStatusCode, $"Undoing the import succeeds; got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
      var photos = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("photos").GetInt32();
      using (var tallies = JsonDocument.Parse(await sidecar.Http.GetStringAsync("/api/app/jobs/job_import_gone/tallies")))
      {
        var undone = tallies.RootElement.GetProperty("undone");
        Require(
            photos > 0 && undone.GetProperty("photos").GetInt32() == photos && undone.GetProperty("at").GetString() is { Length: > 0 } && !tallies.RootElement.TryGetProperty("undoing", out _),
            $"The import's tallies say what the undo took out and when, and no longer that it is being undone; got {undone.GetRawText()}.");
      }

      // What the pages that follow the import's tallies are told comes to the same, however the pushes were merged.
      var told = new Dictionary<string, JsonElement>();
      var cursor = 0L;
      for (var tries = 0; tries < 20 && !(told.ContainsKey("undone") && told.ContainsKey("undoing")); tries++)
      {
        using var page = JsonDocument.Parse(await sidecar.Http.GetStringAsync($"/api/app/events?after={cursor}&names=jobs.tallies&waitMs=500"));
        cursor = page.RootElement.GetProperty("cursor").GetInt64();
        foreach (var item in page.RootElement.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("payload")).Where(payload => payload.GetProperty("jobId").GetString() == "job_import_gone"))
        {
          foreach (var part in item.EnumerateObject())
          {
            told[part.Name] = part.Value.Clone();
          }
        }
      }

      Require(
          told.TryGetValue("undone", out var pushed) && pushed.GetProperty("photos").GetInt32() == photos && told.TryGetValue("undoing", out var undoing) && undoing.ValueKind == JsonValueKind.False,
          $"The pages are told the import was undone, and that its undo ended; got {string.Join(", ", told.Keys)}.");
      await sidecar.StopAsync();
    }

    Require(gone.All(file => !File.Exists(file)), $"The previews of the photo the undo took out are deleted from the moved library; left: {string.Join(", ", gone.Where(File.Exists))}.");
    Require(kept.All(File.Exists), "The previews of the other import's photo stay.");
  }

  /// <summary>
  /// An undo that a row in the library stops answers 409 with the message the dialog shows, naming the table; the
  /// library keeps every photo and file, and once the row is gone the same import is undone.
  /// </summary>
  private static async Task ABlockedUndoAnswersWithTheTableAndKeepsTheImportAsync()
  {
    using var library = await PreviewLibrary.CreateAsync(new[] { ("block_kept", "job_import_kept"), ("block_gone", "job_import_gone") });
    library.Execute("""
        CREATE TABLE copy_marks_planted (file_copy_id TEXT NOT NULL REFERENCES file_copies(id));
        CREATE TRIGGER copy_marks_planted_stay AFTER DELETE ON copy_marks_planted BEGIN INSERT INTO copy_marks_planted VALUES (OLD.file_copy_id); END;
        INSERT INTO copy_marks_planted SELECT id FROM file_copies;
        """);
    string Counts() => string.Join("|", library.Strings("SELECT (SELECT COUNT(*) FROM minnex_items) || ' ' || (SELECT COUNT(*) FROM file_copies) || ' ' || (SELECT COUNT(*) FROM file_copy_revisions) || ' ' || (SELECT COUNT(*) FROM thumbnail_artifacts);"));
    var before = Counts();
    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.Photos))
    {
      using (var response = await sidecar.Http.PostAsync("/api/app/imports/job_import_gone/undo", new StringContent("{}", System.Text.Encoding.UTF8, "application/json")))
      {
        var body = await response.Content.ReadAsStringAsync();
        using var error = JsonDocument.Parse(body);
        Require(
            response.StatusCode == HttpStatusCode.Conflict && error.RootElement.GetProperty("error").GetProperty("code").GetString() == "UNDO_BLOCKED"
              && error.RootElement.GetProperty("error").GetProperty("message").GetString() == "Undo stopped: copy_marks_planted still refers to photos or files it takes out. Nothing was changed.",
            $"A blocked undo answers 409 with a message that names the table; got {(int)response.StatusCode}: {body}");
      }

      Require(Counts() == before, $"A blocked undo changes nothing; before {before}, after {Counts()}.");
      using (var plan = JsonDocument.Parse(await sidecar.Http.GetStringAsync("/api/app/imports/job_import_gone/undo")))
      {
        Require(!plan.RootElement.GetProperty("undone").GetBoolean(), "The import is not undone and can be undone again.");
      }

      library.Execute("DROP TRIGGER copy_marks_planted_stay; DELETE FROM copy_marks_planted;");
      using (var response = await sidecar.Http.PostAsync("/api/app/imports/job_import_gone/undo", new StringContent("{}", System.Text.Encoding.UTF8, "application/json")))
      {
        Require(response.IsSuccessStatusCode, $"Once the row is gone the import is undone; got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
      }

      await sidecar.StopAsync();
    }
  }

  private static async Task RequireEveryPreviewServedAsync(IntentSidecarProcess sidecar, PreviewLibrary library, string when)
  {
    foreach (var photo in library.PhotoIds)
    {
      foreach (var tier in Tiers)
      {
        var route = tier == ThumbnailTiers.Display
            ? $"/api/app/minnex-items/{photo}/display"
            : $"/api/app/minnex-items/{photo}/thumbnail?size={tier}";
        using var response = await sidecar.Http.GetAsync(route);
        Require(response.StatusCode == HttpStatusCode.OK, $"The {tier} preview of {photo} is served {when}; got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Require(bytes.AsSpan().SequenceEqual(library.Previews[(photo, tier)]), $"The {tier} preview of {photo} served {when} is the one made in the library's first folder.");
      }
    }
  }

  private static async Task<(string Id, string State)> WaitForRepairJobAsync(PreviewLibrary library)
  {
    (string Id, string State)? job = null;
    await WaitForAsync(
        () =>
        {
          var rows = library.Strings($"SELECT id || '|' || state || '|' || type FROM jobs WHERE name = '{RepairJobName}';");
          Require(rows.Count <= 1, $"One repair job is made; got {rows.Count}.");
          if (rows.Count == 1 && rows[0].Split('|') is [var id, var state, var type])
          {
            Require(type == "enrichment", $"The repair runs as a background job of the library; got a job of type {type}.");
            job = (id, state);
            return state is "completed" or "completed_with_errors" or "failed" or "cancelled";
          }

          return false;
        },
        () => job is null ? $"No job named '{RepairJobName}' was made." : $"The repair job did not end; it is {job.Value.State}.");
    return job!.Value;
  }

  private static async Task WaitForAsync(Func<bool> done, Func<string> failure)
  {
    var until = DateTime.UtcNow + Patience;
    while (!done())
    {
      Require(DateTime.UtcNow < until, failure());
      await Task.Delay(250);
    }
  }

  private static async Task<JsonDocument> GetJsonAsync(IntentSidecarProcess sidecar, string route)
  {
    using var response = await sidecar.Http.GetAsync(route);
    Require(response.IsSuccessStatusCode, $"GET {route} succeeds; got {(int)response.StatusCode}.");
    return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
  }

  /// <summary>One stored preview: its revision, tier, stored path, content and when it was made.</summary>
  private sealed record PreviewRow(string RevisionId, string SizeTier, string FilePath, string? ContentSha256, string GeneratedAt);

  /// <summary>
  /// A library folder with the photos outside it, each with its three previews and its display image made by the
  /// engine's own stages; the bytes of every preview as it was made.
  /// </summary>
  private sealed class PreviewLibrary : IDisposable
  {
    private const string DatabaseName = LibraryLocation.DatabaseFileName;
    private readonly string root;
    private readonly IMediaDecodeAdapter decoder;
    private readonly List<string> photoIds = new();

    private PreviewLibrary(string root)
    {
      this.root = root;
      Folder = Path.Combine(root, "library");
      Photos = Directory.CreateDirectory(Path.Combine(root, "photos")).FullName;
      Directory.CreateDirectory(Folder);
      var still = Path.Combine(root, "still.png");
      using (var image = (NetVips.Image.Black(2400, 1600, bands: 3) + new[] { 40d, 90d, 160d }).Cast(NetVips.Enums.BandFormat.Uchar))
      {
        image.Pngsave(still);
      }

      decoder = new MediaDecodeFixtureAdapter(_ => MediaDecodeResult.Succeeded(FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, still, readDimensions: () => (2400, 1600)));
      using var connection = OpenConnection(DatabasePath, SqliteOpenMode.ReadWriteCreate);
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = """
          CREATE TABLE IF NOT EXISTS schema_migrations (
                  migration_id TEXT PRIMARY KEY,
                  applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                  description TEXT NOT NULL
          );
          """;
      command.ExecuteNonQuery();
      TestLibrarySchema.Apply(command);
      transaction.Commit();
    }

    /// <summary>The library folder, wherever it is now.</summary>
    public string Folder { get; private set; }

    public string DatabasePath => Path.Combine(Folder, DatabaseName);

    /// <summary>The folder of the photos, outside the library folder.</summary>
    public string Photos { get; }

    public IReadOnlyList<string> PhotoIds => photoIds;

    /// <summary>The bytes of every preview as it was made, by photo and tier.</summary>
    public Dictionary<(string Photo, string Tier), byte[]> Previews { get; } = new();

    /// <summary>The preview files of the library as it was made, relative to its folder.</summary>
    public HashSet<string> FilesBefore { get; private set; } = new();

    public static Task<PreviewLibrary> CreateAsync(params string[] photos) =>
        CreateAsync(photos.Select(photo => (photo, "job_previews")).ToArray());

    public static async Task<PreviewLibrary> CreateAsync(IReadOnlyList<(string Photo, string JobId)> photos)
    {
      var library = new PreviewLibrary(Path.Combine(Path.GetTempPath(), "minnex.photos", "library-move-tests", Guid.NewGuid().ToString("N")));
      try
      {
        foreach (var (photo, jobId) in photos)
        {
          await library.AddPhotoAsync(photo, jobId, Path.Combine(library.Folder, "thumbnails"));
          foreach (var tier in Tiers)
          {
            library.Previews[(photo, tier)] = File.ReadAllBytes(library.PreviewFile(photo, tier));
          }
        }

        // The jobs that found the photos have ended, so the engine started on the library runs none of them again.
        library.Execute("UPDATE jobs SET state = 'completed';");
        // These libraries keep their previews in the library folder, as this computer's setting for photos on a NAS
        // asks, so the previews move with the folder.
        library.KeepPreviewsInLibrary(true);
        library.FilesBefore = library.CacheFiles();
        return library;
      }
      catch
      {
        library.Dispose();
        throw;
      }
    }

    /// <summary>Adds a photo whose previews were made in a thumbnail cache outside the library folder; returns that cache.</summary>
    public async Task<string> AddPhotoWithPreviewsOutsideAsync(string photo)
    {
      var outside = Path.Combine(root, "outside-cache");
      await AddPhotoAsync(photo, "job_previews", outside, display: false);
      photoIds.Remove(photo);
      Execute("UPDATE jobs SET state = 'completed';");
      return outside;
    }

    /// <summary>The preview file of a photo's tier in the library folder, by the layout of the engine's thumbnail cache.</summary>
    public string PreviewFile(string photo, string tier) => ThumbnailPaths.AbsoluteFile(Path.Combine(Folder, "thumbnails"), photo, tier, ThumbnailTiers.JpegFormat);

    /// <summary>Sets whether this computer keeps the library's previews in the library folder.</summary>
    public void KeepPreviewsInLibrary(bool keep) => Execute(
        """
        INSERT INTO host_settings (host_id, key, value, updated_at) VALUES ($host, $key, $value, '2026-10-26T00:00:00.000Z')
        ON CONFLICT (host_id, key) DO UPDATE SET value = excluded.value;
        """,
        ("$host", LibraryHost.Id),
        ("$key", IntentSettings.PreviewsInLibrary),
        ("$value", keep ? "true" : "false"));

    /// <summary>Names every preview in the library folder by its full path, as libraries made before stored them.</summary>
    public void StoreFullPaths()
    {
      foreach (var row in Rows())
      {
        if (!Path.IsPathRooted(row.FilePath))
        {
          Execute(
              "UPDATE thumbnail_artifacts SET file_path = $path WHERE revision_id = $revision AND size_tier = $tier;",
              ("$path", Path.GetFullPath(Path.Combine(Folder, row.FilePath))),
              ("$revision", row.RevisionId),
              ("$tier", row.SizeTier));
        }
      }

      Execute("DROP TABLE IF EXISTS library_path_rules;");
    }

    /// <summary>How many previews name a full path into the library folder.</summary>
    public int FullPathsIntoTheLibrary()
    {
      var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder)) + Path.DirectorySeparatorChar;
      return Rows().Count(row => Path.IsPathRooted(row.FilePath) && Path.GetFullPath(row.FilePath).StartsWith(folder, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<PreviewRow> Rows()
    {
      using var connection = OpenConnection(DatabasePath, SqliteOpenMode.ReadOnly);
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT revision_id, size_tier, file_path, content_sha256, generated_at FROM thumbnail_artifacts ORDER BY revision_id, size_tier;";
      using var reader = command.ExecuteReader();
      var rows = new List<PreviewRow>();
      while (reader.Read())
      {
        rows.Add(new PreviewRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4)));
      }

      return rows;
    }

    public IReadOnlyList<string> Strings(string sql)
    {
      using var connection = OpenConnection(DatabasePath, SqliteOpenMode.ReadOnly);
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      using var reader = command.ExecuteReader();
      var values = new List<string>();
      while (reader.Read())
      {
        values.Add(reader.GetString(0));
      }

      return values;
    }

    public void Execute(string sql, params (string Name, object Value)[] parameters) => ThumbnailTestSupport.Execute(DatabasePath, sql, parameters);

    public long MigrationRows()
    {
      using var connection = OpenConnection(DatabasePath, SqliteOpenMode.ReadOnly);
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT COUNT(*) FROM schema_migrations;";
      return (long)command.ExecuteScalar()!;
    }

    /// <summary>The files of the library's thumbnail cache, relative to the library folder.</summary>
    public HashSet<string> CacheFiles()
    {
      var cache = Path.Combine(Folder, "thumbnails");
      return Directory.Exists(cache)
          ? Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(Folder, file)).ToHashSet(StringComparer.OrdinalIgnoreCase)
          : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Copies the whole library folder, database and previews, to a new folder, and goes on with the copy.</summary>
    public void CopyTo(string name)
    {
      SqliteConnection.ClearAllPools();
      var target = Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N")[..8]);
      foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
      {
        var copied = Path.Combine(target, Path.GetRelativePath(Folder, file));
        Directory.CreateDirectory(Path.GetDirectoryName(copied)!);
        File.Copy(file, copied);
      }

      Folder = target;
    }

    /// <summary>Moves the whole library folder, database and previews, to a new folder; the old folder is gone.</summary>
    public void MoveTo(string name)
    {
      SqliteConnection.ClearAllPools();
      var target = Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N")[..8]);
      Directory.Move(Folder, target);
      Folder = target;
    }

    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(root);

    private async Task AddPhotoAsync(string photo, string jobId, string cacheRoot, bool display = true)
    {
      SeedLibraryItem(DatabasePath, photo, Path.Combine(Photos, $"{photo}.tif"), 2400, 1600, jobId: jobId);
      var tiers = new GenerateThumbnailsStageExecutor(DatabasePath, cacheRoot, () => TestNow, new ThumbnailArtifactFiles(), mediaDecoder: decoder);
      var made = PipelineEngineTestSupport.RunLaneBatch(
          tiers,
          DatabasePath,
          "job_previews",
          "subtask_previews",
          PipelineReferenceStages.GenerateThumbnailsStageId,
          new[] { new PipelineWorkItem($"item_{photo}", 0, FilePath: null, DiscoveredFileId: null, photo) },
          JsonDocument.Parse("{}").RootElement.Clone()).Single().Result;
      Require(made.Success, $"The previews of {photo} are made: {made.ErrorMessage ?? made.BlockedReason}");
      if (display)
      {
        var rendition = await new DisplayRenditionService(DatabasePath, cacheRoot, decoder).GetAsync(photo, DisplayRenditionPriority.View, CancellationToken.None);
        Require(rendition.Status == DisplayRenditionStatus.Ready, $"The display image of {photo} is made: {rendition.Status} {rendition.Message}");
      }

      photoIds.Add(photo);
      Require(
          new ThumbnailRepository(DatabasePath).ListByRevisionId(photo).Count == (display ? 4 : 3),
          string.Create(CultureInfo.InvariantCulture, $"{photo} has its {(display ? 4 : 3)} preview rows."));
    }
  }
}
