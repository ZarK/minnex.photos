using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tjalve.Minnex.Storage;

/// <summary>
/// Live storage measurements, loopback-only folder open, active-library thumbnail cache wipe with preview
/// regeneration, full library reset (keeping source media, packs, detailed maps, and weather), and Contacts status.
/// </summary>
internal static class LibraryStorageMaintenanceTests
{
  public static async Task RunAsync()
  {
    await DescribeReportsLiveDatabaseAndThumbnailSizesAsync();
    await OpenFolderValidatesLoopbackAndExplicitTargetsOnlyAsync();
    await DeleteThumbnailsWipesActiveCacheQueuesRegenerationAndHonorsBoundariesAsync();
    await ResetLibraryWipesDatabaseAndCacheKeepsSourcePacksStateAndRejectsBusyAsync();
    await ResetLibraryFallsBackToInPlaceWipeWhenDatabaseFileIsHeldOpenAsync();
    await ResetLibraryAlwaysRunsAfterResetWhenBeforeResetThrowsAsync();
    await ContactsStatusReportsDisconnectedSilentlyWhenAbsentAsync();
    Console.WriteLine("Library storage maintenance tests passed.");
  }

  private sealed class ScratchLibrary : IDisposable
  {
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "minnex-storage-maint-" + Guid.NewGuid().ToString("N"));
    public LibraryFolders Folders { get; }
    public LibraryHome Home { get; }
    public string SourceFolder { get; }
    public string SourcePhoto { get; }
    public string PackFile { get; }
    public string DetailedMapFile { get; }
    public string WeatherFile { get; }
    public string SharedTextVectorsFile { get; }

    public ScratchLibrary()
    {
      var homeDir = Path.Combine(Root, "home");
      var localRoot = Path.Combine(Root, "local");
      var packsDir = Path.Combine(Root, "packs");
      var appsDir = Path.Combine(Root, "apps");
      SourceFolder = Path.Combine(Root, "source-photos");
      Directory.CreateDirectory(homeDir);
      Directory.CreateDirectory(SourceFolder);
      SourcePhoto = Path.Combine(SourceFolder, "family.jpg");
      File.WriteAllBytes(SourcePhoto, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 });

      var input = new MinnexPathsInput
      {
        App = LibraryLocation.AppId,
        Platform = MinnexStorage.CurrentPlatform,
        Home = homeDir,
        Env = new Dictionary<string, string?>
        {
          ["MINNEX_HOME"] = Path.Combine(Root, "minnex-home"),
          ["MINNEX_LOCAL_ROOT"] = localRoot,
          ["MINNEX_PACKS_DIR"] = packsDir,
          ["MINNEX_APPS_DIR"] = appsDir,
        },
      };
      Folders = LibraryLocation.Resolve(input).Folders!;
      Directory.CreateDirectory(Folders.Data);
      var boot = DatabaseBootstrap.Run(Folders.DatabasePath, null);
      Require(boot.Ready, $"Expected bootstrap ready: {boot.ErrorMessage}");
      Home = LibraryHome.Start(Folders, Folders.DatabasePath);

      Directory.CreateDirectory(Home.Folders.Paths.Packs);
      PackFile = Path.Combine(Home.Folders.Paths.Packs, "clip-model.onnx");
      File.WriteAllText(PackFile, "pack-data");

      var detailedMapsDir = Path.Combine(Home.Folders.Paths.State, "detailed-maps");
      Directory.CreateDirectory(detailedMapsDir);
      DetailedMapFile = Path.Combine(detailedMapsDir, "region.pmtiles");
      File.WriteAllText(DetailedMapFile, "map-tile-bytes");

      var weatherDir = Path.Combine(Home.Folders.Paths.State, "weather");
      Directory.CreateDirectory(weatherDir);
      WeatherFile = Path.Combine(weatherDir, "cache.json");
      File.WriteAllText(WeatherFile, "{\"temp\":20}");

