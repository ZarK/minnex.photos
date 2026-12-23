using Minnex.Photos.Sidecar;
using static ThumbnailTestSupport;

internal static class ThumbnailCacheTests
{
  private static void Require(bool condition, string message) =>
          ThumbnailTestSupport.Require(condition, message);

  public static void Run()
  {
    ResolvesConfiguredCacheRoot();
    ShardsUseFirstTwoMediaIdCharacters();
    ProductionIdsShardByGuidPrefix();
    UnwritableCacheFailsWithoutPointer();
    SummarizesCacheBytesFromArtifactRows();
    DeleteMediaRemovesCacheFilesNotSource();
    ConcurrentWritesShareOneShard();
    ScaleIdsDistributeAcrossShards();
    DiskFullAfterFirstTierLeavesNoPointer();
    RendersStageUnderTheirOwnNames();
    StartupSweepRemovesOnlyStaleStagedFiles();
    CancellationAfterFirstTierLeavesNoFilesAndNoPointer();
    CancellationAfterTheLastTierKeepsTheCommittedTiers();
    ATurnedThumbnailIsTurnedOnceAndKept();
    ServingCacheTracksLruTiersAndBatchQueryPlans();
  }

  private static void ResolvesConfiguredCacheRoot()
  {
    var library = Path.Combine(Path.GetTempPath(), "minnex-thumb-library", Guid.NewGuid().ToString("N"));
    var database = Path.Combine(library, LibraryLocation.DatabaseFileName);
    Require(ThumbnailCacheRoot.Resolve(database) == Path.Combine(library, "thumbnails"), "A library the engine did not register keeps its previews beside its database.");
    var cache = Path.Combine(Path.GetTempPath(), "minnex-thumb-cache", Guid.NewGuid().ToString("N"));
    LibraryFiles.Register(library, cache, cache);
    Require(ThumbnailCacheRoot.Resolve(database) == Path.Combine(cache, "thumbnails"), "A registered library keeps its previews in its files folder.");
    Require(LibraryFeed.ViewPathFor(database) == Path.Combine(cache, "minnex.photos.facets.sqlite"), "A registered library keeps its facets view in its cache folder.");
  }

  private static void ShardsUseFirstTwoMediaIdCharacters()
  {
    Require(ThumbnailPaths.Shard("media_one") == "me", "Shards must use the first two characters of the media id.");
    var first = ThumbnailPaths.AbsoluteFile("C:\\cache", "media_one", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat);
    var second = ThumbnailPaths.AbsoluteFile("C:\\cache", "media_one", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat);
    Require(first == second, "Sharded cache paths must stay deterministic.");
  }

  private static void ProductionIdsShardByGuidPrefix()
  {
    Require(ThumbnailPaths.Shard("file_copy_revision_a1b2c3d4e5f64789aabbccddeeff0011") == "a1", "Production ids must shard on the GUID, not the revision id prefix.");
    Require(ThumbnailPaths.Shard("file_copy_revision_d4e5f64789aabbccddeeff0011a1b2c3") == "d4", "Distinct GUID prefixes must land in distinct shards.");
  }

