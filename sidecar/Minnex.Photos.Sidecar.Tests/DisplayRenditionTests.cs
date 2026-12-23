using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;
using static ThumbnailTestSupport;

internal static class DisplayRenditionTests
{
  private static readonly TimeSpan Patience = TestWait.Limit;

  private static void Require(bool condition, string message) =>
          ThumbnailTestSupport.Require(condition, message);

  public static async Task RunAsync(string repoRoot)
  {
    DisplayRowsBelongToARevisionThatExists();
    ThumbnailLookupServesTheTierOrItsNearestNeighbourAndReportsMissingTiers();
    OnlyTheViewerNativeListSkipsTheRendition();
    await ConcurrentRequestsShareOneRenderAndTheSecondCallIsCachedAsync();
    await NativeFormatIsNeverRenderedAsync();
    await RenderStopsOnlyWhenEveryRequestLeftAsync();
    await ANewRequestWaitsForACancelledRenderToStopAsync();
    await ARenderThatNewTiersSupersededIsMadeAgainAsync();
    await AFailedRenderIsRememberedUntilTheTiersChangeAsync();
    await AFailureThatCanPassIsNotRememberedAsync();
    await ARenditionThatCannotBeRecordedLeavesNoFileAsync();
    await CorpusStillsAreRenderedUprightAsync(repoRoot);
    await ViewRenderIsNotStarvedByAFullImportToolGateAsync();
    InteractiveGateServesViewsBeforePrefetches();
    ThreeSlotsRenderAViewAndTwoPrefetchesTogether();
    APromotedPrefetchLeavesTheNextPrefetchItsSlot();
    await APrefetchRunsItsToolsBelowNormalPriorityUntilAViewJoinsAsync();
  }

  /// <summary>A display row sits next to the tiers of a revision; a revision that is gone takes none.</summary>
  private static void DisplayRowsBelongToARevisionThatExists()
  {
    using var database = CreateDatabase();
    var item = SeedLibraryItem(database.Path, "media_display_row", Path.Combine(database.Root, "photos", "display-row.heic"), 4000, 3000);
    var displayPath = ThumbnailPaths.AbsoluteFile(database.CacheRoot, item.RevisionId, ThumbnailTiers.Display, ThumbnailTiers.JpegFormat);
    var display = new ThumbnailArtifactWrite(
            ThumbnailTiers.Display,
            displayPath,
            2048,
            1536,
            10,
            ThumbnailTiers.JpegFormat,
            ThumbnailTiers.DerivedThumbnailClass,
            ThumbnailDecodePaths.ImagePrep,
            ThumbnailTiers.JpegEncodePath,
            ThumbnailTiers.DisplayQuality,
            "{}",
            new ThumbnailSourceLineage(item.RevisionId, "display-row.heic", 42_000, Sha256: null),
            new string('a', 64));
    var repository = new ThumbnailRepository(database.Path);
    Require(repository.UpsertDisplayArtifact(item.RevisionId, display, tierVersion: null) == DisplayArtifactWrite.Stored, "A display row of a revision without tiers must be accepted.");
    Require(repository.UpsertDisplayArtifact("file_copy_revision_gone", display, tierVersion: null) == DisplayArtifactWrite.RevisionMissing, "A revision that is gone must take no display row.");
    Require(repository.FindDisplayArtifact(item.RevisionId)?.FilePath == displayPath, "The display row must be found by its revision.");
    Require(
            ScalarOrNull(database.Path, "SELECT file_path FROM thumbnail_artifacts WHERE revision_id = 'media_display_row' AND size_tier = 'display';") as string == ThumbnailPaths.RelativeFile(item.RevisionId, ThumbnailTiers.Display, ThumbnailTiers.JpegFormat),
            "The display row stores its file relative to the library folder.");
  }