      var textVectorsDir = Path.Combine(Home.Folders.Paths.Cache, "text-vectors");
      Directory.CreateDirectory(textVectorsDir);
      SharedTextVectorsFile = Path.Combine(textVectorsDir, "vectors.bin");
      File.WriteAllText(SharedTextVectorsFile, "shared-vectors");
    }

    public void Dispose()
    {
      SqliteConnection.ClearAllPools();
      try
      {
        if (Directory.Exists(Root))
        {
          Directory.Delete(Root, recursive: true);
        }
      }
      catch (IOException)
      {
      }
      catch (UnauthorizedAccessException)
      {
      }
    }
  }

  private static async Task<(WebApplication App, HttpClient Client)> StartTestServerAsync(Action<WebApplication> map)
  {
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build();
    map(app);
    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    var client = new HttpClient { BaseAddress = new Uri(address) };
    return (app, client);
  }

  private static async Task DescribeReportsLiveDatabaseAndThumbnailSizesAsync()
  {
    using var scratch = new ScratchLibrary();
    var previews = Path.Combine(scratch.Home.FilesFolder, ThumbnailCacheRoot.FolderName);
    Directory.CreateDirectory(Path.Combine(previews, "ab"));
    var file1 = Path.Combine(previews, "ab", "thumb1.webp");
    var file2 = Path.Combine(previews, "ab", "thumb2.jpg");
    File.WriteAllBytes(file1, new byte[1200]);
    File.WriteAllBytes(file2, new byte[800]);

    var (app, client) = await StartTestServerAsync(web =>
    {
      web.MapGet("/api/app/library-folders", () => Results.Json(scratch.Home.Describe(scratch.Folders.DatabasePath)));
    });
    try
    {
      using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/app/library-folders"));
      var root = doc.RootElement;
      Require(root.GetProperty("databaseBytes").GetInt64() > 0, "databaseBytes must reflect live database size.");
      Require(root.GetProperty("thumbnailCacheBytes").GetInt64() == 2000, $"Expected 2000 cache bytes, got {root.GetProperty("thumbnailCacheBytes").GetInt64()}.");
      Require(root.GetProperty("thumbnailCacheFiles").GetInt32() == 2, $"Expected 2 cache files, got {root.GetProperty("thumbnailCacheFiles").GetInt32()}.");
      Require(root.GetProperty("canOpenFolder").GetBoolean(), "canOpenFolder must be true.");
    }
    finally
    {
      client.Dispose();
      await app.DisposeAsync();
    }
  }

  private static async Task OpenFolderValidatesLoopbackAndExplicitTargetsOnlyAsync()
  {
    using var scratch = new ScratchLibrary();
    var opened = new List<string>();
    var allowLoopback = true;
    var (app, client) = await StartTestServerAsync(web =>
    {
      web.MapLibraryStorageEndpoints(
          scratch.Home,
          () => true,
          scratch.Folders.DatabasePath,
          openFolder: path => opened.Add(path),
          isLoopbackRequest: _ => allowLoopback);
    });
    try
    {
      var okLib = await client.PostAsJsonAsync("/api/app/library-folders/open", new { target = "library" });
      Require(okLib.StatusCode == HttpStatusCode.OK, $"Expected 200 for library open, got {okLib.StatusCode}.");
      var okPrev = await client.PostAsJsonAsync("/api/app/library-folders/open", new { target = "previews" });
      Require(okPrev.StatusCode == HttpStatusCode.OK, $"Expected 200 for previews open, got {okPrev.StatusCode}.");
      Require(opened.Count == 2 && opened[0] == scratch.Home.Folders.Data && opened[1] == Path.Combine(scratch.Home.FilesFolder, ThumbnailCacheRoot.FolderName),
          $"Unexpected opened folders: {string.Join(", ", opened)}.");

      // Negative cases: traversal, absolute path, unknown enum, and non-loopback caller.
      foreach (var bad in new[] { "../etc", scratch.SourceFolder, "state", "", "C:\\Windows" })
      {
        var resp = await client.PostAsJsonAsync("/api/app/library-folders/open", new { target = bad });
        Require(resp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for invalid target '{bad}', got {resp.StatusCode}.");
      }

      allowLoopback = false;
      var remoteResp = await client.PostAsJsonAsync("/api/app/library-folders/open", new { target = "library" });
      Require(remoteResp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 for remote open, got {remoteResp.StatusCode}.");
      Require(opened.Count == 2, "Rejected open requests must never invoke OS folder opener.");
    }
    finally
    {
      client.Dispose();
      await app.DisposeAsync();
    }
  }

  private static async Task DeleteThumbnailsWipesActiveCacheQueuesRegenerationAndHonorsBoundariesAsync()
  {
    using var scratch = new ScratchLibrary();
    var previews = Path.Combine(scratch.Home.FilesFolder, ThumbnailCacheRoot.FolderName);
    var sub = Path.Combine(previews, "00");
    Directory.CreateDirectory(sub);
    var thumbFile = Path.Combine(sub, "item-small.webp");
    File.WriteAllBytes(thumbFile, new byte[4096]);

    // Seed one active minnex item + thumbnail row so MissingPreviews.RequestMissing() queues regeneration.
    var derivations = new EngineDerivationRequests(scratch.Folders.DatabasePath);
    var missingPreviews = new MissingPreviews(scratch.Folders.DatabasePath, derivations);
    using (var connection = PipelineSqlite.OpenReadWrite(scratch.Folders.DatabasePath))
    {
      using var cmd = connection.CreateCommand();
      cmd.CommandText = """
          INSERT INTO source_folders (id, name, root_name, ignores_case, created_at)
          VALUES ('sf_1', 'Photos', 'Photos', 1, '2026-01-01T00:00:00Z');
          INSERT INTO minnex_items (id, ordinal, state, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at)
          VALUES ('mi_1', 1, 'active', 'fc_1', 'rev_1', 'family.jpg', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
          INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
          VALUES ('fc_1', 'sf_1', 'family.jpg', '', 'family.jpg', 'jpeg', 'mi_1', 'present', 6, 0, 'rev_1', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
          INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
          VALUES ('rev_1', 'fc_1', 1, 'active', 6, 0, '2026-01-01T00:00:00Z');
          INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
          VALUES ('ta_1', 'rev_1', 'small', 'thumbnails/00/item-small.webp', 320, 240, 4096, 'webp', '2026-01-01T00:00:00Z', 'derived_thumbnail', 'libvips-still', 'webp', 80, '{}', '{}');
          """;
      cmd.ExecuteNonQuery();
    }

    var ready = false;
    var (app, client) = await StartTestServerAsync(web =>
    {
      web.MapLibraryStorageEndpoints(scratch.Home, () => ready, scratch.Folders.DatabasePath, missingPreviews);
    });
    try
    {
      // Negative: unready library refuses deletion truthfully with 503.
      var notReady = await client.PostAsync("/api/app/library-folders/thumbnails/delete", null);
      Require(notReady.StatusCode == HttpStatusCode.ServiceUnavailable, $"Expected 503 when unready, got {notReady.StatusCode}.");
      Require(File.Exists(thumbFile), "Thumbnail must remain when request is rejected as not ready.");

      // Positive: ready library deletes cache files, preserves DB + source + Packs + State, and queues regeneration.
      ready = true;
      var ok = await client.PostAsync("/api/app/library-folders/thumbnails/delete", null);
      Require(ok.StatusCode == HttpStatusCode.OK, $"Expected 200 for thumbnail deletion, got {ok.StatusCode}.");
      using var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
      Require(doc.RootElement.GetProperty("deletedFiles").GetInt32() == 1, "Expected 1 deleted thumbnail file.");
      Require(doc.RootElement.GetProperty("deletedBytes").GetInt64() == 4096, "Expected 4096 deleted bytes.");
      Require(doc.RootElement.GetProperty("failedFiles").GetInt32() == 0, "Expected 0 failed files.");
      Require(doc.RootElement.GetProperty("queuedItems").GetInt32() == 1, "Expected 1 item queued for preview regeneration.");
      Require(doc.RootElement.GetProperty("folders").GetProperty("thumbnailCacheBytes").GetInt64() == 0, "Live thumbnailCacheBytes must drop to 0.");

      Require(!File.Exists(thumbFile), "Cached thumbnail file must be removed.");
      Require(File.Exists(scratch.Folders.DatabasePath), "Library database must stay untouched.");
      Require(File.Exists(scratch.SourcePhoto), "Original source photo must stay untouched.");
      Require(File.Exists(scratch.PackFile), "Packs must stay untouched.");
      Require(File.Exists(scratch.DetailedMapFile), "Detailed maps must stay untouched.");
      Require(File.Exists(scratch.WeatherFile), "Weather data must stay untouched.");

      // Verify regeneration request was actually persisted in engine_requests.
      using (var connection = PipelineSqlite.OpenRead(scratch.Folders.DatabasePath))
      {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM engine_requests WHERE derivation = $d AND minnex_item_ids LIKE '%mi_1%';";
        cmd.Parameters.AddWithValue("$d", EngineDerivationRequests.Previews);
        Require(Convert.ToInt64(cmd.ExecuteScalar()) == 1, "Expected preview regeneration derivation request for mi_1.");
      }

      // Bounds negative test: MeasureDirectory and ClearDirectoryContents enforce maxEntries loudly/cleanly.
      var boundedDir = Path.Combine(scratch.Root, "bounded");
      Directory.CreateDirectory(boundedDir);
      File.WriteAllText(Path.Combine(boundedDir, "a.txt"), "1");
      File.WriteAllText(Path.Combine(boundedDir, "b.txt"), "2");
      File.WriteAllText(Path.Combine(boundedDir, "c.txt"), "3");
      var boundedMeasure = LibraryStorageMaintenance.MeasureDirectory(boundedDir, maxEntries: 2);
      Require(boundedMeasure.Truncated, "MeasureDirectory must mark Truncated when maxEntries is exceeded.");

      var threwBound = false;
      try
      {
        LibraryStorageMaintenance.ClearDirectoryContents(boundedDir, maxEntries: 2);
      }
      catch (InvalidOperationException)
      {
        threwBound = true;
      }

      Require(threwBound, "ClearDirectoryContents must fail loudly when maxEntries is exceeded.");
    }
    finally
    {
      client.Dispose();
      await app.DisposeAsync();
    }
  }

  private static async Task ResetLibraryWipesDatabaseAndCacheKeepsSourcePacksStateAndRejectsBusyAsync()
  {
    using var scratch = new ScratchLibrary();
    var oldKey = scratch.Home.Folders.CacheKey;
    var oldCacheDir = scratch.Home.Folders.LibraryCache;
    var oldThumb = Path.Combine(oldCacheDir, ThumbnailCacheRoot.FolderName, "sample.webp");
    Directory.CreateDirectory(Path.GetDirectoryName(oldThumb)!);
    File.WriteAllBytes(oldThumb, new byte[2048]);

    var derivativesDir = LibraryFiles.Derivatives(scratch.Folders.DatabasePath);
    Directory.CreateDirectory(derivativesDir);
    var derivativeFile = Path.Combine(derivativesDir, "edit.jpg");
    File.WriteAllBytes(derivativeFile, new byte[512]);

    using (var connection = PipelineSqlite.OpenReadWrite(scratch.Folders.DatabasePath))
    {
      using var cmd = connection.CreateCommand();
      cmd.CommandText = """
          INSERT INTO minnex_items (id, ordinal, state, canonical_file_copy_id, display_name, created_at, updated_at)
          VALUES ('mi_old', 1, 'active', 'fc_old', 'old.jpg', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
          """;
      cmd.ExecuteNonQuery();
    }

    var busy = true;
    var beforeCalls = 0;
    var afterCalls = 0;
    var (app, client) = await StartTestServerAsync(web =>
    {
      web.MapLibraryStorageEndpoints(
          scratch.Home,
          () => true,
          scratch.Folders.DatabasePath,
          hasRunningJobs: () => busy,
          beforeReset: _ =>
          {
            beforeCalls++;
            return Task.CompletedTask;
          },
          afterReset: _ =>
          {
            afterCalls++;
            return Task.CompletedTask;
          });
    });
    try
    {
      // Negative: busy library refuses reset with 409 without touching DB or cache.
      var busyResp = await client.PostAsync("/api/app/library-folders/reset", null);
      Require(busyResp.StatusCode == HttpStatusCode.Conflict, $"Expected 409 when busy, got {busyResp.StatusCode}.");
      Require(File.Exists(oldThumb), "Old thumbnail must remain when reset is refused as busy.");
      Require(beforeCalls == 0, "beforeReset must not run when refused as busy.");

      // Positive: idle library resets cleanly, mints a fresh cache key, wipes DB/cache/derivatives, keeps source/Packs/State/shared cache.
      busy = false;
      var ok = await client.PostAsync("/api/app/library-folders/reset", null);
      Require(ok.StatusCode == HttpStatusCode.OK, $"Expected 200 for reset, got {ok.StatusCode}.");
      using var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
      var root = doc.RootElement;
      Require(root.GetProperty("reset").GetBoolean(), "Expected reset=true.");
      var newKey = root.GetProperty("cacheKey").GetString();
      Require(LibraryHome.IsValidCacheKey(newKey) && !string.Equals(newKey, oldKey, StringComparison.Ordinal),
          $"Expected a new valid 16-hex cache key distinct from '{oldKey}', got '{newKey}'.");
      Require(beforeCalls == 1 && afterCalls == 1, $"Expected before/after hooks once each, got {beforeCalls}/{afterCalls}.");
      Require(!Directory.Exists(oldCacheDir), "Old library cache folder must be removed.");
      Require(!File.Exists(derivativeFile), "Old derivatives must be removed.");
      Require(scratch.Home.Folders.CacheKey == newKey, "LibraryHome must update to the new cache key.");
      Require(LibraryFiles.CacheFolder(scratch.Folders.DatabasePath) == scratch.Home.Folders.LibraryCache, "LibraryFiles registration must point to the new cache folder.");

      // Database is recreated and empty.
      using (var connection = PipelineSqlite.OpenRead(scratch.Folders.DatabasePath))
      {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM minnex_items;";
        Require(Convert.ToInt64(cmd.ExecuteScalar()) == 0, "Reset library database must have 0 minnex_items.");
      }

      // Source media, packs, detailed maps, weather, and shared text-vectors are preserved untouched.
      Require(File.Exists(scratch.SourcePhoto), "Original source media must be preserved.");
      Require(File.Exists(scratch.PackFile), "Installed packs must be preserved.");
      Require(File.Exists(scratch.DetailedMapFile), "Detailed maps must be preserved.");
      Require(File.Exists(scratch.WeatherFile), "Weather data must be preserved.");
      Require(File.Exists(scratch.SharedTextVectorsFile), "Shared text-vectors cache must be preserved.");
    }
    finally
    {
      client.Dispose();
      await app.DisposeAsync();
    }
  }

  private static async Task ResetLibraryFallsBackToInPlaceWipeWhenDatabaseFileIsHeldOpenAsync()
  {
    using var scratch = new ScratchLibrary();
    var oldKey = scratch.Home.Folders.CacheKey;
    using (var connection = PipelineSqlite.OpenReadWrite(scratch.Folders.DatabasePath))
    {
      using var cmd = connection.CreateCommand();
      cmd.CommandText = """
          INSERT INTO minnex_items (id, ordinal, state, canonical_file_copy_id, display_name, created_at, updated_at)
          VALUES ('mi_locked', 1, 'active', 'fc_locked', 'locked.jpg', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
          """;
      cmd.ExecuteNonQuery();
    }

    // Hold a read-only handle on the SQLite file to exercise the in-place wipe path on Windows.
    using var held = new FileStream(scratch.Folders.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    var (app, client) = await StartTestServerAsync(web =>
    {
      web.MapLibraryStorageEndpoints(scratch.Home, () => true, scratch.Folders.DatabasePath);
    });
    try
    {
      var ok = await client.PostAsync("/api/app/library-folders/reset", null);
      Require(ok.StatusCode == HttpStatusCode.OK, $"Expected 200 on held-handle in-place reset, got {ok.StatusCode}.");
      using var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
      var newKey = doc.RootElement.GetProperty("cacheKey").GetString();
      Require(LibraryHome.IsValidCacheKey(newKey) && !string.Equals(newKey, oldKey, StringComparison.Ordinal),
          $"Expected new cache key distinct from '{oldKey}', got '{newKey}'.");

      using var connection = PipelineSqlite.OpenRead(scratch.Folders.DatabasePath);
      using var cmd = connection.CreateCommand();
      cmd.CommandText = "SELECT COUNT(*) FROM minnex_items;";
      Require(Convert.ToInt64(cmd.ExecuteScalar()) == 0, "In-place reset database must have 0 minnex_items.");
      Require(File.Exists(scratch.SourcePhoto) && File.Exists(scratch.PackFile) && File.Exists(scratch.DetailedMapFile) && File.Exists(scratch.WeatherFile),
          "Source media, packs, detailed maps, and weather must be preserved on in-place reset.");
    }
    finally
    {
      client.Dispose();
      await app.DisposeAsync();
    }
  }

  private static async Task ResetLibraryAlwaysRunsAfterResetWhenBeforeResetThrowsAsync()
  {
    using var scratch = new ScratchLibrary();
    var afterCalls = 0;
    var (app, client) = await StartTestServerAsync(web =>
    {
      web.MapLibraryStorageEndpoints(
          scratch.Home,
          () => true,
          scratch.Folders.DatabasePath,
          beforeReset: _ => throw new InvalidOperationException("Simulated mid-pause failure."),
          afterReset: _ =>
          {
            afterCalls++;
            return Task.CompletedTask;
          });
    });
    try
    {
      var resp = await client.PostAsync("/api/app/library-folders/reset", null);
      Require(resp.StatusCode == HttpStatusCode.InternalServerError, $"Expected 500 when beforeReset throws, got {resp.StatusCode}.");
      Require(afterCalls == 1, $"Expected afterReset to run once even when beforeReset fails, got {afterCalls}.");
    }
    finally
    {
      client.Dispose();
      await app.DisposeAsync();
    }
  }

  private static async Task ContactsStatusReportsDisconnectedSilentlyWhenAbsentAsync()
  {
    using var scratch = new ScratchLibrary();
    using var link = new ContactsLink(scratch.Home.Folders.Paths.Apps);
    var (app, client) = await StartTestServerAsync(web =>
    {
      web.MapContactsEndpoints(scratch.Folders.DatabasePath, link);
    });
    try
    {
      using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/app/people/contacts/status"));
      Require(!doc.RootElement.GetProperty("connected").GetBoolean(), "Contacts status must report connected=false when absent.");
    }
    finally
    {
      client.Dispose();
      await app.DisposeAsync();
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