  private static void UnwritableCacheFailsWithoutPointer()
  {
    using var database = CreateDatabase();
    var blocked = Path.Combine(database.Root, "blocked-file");
    File.WriteAllText(blocked, "not-a-directory");
    var sourcePath = Path.Combine(database.Root, "photos", "blocked.jpg");
    WriteJpeg(sourcePath, 64, 48);
    SeedLibraryItem(database.Path, "media_blocked_cache", sourcePath, 64, 48);
    var result = RunItem(CreateExecutor(database, encoder: new ThumbnailArtifactFiles(), cacheRoot: blocked), database, "media_blocked_cache");
    Require(result is { Success: false }, "An unwritable cache must fail generation.");
    Require(ScalarOrNull(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_blocked_cache';") is null, "An unwritable cache must not change the minnex item.");
  }

  private static void SummarizesCacheBytesFromArtifactRows()
  {
    using var database = CreateDatabase();
    var firstSource = Path.Combine(database.Root, "photos", "stats-a.jpg");
    var secondSource = Path.Combine(database.Root, "photos", "stats-b.jpg");
    WriteJpeg(firstSource, 128, 96);
    WriteJpeg(secondSource, 96, 72);
    SeedLibraryItem(database.Path, "media_stats_a", firstSource, 128, 96, jobId: "job_cache_a");
    SeedLibraryItem(database.Path, "media_stats_b", secondSource, 96, 72, jobId: "job_cache_b");
    Require(RunItem(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, "media_stats_a")?.Success == true, "First job generation should succeed.");
    Require(RunItem(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, "media_stats_b")?.Success == true, "Second job generation should succeed.");
    var summary = new ThumbnailRepository(database.Path).SummarizeCache();
    Require(summary.TotalFiles == 6, "Cache accounting must count one file per enabled tier across jobs.");
    Require(summary.TotalBytes > 0, "Cache accounting must sum stored file sizes without walking the cache tree.");
    Require(summary.Tiers.Count == 3, "Cache accounting must report each size tier.");
    Require(summary.Jobs.Count == 2, "Cache accounting must report bytes by job from artifact rows.");
    Require(summary.Jobs.All(job => job.FileCount == 3 && job.ByteSize > 0), "Each job summary must count that job's artifact rows.");
    Require(summary.Jobs.Select(job => job.JobId).OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(new[] { "job_cache_a", "job_cache_b" }), "Job summaries must use the jobs that discovered the revisions.");
  }

  /// <summary>Removing a revision's tiers deletes its cache files and never touches the source file.</summary>
  private static void DeleteMediaRemovesCacheFilesNotSource()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "keep-source.jpg");
    WriteJpeg(sourcePath, 80, 60);
    var sourceBytes = File.ReadAllBytes(sourcePath);
    SeedLibraryItem(database.Path, "media_cleanup", sourcePath, 80, 60);
    var executor = CreateExecutor(database, encoder: new ThumbnailArtifactFiles());
    Require(RunItem(executor, database, "media_cleanup")?.Success == true, "Cleanup generation should succeed.");
    var cacheFile = ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_cleanup", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat);
    Require(File.Exists(cacheFile), "Generated cache files must exist before delete.");
    IReadOnlyList<string> removed;
    using (var connection = OpenConnection(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      removed = RevisionOutputs.DeleteThumbnails(command, "media_cleanup");
      transaction.Commit();
    }

    new ThumbnailRepository(database.Path, cacheRoot: database.CacheRoot).DeleteOrphanedFiles(removed);
    Require(!File.Exists(cacheFile), "Removing a revision's tiers must remove its cache files.");
    Require(File.Exists(sourcePath) && File.ReadAllBytes(sourcePath).SequenceEqual(sourceBytes), "Removing a revision's tiers must not modify source files.");
  }

  private static void ConcurrentWritesShareOneShard()
  {
    using var database = CreateDatabase();
    var encoder = new ThumbnailArtifactFiles();
    Parallel.For(0, 8, index =>
    {
      var mediaId = $"aa_item_{index:00}";
      var sourcePath = Path.Combine(database.Root, "photos", $"{mediaId}.jpg");
      WriteJpeg(sourcePath, 40, 30);
      SeedLibraryItem(database.Path, mediaId, sourcePath, 40, 30);
      Require(RunItem(CreateExecutor(database, encoder: encoder), database, mediaId)?.Success == true, $"{mediaId} should generate under concurrent shard writes.");
    });
    Require(Directory.GetFiles(Path.Combine(database.CacheRoot, "aa"), "*.jpg").Length == 24, "Concurrent workers must write every tier into the shared shard.");
  }

  private static void ScaleIdsDistributeAcrossShards()
  {
    var shards = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < 200; index++)
    {
      shards.Add(ThumbnailPaths.Shard($"m{index:000}_media"));
      shards.Add(ThumbnailPaths.Shard($"file_copy_revision_{index:x2}{new string('0', 30)}"));
    }

    Require(shards.Count > 1, "Scale ids must spread across more than one shard.");
    Require(shards.All(shard => shard.Length == 2), "Every shard must stay two characters.");
    Require(ThumbnailPaths.Shard($"file_copy_revision_{new string('a', 32)}") != "fi", "Production-shaped ids must not collapse onto the revision id prefix.");
  }