  /// <summary>
  /// The thumbnail route serves the tier asked for of the revision a minnex item shows, or its
  /// nearest neighbour, and the listing names the version of the shown revision's tiers.
  /// </summary>
  private static void ThumbnailLookupServesTheTierOrItsNearestNeighbourAndReportsMissingTiers()
  {
    using var database = CreateDatabase();
    var photo = SeedLibraryItem(database.Path, "media_tiers", Path.Combine(database.Root, "photos", "tiers.heic"), 4000, 3000);
    var bare = SeedLibraryItem(database.Path, "media_bare", Path.Combine(database.Root, "photos", "bare.heic"), 4000, 3000);
    new ThumbnailRepository(database.Path).ReplaceArtifactSet(database, photo.RevisionId, CompleteSet(photo.RevisionId, database.CacheRoot, 4000, 3000), ThumbnailTiers.DefaultEnabled);
    var library = new LibraryIdentityQueries(database.Path);

    var source = library.FindShownFile(photo.MinnexItemId);
    Require(source is { Error: null, FileFormat: "heic" } && source.RevisionId == photo.RevisionId && source.FilePath == photo.SourcePath, "A minnex item must resolve to the file of the revision it shows.");
    var (found, large) = library.FindShownThumbnail(photo.MinnexItemId, ThumbnailTiers.Large);
    Require(found && large is { SizeTier: ThumbnailTiers.Large } && File.Exists(large.FilePath) && large.ContentSha256?.Length == 64, "The large tier must be served with its content version.");

    Execute(database.Path, "DELETE FROM thumbnail_artifacts WHERE revision_id = 'media_tiers' AND size_tier IN ('large', 'small');");
    Require(library.FindShownThumbnail(photo.MinnexItemId, ThumbnailTiers.Large).Thumbnail?.SizeTier == ThumbnailTiers.Medium, "A missing large tier must fall back to the next smaller tier.");
    Require(library.FindShownThumbnail(photo.MinnexItemId, ThumbnailTiers.Small).Thumbnail?.SizeTier == ThumbnailTiers.Medium, "A missing small tier must fall back to the next larger tier.");
    Require(library.FindShownThumbnail(bare.MinnexItemId, ThumbnailTiers.Medium) is (true, null), "A minnex item without tiers must report that no thumbnail exists yet.");
    Require(library.FindShownThumbnail("minnex_item_missing", ThumbnailTiers.Medium) is (false, null), "An unknown minnex item must not resolve.");
    Require(library.FindShownFile("minnex_item_missing").Error == "minnex_item_not_found", "An unknown minnex item must have no file.");

    var listed = library.ListMinnexItems().Items.ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
    Require(listed[photo.MinnexItemId].ShownRevisionId == photo.RevisionId && listed[photo.MinnexItemId].TierVersion is not null, "The listing must name the shown revision and the version of its tiers.");
    Require(listed[bare.MinnexItemId].TierVersion is null, "A minnex item without tiers must list no tier version.");
  }

  private static void OnlyTheViewerNativeListSkipsTheRendition()
  {
    foreach (var native in new[] { "jpg", "jpeg", "jpe", "png", "apng", "gif", "webp", "avif", "bmp", "ico", "svg", "mp4", "webm" })
    {
      Require(ViewerNativeFormats.IsNative(native), $"'{native}' is shown from the original.");
    }

    var catalog = MediaFormatCatalog.CreateDefault();
    var renditioned = catalog.Entries
            .Where(entry => entry.Kind != MediaFormatKind.Sidecar)
            .SelectMany(entry => entry.IntakeExtensions)
            .Where(extension => !ViewerNativeFormats.IsNative(extension))
            .ToHashSet(StringComparer.Ordinal);
    foreach (var format in new[] { "heic", "heif", "tif", "tiff", "jxl", "jp2", "psd", "xcf", "hdr", "exr", "pct", "emf", "tga", "pcx", "dds", "dng", "cr3", "nef", "arw", "avi", "mkv", "mts", "ogv" })
    {
      Require(!ViewerNativeFormats.IsNative(format), $"'{format}' must get a display rendition.");
    }

    Require(renditioned.Contains("heic") && renditioned.Contains("cr2") && renditioned.Contains("psd"), "Catalog formats outside the native list get a rendition.");

    // Every video is listed as a video, so the viewer notes that it shows the keyframe of one it cannot play.
    Require(
            new[] { "mp4", "mov", "webm", "avi", "mkv", "mts", "ogv", "wmv" }.All(ViewerNativeFormats.IsAnyVideo)
            && !new[] { "jpg", "heic", "gif", "cr2" }.Any(ViewerNativeFormats.IsAnyVideo),
            "Every catalog video, native or not, must be listed as a video.");
    Require(ViewerNativeFormats.IsVideo("mp4") && !ViewerNativeFormats.IsVideo("gif"), "Only native video formats play in the viewer.");
  }

  private static async Task ConcurrentRequestsShareOneRenderAndTheSecondCallIsCachedAsync()
  {
    using var database = CreateDatabase();
    var item = SeedLibraryItem(database.Path, "media_shared", Path.Combine(database.Root, "photos", "shared.tif"), 3000, 2000);
    var decoder = new GatedStillDecoder(WriteStill(database.Root, 3000, 2000));
    var service = new DisplayRenditionService(database.Path, database.CacheRoot, decoder);

    // Every request joins before the decode may finish.
    var requests = Enumerable.Range(0, 5)
            .Select(index => service.GetAsync(item.RevisionId, index == 0 ? DisplayRenditionPriority.Prefetch : DisplayRenditionPriority.View, CancellationToken.None))
            .ToArray();
    Require(decoder.Started.Wait(Patience), "The shared render must start.");
    decoder.Release.Set();
    var results = await Task.WhenAll(requests).WaitAsync(Patience);

    Require(decoder.Calls == 1, $"Five concurrent requests must share one decode; decoded {decoder.Calls} times.");
    Require(results.All(result => result.Status == DisplayRenditionStatus.Ready && result.FilePath == results[0].FilePath && result.ContentSha256 == results[0].ContentSha256), "Every request must receive the same rendition.");
    var bytes = File.ReadAllBytes(results[0].FilePath!);
    Require(Convert.ToHexStringLower(SHA256.HashData(bytes)) == results[0].ContentSha256, "The content version must be the SHA-256 of the rendition bytes.");
    Require(results[0].FilePath == ThumbnailPaths.AbsoluteFile(database.CacheRoot, item.RevisionId, ThumbnailTiers.Display, ThumbnailTiers.JpegFormat), "The rendition must sit next to the tiers.");
    using (var rendition = Image.NewFromFile(results[0].FilePath!, access: Enums.Access.Sequential))
    {
      Require((rendition.Width, rendition.Height) == (2048, 1365), $"A 3000x2000 still must render at 2048 on its long edge; got {rendition.Width}x{rendition.Height}.");
    }

    var row = new ThumbnailRepository(database.Path).ListByRevisionId(item.RevisionId).Single(artifact => artifact.SizeTier == ThumbnailTiers.Display);
    Require(row.ContentSha256 == results[0].ContentSha256 && row.Quality == ThumbnailTiers.DisplayQuality && row.Format == ThumbnailTiers.JpegFormat, "The display tier row must record the rendition.");
    using (var settings = JsonDocument.Parse(row.SettingsJson))
    {
      Require(settings.RootElement.GetProperty("max_dimension").GetInt32() == 2048 && !settings.RootElement.GetProperty("limited_by_decode").GetBoolean(), "The settings must record the display size.");
    }

    var cached = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None);
    Require(cached.Status == DisplayRenditionStatus.Ready && !cached.Rendered && cached.ContentSha256 == results[0].ContentSha256 && decoder.Calls == 1, "The second call must be served from the cache without a decode.");