  private static void DiskFullAfterFirstTierLeavesNoPointer()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "disk-full.jpg");
    WriteJpeg(sourcePath, 80, 60);
    SeedLibraryItem(database.Path, "media_disk_full", sourcePath, 80, 60);
    var encoder = new DiskFullAfterFirstEncoder();
    var result = RunItem(CreateExecutor(database, encoder: encoder), database, "media_disk_full");
    Require(result is { Success: false }, "A disk-full mid-tier write must fail generation.");
    Require(encoder.Written.Count == 1, "The encoder must have written the first tier before the disk filled.");
    Require(!File.Exists(encoder.Written[0].FilePath), "The staged first tier must be removed after a later disk-full failure.");
    Require(!File.Exists(ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_disk_full", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat)), "A failed encode must not move a tier into the cache.");
    Require(ScalarOrNull(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_disk_full';") is null, "A disk-full mid-tier write must not change the minnex item.");
  }

  /// <summary>
  /// Two jobs can render the same item at the same time. Each render stages its tiers under its own
  /// names, so it never removes or moves the staged files of another render.
  /// </summary>
  private static void RendersStageUnderTheirOwnNames()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "concurrent-render.jpg");
    WriteJpeg(sourcePath, 64, 48);
    SeedLibraryItem(database.Path, "media_concurrent_render", sourcePath, 64, 48);
    var destination = ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_concurrent_render", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat);
    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    var otherRender = new[] { destination + ".0123456789ab.staged", destination + ".0123456789ab.staged.tmp" };
    foreach (var file in otherRender)
    {
      File.WriteAllText(file, "another render");
    }

    var encoder = new RecordingEncoder();
    var executor = CreateExecutor(database, encoder: encoder);
    Require(RunItem(executor, database, "media_concurrent_render")?.Success == true, "A render should succeed while another render of the item has staged files.");
    Require(RunItemWith(executor, database, "media_concurrent_render", """{"thumbnail":{"quality":{"small":70}}}""")?.Success == true, "A second render of the item, with other tier settings, should succeed.");

    var staged = encoder.Requests.Select(request => request.DestinationPath).ToArray();
    Require(staged.Length == 2 * ThumbnailTiers.DefaultEnabled.Count && staged.Distinct(StringComparer.Ordinal).Count() == staged.Length, "Every render should stage every tier under a name of its own.");
    Require(staged.All(path => path.EndsWith(".staged", StringComparison.Ordinal) && !File.Exists(path)), "A render should move or remove each of its staged files.");
    Require(otherRender.All(file => File.ReadAllText(file) == "another render"), "A render must not remove or replace the staged files of another render.");
    Require(File.Exists(destination) && File.ReadAllText(destination) != "another render", "A render should move its own tier into place.");
  }

  /// <summary>
  /// A killed render leaves its staged tier files; the startup sweep removes the ones written before
  /// the cutoff and keeps newer staged files, committed tier files and files outside the shards.
  /// </summary>
  /// <summary>
  /// Creates a folder link whose target does not exist: a symbolic link, or on Windows without the
  /// symbolic-link privilege a junction. False when the platform allows neither.
  /// </summary>
  private static bool TryLinkToMissingFolder(string link, string target)
  {
    try
    {
      Directory.CreateSymbolicLink(link, target);
      return true;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
    }

    if (!OperatingSystem.IsWindows())
    {
      return false;
    }

    using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
    {
      ArgumentList = { "/c", "mklink", "/J", link, target },
      UseShellExecute = false,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      CreateNoWindow = true,
    })!;
    mklink.WaitForExit();
    return mklink.ExitCode == 0;
  }

  private static void StartupSweepRemovesOnlyStaleStagedFiles()
  {
    var cacheRoot = Path.Combine(Path.GetTempPath(), "minnex-staged-sweep", Guid.NewGuid().ToString("N"));
    var unreadableShard = Path.Combine(cacheRoot, "00");
    try
    {
      var cutoff = DateTime.UtcNow.AddMinutes(-15);
      var tier = ThumbnailPaths.AbsoluteFile(cacheRoot, "media_killed_render", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat);
      var otherTier = ThumbnailPaths.AbsoluteFile(cacheRoot, "zz_other_item", ThumbnailTiers.Large, ThumbnailTiers.WebpFormat);
      var stale = new[] { tier + ".0123456789ab.staged", tier + ".0123456789ab.staged.tmp", otherTier + ".ba9876543210.staged" };
      var live = otherTier + ".ffffffffffff.staged";
      var outside = Path.Combine(cacheRoot, "unrelated.staged");
      foreach (var file in stale.Append(tier).Append(live).Append(outside))
      {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "tier");
      }

      foreach (var file in stale.Append(tier).Append(outside))
      {
        File.SetLastWriteTimeUtc(file, cutoff.AddHours(-2));
      }

      var deleted = ThumbnailStagedFiles.DeleteStale(cacheRoot, cutoff);
      Require(deleted == stale.Length, $"The sweep should delete every staged file written before the cutoff, deleted {deleted}: {string.Join(", ", stale.Where(File.Exists))}.");
      Require(stale.All(file => !File.Exists(file)), "Stale staged files and partial writes should be gone.");
      Require(File.Exists(tier) && File.Exists(live) && File.Exists(outside), "The sweep must keep committed tiers, newer staged files and files outside the shard folders.");
      Require(ThumbnailStagedFiles.DeleteStale(Path.Combine(cacheRoot, "missing"), cutoff) == 0, "A cache without thumbnails deletes nothing.");

      // A turned thumbnail killed while it was written lies one folder deeper.
      var turned = Path.Combine(cacheRoot, TurnedThumbnails.Folder, "ab", "ab12-1.jpg.0123456789ab.staged");
      Directory.CreateDirectory(Path.GetDirectoryName(turned)!);
      File.WriteAllText(turned, "turned");
      File.SetLastWriteTimeUtc(turned, cutoff.AddHours(-2));
      Require(ThumbnailStagedFiles.DeleteStale(cacheRoot, cutoff) == 1 && !File.Exists(turned), "A staged turned thumbnail is swept too.");

      // A shard folder that cannot be read, here a link to a folder that is gone, is skipped and
      // the sweep goes on with the next shard.
      if (!TryLinkToMissingFolder(unreadableShard, Path.Combine(cacheRoot, "missing-shard")))
      {
        return;
      }

      File.WriteAllText(stale[0], "tier");
      File.SetLastWriteTimeUtc(stale[0], cutoff.AddHours(-2));
      Require(ThumbnailStagedFiles.DeleteStale(cacheRoot, cutoff) == 1 && !File.Exists(stale[0]), "A shard folder that cannot be read must not stop the sweep of the other shards.");
    }
    finally
    {
      // A recursive delete cannot remove a link to a missing folder, so the link goes first.
      if (new DirectoryInfo(unreadableShard).LinkTarget is not null)
      {
        if (OperatingSystem.IsWindows())
        {
          Directory.Delete(unreadableShard);
        }
        else
        {
          File.Delete(unreadableShard);
        }
      }

      if (Directory.Exists(cacheRoot))
      {
        Directory.Delete(cacheRoot, recursive: true);
      }
    }
  }

  private static void CancellationAfterFirstTierLeavesNoFilesAndNoPointer()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "cancel-tiers.jpg");
    WriteJpeg(sourcePath, 90, 60);
    SeedLibraryItem(database.Path, "media_cancel_tiers", sourcePath, 90, 60);
    using var cancellation = new CancellationTokenSource();
    var encoder = new CancelAfterFirstEncoder(cancellation);
    Require(
            RunItem(CreateExecutor(database, encoder: encoder), database, "media_cancel_tiers", cancellation.Token) is null,
            "Cancellation after the first tier must release the item without a result.");
    Require(encoder.Written.Count == 1, "The encoder must have written the first tier before the cancellation.");
    Require(!File.Exists(encoder.Written[0].FilePath), "Cancellation must remove the staged tier.");
    Require(!File.Exists(ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_cancel_tiers", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat)), "Cancellation must not move a tier into the cache.");
    Require(ScalarOrNull(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_cancel_tiers';") is null, "The minnex item must stay unchanged until every enabled tier exists.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_cancel_tiers';") == 0, "A released item must not write artifact rows.");
  }

  /// <summary>
  /// A cancellation after every tier is encoded, but before the tiers move into place, releases the
  /// item and leaves the committed tier files and rows as they were.
  /// </summary>
  private static void CancellationAfterTheLastTierKeepsTheCommittedTiers()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "cancel-before-move.jpg");
    WriteJpeg(sourcePath, 90, 60);
    SeedLibraryItem(database.Path, "media_cancel_before_move", sourcePath, 90, 60);
    Require(RunItem(CreateExecutor(database), database, "media_cancel_before_move")?.Success == true, "The first render should commit the tiers.");
    var tierFiles = ThumbnailTiers.DefaultEnabled
        .Select(tier => ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_cancel_before_move", tier, ThumbnailTiers.JpegFormat))
        .ToArray();
    foreach (var file in tierFiles)
    {
      File.WriteAllText(file, "committed tier");
    }

    var rowsBefore = Scalar<string>(database.Path, "SELECT group_concat(size_tier || ':' || content_sha256, ',') FROM (SELECT size_tier, content_sha256 FROM thumbnail_artifacts WHERE revision_id = 'media_cancel_before_move' ORDER BY size_tier);");
    using var cancellation = new CancellationTokenSource();
    var encoder = new CancelAfterLastEncoder(cancellation);
    Require(
            RunItemWith(CreateExecutor(database, encoder: encoder), database, "media_cancel_before_move", """{"thumbnail":{"quality":{"small":70}}}""", cancellation.Token) is null,
            "A cancellation after the last tier must release the item without a result.");
    Require(encoder.Written.Count == tierFiles.Length && encoder.Written.All(file => !File.Exists(file.FilePath)), "Every tier was encoded, and every staged tier must be removed.");
    Require(tierFiles.All(file => File.ReadAllText(file) == "committed tier"), "A cancellation before the move must keep the committed tier files.");
    Require(
            Scalar<string>(database.Path, "SELECT group_concat(size_tier || ':' || content_sha256, ',') FROM (SELECT size_tier, content_sha256 FROM thumbnail_artifacts WHERE revision_id = 'media_cancel_before_move' ORDER BY size_tier);") == rowsBefore,
            "A cancellation before the move must keep the committed tier rows.");
  }

  private sealed class RecordingEncoder : IThumbnailArtifactEncoder
  {
    public List<ThumbnailEncodeRequest> Requests { get; } = [];

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
    {
      Requests.AddRange(requests);
      return new ThumbnailStubEncoder().EncodeAll(requests, cancellationToken);
    }
  }

  private sealed class CancelAfterLastEncoder : IThumbnailArtifactEncoder
  {
    private readonly CancellationTokenSource cancellation;

    public CancelAfterLastEncoder(CancellationTokenSource cancellation)
    {
      this.cancellation = cancellation;
    }

    public List<ThumbnailEncodedFile> Written { get; } = [];

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
    {
      var render = new ThumbnailStubEncoder().EncodeAll(requests, cancellationToken);
      Written.AddRange(render.Files);
      cancellation.Cancel();
      return render;
    }
  }

  private sealed class DiskFullAfterFirstEncoder : IThumbnailArtifactEncoder
  {
    public List<ThumbnailEncodedFile> Written { get; } = [];

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
    {
      var first = new ThumbnailStubEncoder().Encode(requests[0]);
      Written.Add(first);
      throw new IOException("There is not enough space on the disk.");
    }
  }

  private sealed class CancelAfterFirstEncoder : IThumbnailArtifactEncoder
  {
    private readonly CancellationTokenSource cancellation;

    public CancelAfterFirstEncoder(CancellationTokenSource cancellation)
    {
      this.cancellation = cancellation;
    }

    public List<ThumbnailEncodedFile> Written { get; } = [];

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
    {
      var written = new List<ThumbnailEncodedFile>();
      foreach (var request in requests)
      {
        cancellationToken.ThrowIfCancellationRequested();
        written.Add(new ThumbnailStubEncoder().Encode(request));
        Written.Add(written[^1]);
        cancellation.Cancel();
        cancellation.Token.ThrowIfCancellationRequested();
      }

      return new ThumbnailRender(written, ThumbnailStubEncoder.HashPixels);
    }
  }

  private static void ATurnedThumbnailIsTurnedOnceAndKept()
  {
    var cacheRoot = Path.Combine(Path.GetTempPath(), "minnex-turned-thumbs", Guid.NewGuid().ToString("N"));
    try
    {
      var source = Path.Combine(cacheRoot, "ab", "media_turn.small.jpg");
      WriteJpeg(source, 40, 20);
      var first = TurnedThumbnails.Ensure(cacheRoot, source, "cafe01", webp: false, quarterTurns: 1);
      Require(first is not null && File.Exists(first) && ThumbnailCacheRoot.Contains(cacheRoot, first), "A turned thumbnail is a file in the thumbnail cache.");
      using (var turned = NetVips.Image.NewFromFile(first!))
      {
        Require(turned.Width == 20 && turned.Height == 40, "A quarter turn swaps the sides of the picture.");
      }

      var madeAt = File.GetLastWriteTimeUtc(first!);
      File.SetLastWriteTimeUtc(first!, madeAt.AddHours(-1));
      var again = TurnedThumbnails.Ensure(cacheRoot, source, "cafe01", webp: false, quarterTurns: 1);
      Require(again == first && File.GetLastWriteTimeUtc(first!) == madeAt.AddHours(-1), "Asked again, the kept file is served and nothing is encoded again.");
      var other = TurnedThumbnails.Ensure(cacheRoot, source, "cafe01", webp: false, quarterTurns: 2);
      Require(other != first && File.Exists(other), "Another number of turns is another file.");
      Require(TurnedThumbnails.Ensure(cacheRoot, source, null, webp: false, quarterTurns: 1) is null, "A thumbnail without a content hash has nothing to name its turned file by.");
      Require(TurnedThumbnails.Tag("cafe01", 1) != TurnedThumbnails.Tag("cafe01", 3), "The tag changes with the turns, so a picture turned again is fetched again.");
      Require(Directory.GetFiles(cacheRoot, "*.tmp", SearchOption.AllDirectories).Length == 0, "No half-written file is left.");

      // A large thumbnail is far taller than what a decoder reading from top to bottom keeps: every turn of it is made.
      var large = Path.Combine(cacheRoot, "cd", "media_turn.large.jpg");
      WriteJpeg(large, 1600, 1200);
      foreach (var turns in new[] { 1, 2, 3 })
      {
        var file = TurnedThumbnails.Ensure(cacheRoot, large, "cd02", webp: false, quarterTurns: turns);
        using var turned = NetVips.Image.NewFromFile(file!);
        Require(turns % 2 == 1 ? turned.Width == 1200 && turned.Height == 1600 : turned.Width == 1600 && turned.Height == 1200, $"A large thumbnail turned {turns} times is made, in its turned shape.");
      }

      var webpLarge = Path.Combine(cacheRoot, "cd", "media_turn.large.webp");
      using (var picture = NetVips.Image.Black(1200, 1600) + new[] { 16d, 32d, 64d })
      {
        picture.Webpsave(webpLarge, q: 80);
      }

      using (var turned = NetVips.Image.NewFromBuffer(TurnedThumbnails.Turn(webpLarge, webp: true, quarterTurns: 3)))
      {
        Require(turned.Width == 1600 && turned.Height == 1200, "A large WebP thumbnail is turned too.");
      }
    }
    finally
    {
      Directory.Delete(cacheRoot, recursive: true);
    }
  }

  private static void ServingCacheTracksLruTiersAndBatchQueryPlans()
  {
    var cache = new ThumbnailServingCache(maxRoutes: 2);
    var first = ThumbnailRouteEntry.FromTiers(0, new[]
    {
      new ThumbnailTierRoute(ThumbnailTiers.Medium, "thumbnails/aa/first.medium.jpg", ThumbnailTiers.JpegFormat, new string('a', 64)),
    });
    var second = ThumbnailRouteEntry.FromTiers(1, new[]
    {
      new ThumbnailTierRoute(ThumbnailTiers.Small, "thumbnails/bb/second.small.jpg", ThumbnailTiers.JpegFormat, new string('b', 64)),
      new ThumbnailTierRoute(ThumbnailTiers.Large, "thumbnails/bb/second.large.jpg", ThumbnailTiers.JpegFormat, new string('c', 64)),
    });
    var third = ThumbnailRouteEntry.FromTiers(0, new[]
    {
      new ThumbnailTierRoute(ThumbnailTiers.Small, "thumbnails/cc/third.small.jpg", ThumbnailTiers.JpegFormat, new string('d', 64)),
    });

    cache.Set("item_1", "20260101", first);
    cache.Set("item_2", "20260101t1", second);
    Require(cache.TryGet("item_1", "20260101", out var hitFirst) && hitFirst is not null, "First item should hit and refresh LRU recency.");
    Require(hitFirst!.SelectTier(ThumbnailTiers.Small)?.SizeTier == ThumbnailTiers.Medium, "Small should fall back to medium.");
    Require(hitFirst.SelectTier(ThumbnailTiers.Large)?.SizeTier == ThumbnailTiers.Medium, "Large should fall back to medium.");

    cache.Set("item_3", "20260101", third);
    Require(cache.Count == 2, "Serving cache must enforce its maximum route capacity.");
    Require(cache.TryGet("item_1", "20260101", out _), "Recently read entry must survive LRU eviction.");
    Require(!cache.TryGet("item_2", "20260101t1", out _), "Least-recently-used entry must be evicted.");

    cache.Evict("item_1", "20260101");
    Require(!cache.TryGet("item_1", "20260101", out _), "Evict must remove the matching versioned route.");
    var genBefore = cache.CaptureGeneration();
    cache.Set("item_4", "20260101", first);
    cache.Set("item_4", "20260101t1", second);
    cache.EvictItem("item_4");
    Require(!cache.TryGet("item_4", "20260101", out _) && !cache.TryGet("item_4", "20260101t1", out _), "EvictItem must remove all cached versions of an item.");
    Require(!cache.SetIfUnchanged("item_4", "20260101", first, genBefore), "Stale read captured before EvictItem must not resurrect an evicted route.");
    Require(cache.SetBatchIfUnchanged(new[] { ("item_4", "20260101", first) }, genBefore) == 0, "Stale batch captured before EvictItem must not insert routes.");
    var genAfter = cache.CaptureGeneration();
    Require(cache.SetBatchIfUnchanged(new[] { ("item_4", "20260101", first) }, genAfter) == 1, "Fresh batch must insert when generation is unchanged.");
    cache.Clear();
    Require(cache.Count == 0, "Clear must empty the serving cache.");

    // Verify single-read FindShownThumbnailWithTurns and EXPLAIN QUERY PLAN for both queries.
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "route_plan.jpg");
    WriteJpeg(sourcePath, 128, 96);
    SeedLibraryItem(database.Path, "media_route_plan", sourcePath, 128, 96);
    Require(RunItem(CreateExecutor(database, encoder: new ThumbnailArtifactFiles()), database, "media_route_plan")?.Success == true, "Thumbnail encode should succeed.");

    var identity = new LibraryIdentityQueries(database.Path);
    var (found, resolvedId, thumb, turns, cacheVersion, route) = identity.FindShownThumbnailWithTurns("media_route_plan", ThumbnailTiers.Medium);
    Require(found && resolvedId == "media_route_plan" && thumb is not null && turns == 0 && !string.IsNullOrEmpty(cacheVersion) && route is not null, "FindShownThumbnailWithTurns should return canonical id, tier, turns, version, and route in one read.");
    Require(route!.Small is not null && route.Medium is not null && route.Large is not null, "Route should carry all generated tiers.");

    // Verify deleting a minnex item triggers ItemStateChanged and evicts cached routes so deleted items never leak pixels.
    var itemService = new MinnexItemService(database.Path);
    var liveCache = new ThumbnailServingCache();
    itemService.ItemStateChanged += liveCache.EvictItem;
    liveCache.Set("media_route_plan", cacheVersion!, route);
    Require(liveCache.TryGet("media_route_plan", cacheVersion!, out _), "Active item route should be cached before delete.");
    itemService.Delete("media_route_plan");
    Require(!liveCache.TryGet("media_route_plan", cacheVersion!, out _), "Deleting a minnex item must evict its cached thumbnail route.");
    var (foundAfterDelete, _, _, _, _, _) = identity.FindShownThumbnailWithTurns("media_route_plan", ThumbnailTiers.Medium);
    Require(!foundAfterDelete, "Deleted minnex item must not resolve a thumbnail from SQLite.");
    itemService.Restore("media_route_plan");

    // Verify SidecarApi.CacheFile early 304, wildcard If-None-Match: *, HEAD, direct pooled read, and missing-file header hygiene.
    var cacheRoot = ThumbnailCacheRoot.Resolve(database.Path);
    var existingFile = thumb!.FilePath;
    var existingSha = thumb.ContentSha256!;
    var ctx304 = new Microsoft.AspNetCore.Http.DefaultHttpContext();
    ctx304.Request.Method = Microsoft.AspNetCore.Http.HttpMethods.Get;
    ctx304.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?v=" + cacheVersion);
    ctx304.Request.Headers.IfNoneMatch = $"\"{existingSha}\"";
    var res304 = SidecarApi.CacheFile(ctx304, cacheRoot, existingFile, "image/jpeg", existingSha);
    Require(res304 is not null, "Matching specific If-None-Match must return 304 result.");
    Require(ctx304.Response.Headers.ETag == $"\"{existingSha}\"", "304 must carry strong ETag.");

    var ctxWildcard = new Microsoft.AspNetCore.Http.DefaultHttpContext();
    ctxWildcard.Request.Method = Microsoft.AspNetCore.Http.HttpMethods.Get;
    ctxWildcard.Request.Headers.IfNoneMatch = "*";
    var resWildcard = SidecarApi.CacheFile(ctxWildcard, cacheRoot, existingFile, "image/jpeg", existingSha);
    Require(resWildcard is Microsoft.AspNetCore.Http.IStatusCodeHttpResult { StatusCode: 304 }, "Wildcard If-None-Match: * must return 304 for existing <= 256 KB file.");

    var ctxMissing = new Microsoft.AspNetCore.Http.DefaultHttpContext();
    ctxMissing.Request.Method = Microsoft.AspNetCore.Http.HttpMethods.Get;
    ctxMissing.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?v=" + cacheVersion);
    ctxMissing.Request.Headers.IfNoneMatch = "*";
    var resMissing = SidecarApi.CacheFile(ctxMissing, cacheRoot, Path.Combine(cacheRoot, "missing_file.jpg"), "image/jpeg", existingSha);
    Require(resMissing is null && ctxMissing.Response.Headers.CacheControl.Count == 0 && ctxMissing.Response.Headers.ETag.Count == 0, "Missing file must return null without stamping immutable Cache-Control or ETag headers.");

    // Verify ThumbnailCacheRoot.Contains rejects a symlink escaping outside cacheRoot.
    var outsideFile = Path.Combine(database.Root, "outside_secret.jpg");
    File.WriteAllBytes(outsideFile, new byte[] { 1, 2, 3 });
    var escapeLink = Path.Combine(cacheRoot, "escape_link.jpg");
    if (!OperatingSystem.IsWindows())
    {
      File.CreateSymbolicLink(escapeLink, outsideFile);
      try
      {
        Require(!ThumbnailCacheRoot.Contains(cacheRoot, escapeLink), "ThumbnailCacheRoot.Contains must reject symlinks escaping cacheRoot.");
      }
      finally
      {
        File.Delete(escapeLink);
      }
    }

    using var connection = PipelineSqlite.OpenRead(database.Path);
    static string ExplainPlan(Microsoft.Data.Sqlite.SqliteConnection conn, string sql)
    {
      using var cmd = conn.CreateCommand();
      cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
      var lines = new List<string>();
      using var reader = cmd.ExecuteReader();
      while (reader.Read()) lines.Add(reader.GetString(3));
      return string.Join("\n", lines);
    }

    var singlePlan = ExplainPlan(connection, """
        SELECT m.state,
               COALESCE(turn.quarter_turns, 0),
               tier.size_tier,
               tier.file_path,
               tier.format,
               tier.content_sha256,
               tier.generated_at
        FROM minnex_items AS m
        LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
        LEFT JOIN file_copy_intent AS turn ON turn.file_copy_id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
        LEFT JOIN thumbnail_artifacts AS tier ON tier.revision_id = m.shown_revision_id AND tier.size_tier IN ('small', 'medium', 'large')
        WHERE m.id = 'media_route_plan';
        """);
    Require(!singlePlan.Contains("SCAN ", StringComparison.Ordinal)
        && !singlePlan.Contains("USE TEMP B-TREE", StringComparison.Ordinal),
        $"FindShownThumbnailWithTurns must use indexed seeks only with zero scans or temp B-trees; plan:\n{singlePlan}");

    var batchPlan = ExplainPlan(connection, """
        SELECT tier.revision_id, tier.size_tier, tier.file_path, tier.format, tier.content_sha256
        FROM json_each('["media_route_plan"]') AS wanted
        CROSS JOIN thumbnail_artifacts AS tier ON tier.revision_id = wanted.value AND tier.size_tier IN ('small', 'medium', 'large');
        """);
    var wantedPos = batchPlan.IndexOf("wanted", StringComparison.Ordinal);
    var tierPos = batchPlan.IndexOf("tier", StringComparison.Ordinal);
    Require(wantedPos >= 0 && tierPos > wantedPos
        && !batchPlan.Contains("idx_thumbs_tier", StringComparison.Ordinal)
        && !batchPlan.Contains("SCAN tier", StringComparison.Ordinal)
        && !batchPlan.Contains("USE TEMP B-TREE", StringComparison.Ordinal)
        && batchPlan.Contains("revision_id=?", StringComparison.Ordinal),
        $"Batch thumbnail route priming must drive from wanted and seek tier by revision_id=?; plan:\n{batchPlan}");

    // Benchmark 200 thumbnail route resolutions: legacy 2-open path vs merged 1-open vs pre-warmed RAM cache.
    const int iterations = 200;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    for (var i = 0; i < iterations; i++)
    {
      _ = identity.FindShownThumbnail("media_route_plan", ThumbnailTiers.Medium);
      _ = identity.QuarterTurnsOf("media_route_plan");
    }
    var twoOpensMs = sw.Elapsed.TotalMilliseconds;

    sw.Restart();
    for (var i = 0; i < iterations; i++)
    {
      _ = identity.FindShownThumbnailWithTurns("media_route_plan", ThumbnailTiers.Medium);
    }
    var oneOpenMs = sw.Elapsed.TotalMilliseconds;

    var benchCache = new ThumbnailServingCache();
    benchCache.Set("media_route_plan", cacheVersion!, route);
    sw.Restart();
    for (var i = 0; i < iterations; i++)
    {
      Require(benchCache.TryGet("media_route_plan", cacheVersion!, out var hit) && hit.SelectTier(ThumbnailTiers.Medium) is not null, "Warmed route must hit cache.");
    }
    var cachedMs = sw.Elapsed.TotalMilliseconds;
    Console.WriteLine($"[ThumbnailRouteBench] {iterations} resolutions: legacy 2-open={twoOpensMs:F2} ms, merged 1-open={oneOpenMs:F2} ms, warmed-cache={cachedMs:F3} ms");
  }

  private static void WriteJpeg(string path, int width, int height)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var image = NetVips.Image.Black(width, height) + new[] { 16d, 32d, 64d };
    image.Jpegsave(path, q: 80, keep: NetVips.Enums.ForeignKeep.None);
  }
}