    // Generating the tiers again drops the stale rendition with the rows it replaces.
    var orphans = new List<string>();
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      new ThumbnailRepository(database.Path).ReplaceArtifactSet(command, item.RevisionId, CompleteSet(item.RevisionId, database.CacheRoot, 3000, 2000), ThumbnailTiers.DefaultEnabled, orphanedFiles: orphans);
      transaction.Commit();
    }

    new ThumbnailRepository(database.Path, cacheRoot: database.CacheRoot).DeleteOrphanedFiles(orphans);
    Require(!File.Exists(results[0].FilePath!) && new ThumbnailRepository(database.Path).ListByRevisionId(item.RevisionId).All(artifact => artifact.SizeTier != ThumbnailTiers.Display), "New tiers must remove the old display rendition and its row.");
  }

  /// <summary>
  /// A native image is shown from its original. A native video gets its keyframe as a rendition,
  /// which the display route makes only when the viewer asks for it after the player failed.
  /// </summary>
  private static async Task NativeFormatIsNeverRenderedAsync()
  {
    using var database = CreateDatabase();
    var item = SeedLibraryItem(database.Path, "media_native", Path.Combine(database.Root, "photos", "native.jpg"), 3000, 2000);
    var video = SeedLibraryItem(database.Path, "media_video", Path.Combine(database.Root, "photos", "clip.mov"), 1920, 1080);
    var decoder = new GatedStillDecoder(WriteStill(database.Root, 1920, 1080));
    decoder.Release.Set();
    var service = new DisplayRenditionService(database.Path, database.CacheRoot, decoder);

    var result = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);

    Require(result.Status == DisplayRenditionStatus.NativeFormat, "A native format must be shown from its original.");
    Require(decoder.Calls == 0, "A native format must not be decoded for display.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE size_tier = 'display';") == 0, "A native format must not get a display row.");

    Require(service.FindCached(video.RevisionId) is null, "A native video has no keyframe rendition before one is asked for.");
    var keyframe = await service.GetAsync(video.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);
    Require(keyframe.Status == DisplayRenditionStatus.Ready && decoder.Calls == 1 && service.FindCached(video.RevisionId)?.FilePath == keyframe.FilePath, $"A native video must get a keyframe rendition when asked; got {keyframe.Status}.");
  }

  private static async Task RenderStopsOnlyWhenEveryRequestLeftAsync()
  {
    using var database = CreateDatabase();
    var item = SeedLibraryItem(database.Path, "media_abandoned", Path.Combine(database.Root, "photos", "abandoned.psd"), 3000, 2000);
    var decoder = new GatedStillDecoder(WriteStill(database.Root, 3000, 2000));
    var service = new DisplayRenditionService(database.Path, database.CacheRoot, decoder);
    using var prefetch = new CancellationTokenSource();
    using var view = new CancellationTokenSource();

    var prefetchRequest = service.GetAsync(item.RevisionId, DisplayRenditionPriority.Prefetch, prefetch.Token);
    var viewRequest = service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, view.Token);
    Require(decoder.Started.Wait(Patience), "The render must start.");
    prefetch.Cancel();
    await RequireCancelledAsync(prefetchRequest, "The aborted prefetch request must end.");
    Require(!decoder.DecodeToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(300)), "The render must go on while another request waits for it.");

    view.Cancel();
    await RequireCancelledAsync(viewRequest, "The aborted view request must end.");
    Require(decoder.DecodeToken.WaitHandle.WaitOne(Patience), "The decode must be cancelled once no request waits for it.");

    decoder.Release.Set();
    var fresh = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);
    Require(fresh.Status == DisplayRenditionStatus.Ready && fresh.Rendered && decoder.Calls == 2, "A request after the cancelled render must start a new one.");
  }

  /// <summary>
  /// A render that nobody waits for any more can be in a phase it cannot leave. A new request for
  /// the item waits until it stopped instead of decoding the same item into the same file at once.
  /// </summary>
  private static async Task ANewRequestWaitsForACancelledRenderToStopAsync()
  {
    using var database = CreateDatabase();
    var item = SeedLibraryItem(database.Path, "media_stopping", Path.Combine(database.Root, "photos", "stopping.psd"), 3000, 2000);
    var decoder = new GatedStillDecoder(WriteStill(database.Root, 3000, 2000)) { IgnoresCancellation = true };
    var service = new DisplayRenditionService(database.Path, database.CacheRoot, decoder);
    using var first = new CancellationTokenSource();

    var abandoned = service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, first.Token);
    Require(decoder.Started.Wait(Patience), "The render must start.");
    first.Cancel();
    await RequireCancelledAsync(abandoned, "The aborted request must end.");
    var next = service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None);
    Require(!next.Wait(TimeSpan.FromMilliseconds(300)) && decoder.Calls == 1, "A new request must wait while the cancelled render still runs.");

    decoder.Release.Set();
    var result = await next.WaitAsync(Patience);
    Require(result.Status == DisplayRenditionStatus.Ready && decoder.Calls == 2, $"The new request must render once the cancelled render stopped; status {result.Status}, decodes {decoder.Calls}.");
  }

  /// <summary>
  /// A render reads the item's orientation and tiers when it starts. When the tiers are generated
  /// again meanwhile, its rendition is not stored under the new tiers; the item is rendered again.
  /// </summary>
  private static async Task ARenderThatNewTiersSupersededIsMadeAgainAsync()
  {
    using var database = CreateDatabase();
    var item = SeedLibraryItem(database.Path, "media_superseded", Path.Combine(database.Root, "photos", "superseded.psd"), 3000, 2000);
    var decoder = new GatedStillDecoder(WriteStill(database.Root, 3000, 2000));
    var service = new DisplayRenditionService(database.Path, database.CacheRoot, decoder);

    var request = service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None);
    Require(decoder.Started.Wait(Patience), "The render must start.");
    new ThumbnailRepository(database.Path).ReplaceArtifactSet(database, item.RevisionId, CompleteSet(item.RevisionId, database.CacheRoot, 3000, 2000), ThumbnailTiers.DefaultEnabled);
    decoder.Release.Set();
    var result = await request.WaitAsync(Patience);

    Require(result.Status == DisplayRenditionStatus.Ready && decoder.Calls == 2, $"The superseded render must be made again from the new tiers; status {result.Status}, decodes {decoder.Calls}.");
    var state = new ThumbnailRepository(database.Path).FindDisplayArtifact(item.RevisionId);
    Require(state is { TierVersion: not null } && state.FilePath == result.FilePath && File.Exists(result.FilePath), "The stored rendition must belong to the new tiers.");
  }

  private static async Task AFailedRenderIsRememberedUntilTheTiersChangeAsync()
  {
    using var database = CreateDatabase();
    var item = SeedLibraryItem(database.Path, "media_broken", Path.Combine(database.Root, "photos", "broken.jxl"), 3000, 2000);
    var decoder = new GatedStillDecoder(Path.Combine(database.Root, "no-still.png"), fails: true);
    decoder.Release.Set();
    var service = new DisplayRenditionService(database.Path, database.CacheRoot, decoder);

    var first = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);
    var prefetch = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.Prefetch, CancellationToken.None).WaitAsync(Patience);
    Require(first.Status == DisplayRenditionStatus.Failed && prefetch.Status == DisplayRenditionStatus.Failed && decoder.Calls == 1, $"A failed render must be remembered, not decoded again; decodes {decoder.Calls}.");

    new ThumbnailRepository(database.Path).ReplaceArtifactSet(database, item.RevisionId, CompleteSet(item.RevisionId, database.CacheRoot, 3000, 2000), ThumbnailTiers.DefaultEnabled);
    var retried = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);
    Require(retried.Status == DisplayRenditionStatus.Failed && decoder.Calls == 2, "New tiers must let the item be rendered again.");
  }

  /// <summary>
  /// A timeout or exhausted resources can pass, so the next view of the item decodes it again.
  /// </summary>
  private static async Task AFailureThatCanPassIsNotRememberedAsync()
  {
    var failures = new (string Type, string Message)[]
    {
      ("decode_timeout", "'magick' exceeded the 60000 ms decode timeout."),
      ("decode_failure", "magick: cache resources exhausted 'large.psd'."),
      ("decode_failure", "Decode failed: There is not enough space on the disk."),
    };
    foreach (var (type, message) in failures)
    {
      using var database = CreateDatabase();
      var item = SeedLibraryItem(database.Path, "media_transient", Path.Combine(database.Root, "photos", "transient.psd"), 3000, 2000);
      var decoder = new GatedStillDecoder(Path.Combine(database.Root, "no-still.png"), fails: true) { FailureType = type, FailureMessage = message };
      decoder.Release.Set();
      var service = new DisplayRenditionService(database.Path, database.CacheRoot, decoder);

      var first = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);
      var second = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);
      Require(
              first.Status == DisplayRenditionStatus.Failed && second.Status == DisplayRenditionStatus.Failed && decoder.Calls == 2,
              $"A {type} failure ('{message}') must not be remembered; decodes {decoder.Calls}.");
    }
  }

  /// <summary>
  /// A rendition whose row cannot be written is removed from the cache, and an item whose cache
  /// path is refused does not keep its source file open.
  /// </summary>
  private static async Task ARenditionThatCannotBeRecordedLeavesNoFileAsync()
  {
    using var database = CreateDatabase();
    var item = SeedLibraryItem(database.Path, "media_unrecorded", Path.Combine(database.Root, "photos", "unrecorded.psd"), 3000, 2000);
    var escaping = SeedLibraryItem(database.Path, "media..escaping", Path.Combine(database.Root, "photos", "escaping.psd"), 3000, 2000);
    Execute(database.Path, "CREATE TRIGGER refuse_display_rows BEFORE INSERT ON thumbnail_artifacts WHEN NEW.size_tier = 'display' BEGIN SELECT RAISE(ABORT, 'display rows are refused'); END;");
    var decoder = new GatedStillDecoder(WriteStill(database.Root, 3000, 2000));
    decoder.Release.Set();
    var service = new DisplayRenditionService(database.Path, database.CacheRoot, decoder);

    var result = await service.GetAsync(item.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);
    var shard = Path.GetDirectoryName(ThumbnailPaths.AbsoluteFile(database.CacheRoot, item.RevisionId, ThumbnailTiers.Display, ThumbnailTiers.JpegFormat))!;
    Require(result.Status == DisplayRenditionStatus.Failed, $"A rendition without a row must fail; got {result.Status}.");
    Require(!Directory.Exists(shard) || !Directory.EnumerateFiles(shard).Any(), "No rendition or staged file may stay in the cache without a row.");

    var refused = await service.GetAsync(escaping.RevisionId, DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);
    Require(refused.Status == DisplayRenditionStatus.Failed, $"A cache path outside the cache root must fail; got {refused.Status}.");
    File.Delete(escaping.SourcePath);
    Require(!File.Exists(escaping.SourcePath), "A refused render must not keep its source file open.");
  }

  /// <summary>
  /// A corpus TIFF whose resolved orientation is 6 turns upright, and a corpus HEIC that the decoder
  /// already turns upright (its metadata also says 6) is not turned twice. Both keep the tiers' sRGB.
  /// </summary>
  private static async Task CorpusStillsAreRenderedUprightAsync(string repoRoot)
  {
    using var database = CreateDatabase();
    var photos = Path.Combine(database.Root, "photos");
    Directory.CreateDirectory(photos);
    var tiff = Path.Combine(photos, "rotated.tif");
    File.Copy(Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "imagemagick", "PerlMagick", "t", "tiff", "input_truecolor.tif"), tiff);
    SeedLibraryItem(database.Path, "media_tiff", tiff, 70, 46, orientation: 6);
    var service = new DisplayRenditionService(database.Path, database.CacheRoot, new ProductionMediaDecodeAdapter());

    var tiffResult = await service.GetAsync("media_tiff", DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(1));
    Require(tiffResult.Status == DisplayRenditionStatus.Ready, $"The corpus TIFF must render: {tiffResult.Message}");
    using (var rendition = Image.NewFromFile(tiffResult.FilePath!, access: Enums.Access.Random))
    using (var original = Image.NewFromFile(tiff, access: Enums.Access.Random))
    using (var expected = original.Rot90())
    {
      Require((rendition.Width, rendition.Height) == (46, 70), $"Orientation 6 must turn the 70x46 TIFF to 46x70 without upscaling; got {rendition.Width}x{rendition.Height}.");
      Require(rendition.Bands == 3 && rendition.Interpretation == Enums.Interpretation.Srgb, "The rendition must be three-band sRGB.");
      using var renditionPixels = rendition.Cast(Enums.BandFormat.Float);
      using var expectedPixels = expected.Cast(Enums.BandFormat.Float);
      using var delta = renditionPixels - expectedPixels;
      using var absolute = delta.Abs();
      var difference = absolute.Avg();
      Require(difference < 12, $"The rendition must match the source turned 90 degrees clockwise; mean difference {difference:0.0}.");
    }

    if (LocalTestMedia.HeicGrid("Display rendition of an iPhone tile grid") is not { } grid)
    {
      return;
    }

    var heic = Path.Combine(photos, "portrait.heic");
    File.Copy(grid, heic);
    SeedLibraryItem(database.Path, "media_heic", heic, 4032, 3024, orientation: 6);
    var heicResult = await service.GetAsync("media_heic", DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(2));
    Require(heicResult.Status == DisplayRenditionStatus.Ready, $"The iPhone HEIC must render: {heicResult.Message}");
    using (var rendition = Image.NewFromFile(heicResult.FilePath!, access: Enums.Access.Sequential))
    {
      Require((rendition.Width, rendition.Height) == (1536, 2048), $"The upright 3024x4032 HEIC must render portrait at 1536x2048, not turned again; got {rendition.Width}x{rendition.Height}.");
    }

    var heicRow = new ThumbnailRepository(database.Path).ListByRevisionId("media_heic").Single(artifact => artifact.SizeTier == ThumbnailTiers.Display);
    Require(heicRow.DecodePath == ThumbnailDecodePaths.FfmpegHeif, $"The HEIC must decode through ffmpeg; got {heicRow.DecodePath}.");
  }

  /// <summary>
  /// Import lanes hold every slot of the shared tool gate. An import decode that needs a tool waits,
  /// while a view render of a long-tail format, which runs the same tool, finishes.
  /// </summary>
  private static async Task ViewRenderIsNotStarvedByAFullImportToolGateAsync()
  {
    using var database = CreateDatabase();
    var source = Path.Combine(database.Root, "photos", "layered.psd");
    SeedLibraryItem(database.Path, "media_layered", source, 3000, 2000);
    var governor = new PipelineResourceGovernor(new PipelineResourceGovernorOptions(ExternalToolConcurrencyLimit: 1));
    using var importLaneSlot = governor.AcquireExternalToolSlot(CancellationToken.None);
    var tools = new MediaDecodeToolOptions(MagickPath: HelperPath(), WorkspaceRoot: database.Root);
    using var stopImport = new CancellationTokenSource();
    var importDecoder = new ProductionMediaDecodeAdapter(tools, null, null, new ProxyRenderer(900, 600), acquireToolSlot: governor.AcquireExternalToolSlot);
    var importDecode = Task.Run(() =>
    {
      using var decoded = importDecoder.Decode(new MediaDecodeRequest(source, "psd"), stopImport.Token);
    });

    var service = new DisplayRenditionService(database.Path, database.CacheRoot, new ProductionMediaDecodeAdapter(tools, null, null, new ProxyRenderer(900, 600)));
    var view = await service.GetAsync("media_layered", DisplayRenditionPriority.View, CancellationToken.None).WaitAsync(Patience);

    Require(view.Status == DisplayRenditionStatus.Ready, $"A view render must finish while the import tool gate is full: {view.Message}");
    Require(!importDecode.IsCompleted, "The import decode must still wait for the full tool gate.");
    stopImport.Cancel();
    await RequireCancelledAsync(importDecode, "The waiting import decode must stop on cancellation.");
  }

  private static void InteractiveGateServesViewsBeforePrefetches()
  {
    var gate = new InteractiveRenderGate(2);
    var prefetch = gate.Acquire(() => false, CancellationToken.None);
    var secondPrefetch = Task.Run(() => gate.Acquire(() => false, CancellationToken.None));
    TestWait.Until(() => gate.Waiting == 1, "The second prefetch must queue on the gate.");
    Require(!secondPrefetch.Wait(200), "A prefetch must leave the last slot to views.");
    var view = Task.Run(() => gate.Acquire(() => true, CancellationToken.None));
    Require(view.Wait(Patience), "A view must take the slot a prefetch leaves free.");

    var waitingView = Task.Run(() => gate.Acquire(() => true, CancellationToken.None));
    TestWait.Until(() => gate.Waiting == 2, "The waiting view must queue alongside the waiting prefetch.");
    Require(!waitingView.Wait(200), "A view waits while every slot is busy.");
    prefetch.Dispose();
    Require(waitingView.Wait(Patience), "A released slot must go to the waiting view.");
    Require(!secondPrefetch.Wait(200), "A waiting prefetch must not overtake a waiting view.");

    view.Result.Dispose();
    waitingView.Result.Dispose();
    Require(secondPrefetch.Wait(Patience), "A prefetch must run once both slots are free.");
    var promoted = 0;
    var joined = Task.Run(() => gate.Acquire(() => Volatile.Read(ref promoted) == 1, CancellationToken.None));
    TestWait.Until(() => gate.Waiting == 1, "The joined prefetch must queue while the first prefetch runs.");
    Require(!joined.Wait(200), "A second prefetch must wait while the first one runs.");
    Volatile.Write(ref promoted, 1);
    gate.Wake();
    Require(joined.Wait(Patience), "A waiting prefetch that a view joined must be served as a view.");
    secondPrefetch.Result.Dispose();
    joined.Result.Dispose();
  }

  /// <summary>
  /// With the default three slots the shown item and two neighbours render at once, and the
  /// prefetches leave one slot to views.
  /// </summary>
  private static void ThreeSlotsRenderAViewAndTwoPrefetchesTogether()
  {
    var gate = new InteractiveRenderGate();
    var view = gate.Acquire(() => true, CancellationToken.None);
    var first = Task.Run(() => gate.Acquire(() => false, CancellationToken.None));
    var second = Task.Run(() => gate.Acquire(() => false, CancellationToken.None));
    Require(first.Wait(Patience) && second.Wait(Patience), "Two prefetches must render next to a view.");
    var third = Task.Run(() => gate.Acquire(() => false, CancellationToken.None));
    TestWait.Until(() => gate.Waiting == 1, "The third prefetch must queue on the gate.");
    Require(!third.Wait(200), "Prefetches must leave one slot to views.");

    var nextView = Task.Run(() => gate.Acquire(() => true, CancellationToken.None));
    TestWait.Until(() => gate.Waiting == 2, "The waiting view must queue alongside the third prefetch.");
    Require(!nextView.Wait(200), "A view waits while every slot is busy.");
    first.Result.Dispose();
    Require(nextView.Wait(Patience) && !third.Wait(200), "A freed slot must go to the waiting view, not to the waiting prefetch.");

    view.Dispose();
    Require(third.Wait(Patience), "A prefetch must run once a slot other than the views' is free.");
    nextView.Result.Dispose();
    second.Result.Dispose();
    third.Result.Dispose();
  }

  /// <summary>
  /// The shown item is often a running prefetch that a view joined. From then on it counts as a
  /// view, so the next neighbour's prefetch takes the free slot.
  /// </summary>
  private static void APromotedPrefetchLeavesTheNextPrefetchItsSlot()
  {
    var gate = new InteractiveRenderGate();
    var promoted = 0;
    var shown = gate.Acquire(() => Volatile.Read(ref promoted) == 1, CancellationToken.None);
    var neighbour = gate.Acquire(() => false, CancellationToken.None);
    var next = Task.Run(() => gate.Acquire(() => false, CancellationToken.None));
    TestWait.Until(() => gate.Waiting == 1, "The next prefetch must queue while two prefetches run.");
    Require(!next.Wait(200), "Two running prefetches must leave the last slot to views.");

    Volatile.Write(ref promoted, 1);
    gate.Wake();
    Require(next.Wait(Patience), "A prefetch that a view joined must count as a view, so the next prefetch takes the free slot.");
    var view = Task.Run(() => gate.Acquire(() => true, CancellationToken.None));
    TestWait.Until(() => gate.Waiting == 1, "The waiting view must queue while all three slots are busy.");
    Require(!view.Wait(200), "Every slot is busy now.");
    neighbour.Dispose();
    Require(view.Wait(Patience), "A released prefetch slot must go to the waiting view.");
    shown.Dispose();
    next.Result.Dispose();
    view.Result.Dispose();
  }

  /// <summary>
  /// The tools of a neighbour's prefetch run below normal priority, so that they do not slow the
  /// shown item's render. When the user steps onto the item, a view joins the prefetch and its
  /// running tool is raised to normal priority.
  /// </summary>
  private static async Task APrefetchRunsItsToolsBelowNormalPriorityUntilAViewJoinsAsync()
  {
    if (!OperatingSystem.IsWindows())
    {
      return;
    }

    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_clip", Path.Combine(database.Root, "photos", "clip.avi"), 640, 360);
    var helper = HelperPath();
    var service = new DisplayRenditionService(
            database.Path,
            database.CacheRoot,
            new ProductionMediaDecodeAdapter(new MediaDecodeToolOptions(MagickPath: helper, ExiftoolPath: helper, FfmpegPath: helper, WorkspaceRoot: database.Root, ProcessTimeoutMs: 60_000)));
    var known = System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(helper)).Select(process => process.Id).ToHashSet();
    using var leave = new CancellationTokenSource();

    // The helper stands in for every tool; as ffmpeg it waits until it is killed.
    var prefetch = service.GetAsync("media_clip", DisplayRenditionPriority.Prefetch, leave.Token);
    using var tool = await WaitForNewProcessAsync(Path.GetFileNameWithoutExtension(helper), known);
    Require(await WaitForPriorityAsync(tool, System.Diagnostics.ProcessPriorityClass.BelowNormal), $"A prefetch must run its tool below normal priority; got {tool.PriorityClass}.");

    var view = service.GetAsync("media_clip", DisplayRenditionPriority.View, leave.Token);
    Require(await WaitForPriorityAsync(tool, System.Diagnostics.ProcessPriorityClass.Normal), $"A view that joins the prefetch must raise its running tool to normal priority; got {tool.PriorityClass}.");

    leave.Cancel();
    await RequireCancelledAsync(prefetch, "The prefetch must stop when its request leaves.");
    await RequireCancelledAsync(view, "The view must stop when its request leaves.");
    Require(tool.WaitForExit(10_000), "The tool must be stopped once every request left.");

    // The stopped render releases the source file once it has unwound.
    var deadline = DateTime.UtcNow + Patience;
    while (true)
    {
      try
      {
        using var exclusive = new FileStream(Path.Combine(database.Root, "photos", "clip.avi"), FileMode.Open, FileAccess.Read, FileShare.None);
        break;
      }
      catch (IOException) when (DateTime.UtcNow < deadline)
      {
        await Task.Delay(20);
      }
    }
  }

  private static async Task<System.Diagnostics.Process> WaitForNewProcessAsync(string name, HashSet<int> known)
  {
    var deadline = DateTime.UtcNow + Patience;
    while (DateTime.UtcNow < deadline)
    {
      // The tool-version probes exit at once; the decode tool keeps running.
      foreach (var started in System.Diagnostics.Process.GetProcessesByName(name).Where(process => !known.Contains(process.Id)))
      {
        await Task.Delay(300);
        if (!started.HasExited)
        {
          return started;
        }

        known.Add(started.Id);
      }

      await Task.Delay(20);
    }

    throw new InvalidOperationException($"No '{name}' tool process started.");
  }

  private static async Task<bool> WaitForPriorityAsync(System.Diagnostics.Process process, System.Diagnostics.ProcessPriorityClass priority)
  {
    var deadline = DateTime.UtcNow + Patience;
    while (DateTime.UtcNow < deadline)
    {
      process.Refresh();
      if (process.PriorityClass == priority)
      {
        return true;
      }

      await Task.Delay(20);
    }

    return false;
  }

  private static async Task RequireCancelledAsync(Task task, string message)
  {
    try
    {
      await task.WaitAsync(Patience);
    }
    catch (OperationCanceledException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private static string WriteStill(string root, int width, int height)
  {
    var path = Path.Combine(root, $"still-{width}x{height}.png");
    using var image = (Image.Black(width, height, bands: 3) + new[] { 40d, 90d, 160d }).Cast(Enums.BandFormat.Uchar);
    image.Pngsave(path);
    return path;
  }

  private static string HelperPath()
  {
    var helperPath = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Minnex.Photos.Sidecar.Tests.exe" : "Minnex.Photos.Sidecar.Tests");
    Require(File.Exists(helperPath), $"Visual tool helper must exist at '{helperPath}'.");
    return helperPath;
  }

  /// <summary>Decodes to a prepared still once released, and records the decode's cancellation token.</summary>
  private sealed class GatedStillDecoder(string stillPath, bool fails = false) : IMediaDecodeAdapter
  {
    private int calls;

    public ManualResetEventSlim Started { get; } = new();

    public ManualResetEventSlim Release { get; } = new();

    public CancellationToken DecodeToken { get; private set; }

    /// <summary>When set, the decode waits for <see cref="Release"/> even when it is cancelled.</summary>
    public bool IgnoresCancellation { get; init; }

    public string FailureType { get; init; } = "decode_failure";

    public string FailureMessage { get; init; } = "The test still cannot be decoded.";

    public int Calls => Volatile.Read(ref calls);

    public MediaDecodeResult Decode(MediaDecodeRequest request, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref calls);
      DecodeToken = cancellationToken;
      Started.Set();
      Release.Wait(IgnoresCancellation ? CancellationToken.None : cancellationToken);
      if (fails)
      {
        return MediaDecodeResult.Failed(FailureMessage, FailureType);
      }

      return MediaDecodeResult.Succeeded(
              FingerprintDecodePath.LibvipsStill,
              PerceptualInputArtifactClass.SourceDecode,
              stillPath,
              readDimensions: () =>
              {
                using var header = Image.NewFromFile(stillPath, access: Enums.Access.Sequential);
                return (header.Width, header.Height);
              });
    }
  }

  /// <summary>Stands in for ImageMagick: writes a real PNG proxy at the output argument.</summary>
  private sealed class ProxyRenderer : IPerceptualToolProcessRunner
  {
    private readonly int width;
    private readonly int height;

    public ProxyRenderer(int width, int height)
    {
      this.width = width;
      this.height = height;
    }

    public (bool Success, string? Error) Run(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
      using var proxy = (Image.Black(width, height, bands: 3) + 128).Cast(Enums.BandFormat.Uchar);
      proxy.Pngsave(arguments[^1]);
      return (true, null);
    }

    public bool CaptureBinary(string executable, IReadOnlyList<string> arguments, string outputPath, long maximumBytes, CancellationToken cancellationToken, string? standardInput = null) => false;
  }
}
