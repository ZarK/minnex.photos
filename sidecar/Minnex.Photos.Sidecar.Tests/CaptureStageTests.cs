using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using NetVips;

/// <summary>
/// The capture and colour stages on a library database: classify_capture against the classifier run
/// on the same fixture evidence, the file copy capture times resolve stores, the framing sweep and
/// its zoom steps, analyze_color through stored small tiers against the independent reference
/// results, the facet sources, the detail parts, and the colour match against a scan of every
/// stored profile.
/// </summary>
internal static class CaptureStageTests
{
  private const string JobId = "job_capture";
  private static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();
  private static readonly DateTimeOffset FirstRun = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset SecondRun = new(2026, 9, 29, 11, 0, 0, TimeSpan.Zero);

  public static void Run(string repoRoot)
  {
    RegistersTheStagesInProduction();
    ClassifiesRevisionsFromStoredEvidence(repoRoot);
    ResolveStoresTheFileCopyCaptureTime();
    MeasuresFramingsAndGivesZoomSteps();
    AnalysesTheShownSmallTierLikeTheReference(repoRoot);
    FeedsTheCaptureDimensions();
    TheLensGroupReadsTheMergedLens();
    FeedsTheColorDimensions();
    WritesTheCaptureAndColorDetailParts();
    TheCaptureRowsReadTheMergedValues();
    MatchesColorsLikeAScanOfEveryProfile();
  }

  private static void RegistersTheStagesInProduction()
  {
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var ids = registry.ListStages().Select(stage => stage.StageId.Value).ToArray();
    Require(new[] { "classify_capture", "measure_camera_framing", "analyze_color" }.All(ids.Contains), $"The production registry holds the capture and colour stages; got {string.Join(", ", ids)}.");
    var dag = new PipelineDagResolver(registry).Resolve(new PipelineDagResolutionRequest(registry.ListStages().Select(stage => stage.StageId).ToArray(), Array.Empty<FieldName>()));
    int Tier(string id) => dag.Nodes.Single(node => node.StageId.Value == id).Tier;
    Require(Tier("classify_capture") > Tier("metadata_extraction") && Tier("measure_camera_framing") > Tier("classify_capture") && Tier("analyze_color") > Tier("generate_thumbnails"), "Classification follows extraction, the framing sweep follows classification, and colour follows thumbnails.");
    Require(registry.GetStage(CaptureStageContracts.MeasureCameraFramingStageId).ExecutionClass == PipelineExecutionClass.ConvergenceSweep
            && registry.GetStage(CaptureStageContracts.ClassifyCaptureStageId).ExecutionClass == PipelineExecutionClass.StreamingItemWorker
            && registry.GetStage(CaptureStageContracts.AnalyzeColorStageId).ExecutionClass == PipelineExecutionClass.StreamingItemWorker, "Classification and colour stream per item; the framing is a convergence sweep.");
  }

  // ------------------------------------------------------------------ classify_capture

  private static void ClassifiesRevisionsFromStoredEvidence(string repoRoot)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var fixtures = new[]
    {
      ("dng", LoadFixture(repoRoot, "raw_pixls_dng_iphone_12_pro")),
      ("nef", LoadFixture(repoRoot, "raw_pixls_nef_d2h")),
      ("mov", LoadFixture(repoRoot, "sintel_webm_extract.mov")),
      ("lightroom", LoadFixture(repoRoot, "000000001296.jpg")),
    };
    var files = new Dictionary<string, DiscoveredFileRow>(StringComparer.Ordinal);
    var expected = new Dictionary<string, (CaptureProfile Profile, FrameSignals Signals)>(StringComparer.Ordinal);
    foreach (var (key, fixture) in fixtures)
    {
      var file = LibraryTestRecords.AddFile(database.Path, JobId, root, fixture.FileName, key);
      files[key] = file;
      var document = StoreEvidence(database.Path, file, fixture);
      expected[key] = ClassifyDirectly(document, file);
    }

    var bare = LibraryTestRecords.AddFile(database.Path, JobId, root, "no-evidence.jpg", "bare");
    var sink = new RecordingSink();
    var results = RunClassify(database.Path, sink, FirstRun, files.Values.Append(bare).ToArray());
    Require(!results[bare.DiscoveredFileId].Success && results[bare.DiscoveredFileId].BlockedReason == "Missing raw metadata", "A file without evidence is blocked with the extraction stage's missing-metadata reason.");

    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var stored = CaptureProfileStore.Read(connection, files.Values.Select(file => file.RevisionId));
      foreach (var (key, file) in files)
      {
        Require(results[file.DiscoveredFileId] is { Success: true } result && result.OutputFields![CaptureStageContracts.CaptureProfileField.Value] == file.RevisionId, $"{key} is classified.");
        var profile = stored[file.RevisionId];
        Require(CaptureProfiles.Serialize(profile.Profile) == CaptureProfiles.Serialize(expected[key].Profile), $"{key}: the stored profile is the classifier's profile of the same evidence; got {CaptureProfiles.Serialize(profile.Profile)}, expected {CaptureProfiles.Serialize(expected[key].Profile)}.");
        Require(FrameSignalReader.Serialize(profile.FrameSignals) == FrameSignalReader.Serialize(expected[key].Signals), $"{key}: the stored frame signals are the reader's.");
        Require(profile.MappingVersion == CaptureProfiles.MappingVersion && profile.EvidenceVersion == 1 && profile.ZoomStep is null, $"{key}: the profile records its versions and has no zoom step before a framing exists.");
      }

      Require(stored[files["dng"].RevisionId].Profile.Modes.SequenceEqual(new[] { CaptureModes.ProRaw }), "The iPhone DNG is ProRAW.");
      var columns = ReadRow(connection, "SELECT format, width, height, modes, origin_kind, origin_app, frame_rate, codec FROM capture_profiles WHERE revision_id = $id;", files["mov"].RevisionId);
      Require((string)columns[0]! == "mov" && columns[6] is long fps && fps == expected["mov"].Profile.Video!.FramesPerSecond && (string)columns[7]! == expected["mov"].Profile.Video!.Codec, "The columns hold the profile's format and video values.");
      var dngModes = (long)ReadRow(connection, "SELECT modes FROM capture_profiles WHERE revision_id = $id;", files["dng"].RevisionId)[0]!;
      Require(CaptureProfileStore.ModesOf(dngModes).SequenceEqual(expected["dng"].Profile.Modes), "The modes column is the bit set of the profile's modes.");
      var lightroom = ReadRow(connection, "SELECT origin_kind, origin_app FROM capture_profiles WHERE revision_id = $id;", files["lightroom"].RevisionId);
      Require((string)lightroom[0]! == "camera" && lightroom[1] is null, "The origin columns name no editor.");
    }

    Require(sink.Changes.Count == 1 && sink.Changes[0].Cause == LibraryChangeCause.Import
            && sink.Changes[0].MinnexItemIds.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(files.Values.Select(file => file.MinnexItemId).OrderBy(id => id, StringComparer.Ordinal))
            && sink.Changes[0].Dimensions!.SequenceEqual(ClassifyCaptureStageExecutor.Dimensions), "One change after the commit names the classified minnex items and the capture dimensions.");

    // The same evidence and mapping version: nothing is written again.
    RunClassify(database.Path, sink, SecondRun, files.Values.ToArray());
    Require(sink.Changes.Count == 1 && ThumbnailTestSupport.Scalar<long>(database.Path, "SELECT COUNT(*) FROM capture_profiles WHERE classified_at <> '2026-09-29T10:00:00.000Z';") == 0, "A profile of the same evidence and mapping version is kept as it is.");

    // New evidence, or a profile of another mapping version, is classified again without a new extraction.
    var nef = fixtures.Single(entry => entry.Item1 == "nef").Item2;
    StoreEvidence(database.Path, files["nef"], nef);
    ThumbnailTestSupport.Execute(database.Path, "UPDATE capture_profiles SET mapping_version = 99 WHERE revision_id = $id;", ("$id", files["mov"].RevisionId));
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(CaptureProfileStore.StaleRevisions(connection, 10).SequenceEqual(new[] { files["mov"].RevisionId }), "A profile of another mapping version is stale.");
    }

    RunClassify(database.Path, sink, SecondRun, files.Values.ToArray());
    var rewritten = ThumbnailTestSupport.Scalar<long>(database.Path, "SELECT COUNT(*) FROM capture_profiles WHERE classified_at = '2026-09-29T11:00:00.000Z';");
    Require(rewritten == 2 && ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT evidence_version FROM capture_profiles WHERE revision_id = '{files["nef"].RevisionId}';") == 2, $"New evidence and a new mapping version are classified again; {rewritten} rewritten.");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(CaptureProfileStore.StaleRevisions(connection, 10).Count == 0, "No stale profile is left.");
    }
  }

  private static void ResolveStoresTheFileCopyCaptureTime()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var camera = LibraryTestRecords.AddFile(database.Path, JobId, root, "2019/07/IMG_0001.JPG", "camera");
    EvidenceTestSupport.StoreEvidence(database.Path, camera, new Dictionary<string, object> { ["Composite:SubSecDateTimeOriginal"] = "2019:06:15 14:32:00.25+02:00" });
    var folder = LibraryTestRecords.AddFile(database.Path, JobId, root, "2007/08/harbour.jpg", "folder");
    EvidenceTestSupport.StoreEvidence(database.Path, folder, new Dictionary<string, object>());
    var standIn = LibraryTestRecords.AddFile(database.Path, JobId, root, "export/IMG_0002.JPG", "standin");
    EvidenceTestSupport.StoreEvidence(database.Path, standIn, new Dictionary<string, object> { ["ExifIFD:DateTimeOriginal"] = "2014:07:12 16:00:00" });
    ThumbnailTestSupport.Execute(database.Path, $"INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_resolve', '{JobId}', 'resolve_metadata', 'Resolve Metadata', '2026-09-29T09:00:00.000Z');");
    var items = new[] { camera, folder, standIn }.Select((file, index) => new PipelineWorkItem(file.DiscoveredFileId, index, null, file.DiscoveredFileId, file.MinnexItemId)).ToList();
    PipelineEngineTestSupport.RunLaneBatch(new ResolveMetadataStageExecutor(database.Path, () => FirstRun), database.Path, JobId, "subtask_resolve", PipelineReferenceStages.ResolveMetadataStageId, items, NoJobParams);

    using var connection = PipelineSqlite.OpenRead(database.Path);
    var times = CaptureProfileStore.ReadCaptureTimes(connection, new[] { camera.RevisionId, folder.RevisionId, standIn.RevisionId });
    Require(times[camera.RevisionId] is { Local: "2019-06-15T14:32:00.25", OffsetMinutes: 120, IsUtc: false, Precision: "datetime", Source: "camera", SourceKey: "Composite:SubSecDateTimeOriginal", Subsecond: "25", StandIn: false, FolderMonth: "2019-07" }, $"A camera time keeps its fraction, offset and the disagreeing month folder; got {times[camera.RevisionId]}.");
    Require(times[folder.RevisionId] is { Local: "2007-08-15T12:00:00", Precision: "month", Source: "folder" }, $"A month folder dates at its representative moment; got {times[folder.RevisionId]}.");
    Require(times[standIn.RevisionId] is { Local: "2014-07-12", Precision: "date", StandIn: true, Source: "camera" }, $"A stand-in time keeps only its day; got {times[standIn.RevisionId]}.");
    var stored = ThumbnailTestSupport.Scalar<string>(database.Path, $"SELECT captured_at FROM minnex_items WHERE id = '{camera.MinnexItemId}';");
    var month = ThumbnailTestSupport.Scalar<string>(database.Path, $"SELECT captured_at FROM file_copy_resolutions WHERE revision_id = '{folder.RevisionId}';");
    Require(stored == "2019-06-15T14:32:00.25+02:00" && month == "2007-08-15T12:00:00", $"The stored capture date keeps the fraction and a month's representative moment; got {stored} and {month}.");
    foreach (var precision in new[] { "season", "range", "about" })
    {
      ThumbnailTestSupport.Execute(database.Path, "UPDATE minnex_items SET captured_at_precision = $precision WHERE id = $id;", ("$precision", precision), ("$id", folder.MinnexItemId));
    }

    Require(ThumbnailTestSupport.Scalar<string>(database.Path, $"SELECT captured_at_precision FROM minnex_items WHERE id = '{folder.MinnexItemId}';") == "about", "A minnex item can hold the season, range and about precisions of a rough date.");
  }

  // ------------------------------------------------------------------ framing sweep

  private static void MeasuresFramingsAndGivesZoomSteps()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var files = new List<(DiscoveredFileRow File, CaptureProfile Profile)>();
    void Add(string key, string model, string side, string? lensClass, int focal)
    {
      var file = LibraryTestRecords.AddFile(database.Path, JobId, root, key + ".heic", key);
      var profile = PhoneProfile(model, side, lensClass, focal);
      WriteProfile(database.Path, file.RevisionId, profile);
      files.Add((file, profile));
    }

    for (var index = 0; index < 6; index++)
    {
      Add($"p14_main_{index}", "iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Main, 24);
    }

    Add("p14_main_26a", "iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Main, 26);
    Add("p14_main_26b", "iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Main, 26);
    Add("p14_ultra", "iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.UltraWide, 13);
    Add("p14_48", "iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Main, 48);
    Add("p14_77", "iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Telephoto, 77);
    Add("p14_120", "iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Telephoto, 120);
    Add("p14_front", "iPhone 14 Pro", CaptureProfiles.Front, "front", 23);
    Add("p11_a", "iPhone 11", CaptureProfiles.Back, CaptureProfiles.Main, 26);
    Add("p11_b", "iPhone 11", CaptureProfiles.Back, CaptureProfiles.Main, 26);
    Add("p15_tele", "iPhone 15 Pro Max", CaptureProfiles.Back, CaptureProfiles.Telephoto, 120);
    var sink = new RecordingSink();
    var results = RunSweep(database.Path, sink, files.Select(entry => entry.File).ToArray());

    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var framings = CaptureProfileStore.ReadFramings(connection);
      Require(framings["iPhone 14 Pro"] is { Framing: 24, SampleCount: 9, Source: "measured" }, $"The 1x framing is the smallest main-lens value with at least half the top count; got {framings.GetValueOrDefault("iPhone 14 Pro")}.");
      Require(framings["iPhone 11"] is { Framing: 26, SampleCount: 2, Source: "known" }, "Below 5 main-lens photos a model takes its known framing.");
      Require(!framings.ContainsKey("iPhone 15 Pro Max"), "A model with only telephoto photos has no framing.");
      var zooms = CaptureProfileStore.Read(connection, files.Select(entry => entry.File.RevisionId));
      double? Zoom(string key) => zooms[files.Single(entry => entry.File.DiscoveredFileId == $"discovered_file_{key}").File.RevisionId].ZoomStep;
      Require(Zoom("p14_ultra") == 0.5 && Zoom("p14_main_0") == 1 && Zoom("p14_48") == 2 && Zoom("p14_77") == 3 && Zoom("p14_120") == 5, "With a 1x framing of 24 mm, 13, 24, 48, 77 and 120 mm are 0.5x, 1x, 2x, 3x and 5x.");
      Require(Zoom("p14_front") is null && Zoom("p15_tele") is null, "A front camera and a model without a framing have no zoom step.");
    }

    Require(results["discovered_file_p14_77"].OutputFields![CaptureStageContracts.ZoomStepField.Value] == "3" && results["discovered_file_p15_tele"].OutputFields![CaptureStageContracts.ZoomStepField.Value] == "none", "Each item's output names its zoom step.");
    Require(sink.Changes.Count == 1 && sink.Changes[0].Cause == LibraryChangeCause.Sweep && sink.Changes[0].MinnexItemIds.Count == 14, $"One change names the minnex items whose zoom step changed; got {sink.Changes.Sum(change => change.MinnexItemIds.Count)}.");

    // Nothing new: no zoom step changes and nothing is published.
    RunSweep(database.Path, sink, files.Select(entry => entry.File).ToArray());
    Require(sink.Changes.Count == 1, "A sweep that changes no zoom step publishes nothing.");

    // A model's new photos move its framing, and its photos take new zoom steps.
    for (var index = 0; index < 5; index++)
    {
      Add($"px_main_{index}", "Pixel 7", CaptureProfiles.Back, CaptureProfiles.Main, 24);
    }

    Add("px_tele", "Pixel 7", CaptureProfiles.Back, CaptureProfiles.Telephoto, 60);
    RunSweep(database.Path, sink, files.Where(entry => entry.Profile.Model == "Pixel 7").Select(entry => entry.File).ToArray());
    Require(ReadZoom(database.Path, "px_tele") == 3, "60 mm over a 24 mm framing is 3x.");
    for (var index = 0; index < 11; index++)
    {
      Add($"px_wide_{index}", "Pixel 7", CaptureProfiles.Back, CaptureProfiles.Main, 35);
    }

    RunSweep(database.Path, sink, files.Where(entry => entry.File.DiscoveredFileId.Contains("px_wide", StringComparison.Ordinal)).Select(entry => entry.File).ToArray());
    Require(ReadZoom(database.Path, "px_tele") == 2 && ReadZoom(database.Path, "px_main_0") is 0.5 or 1, $"A framing that moves to 35 mm gives the model's other photos new zoom steps; got {ReadZoom(database.Path, "px_tele")}.");
    Require(sink.Changes[^1].MinnexItemIds.Contains("minnex_item_px_tele"), "The photos whose zoom step moved are published, also when they were not in the sweep's batch.");

    // A profile classified after the framing exists takes its zoom step when it is written.
    var late = LibraryTestRecords.AddFile(database.Path, JobId, root, "late.heic", "late");
    WriteProfile(database.Path, late.RevisionId, PhoneProfile("iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Telephoto, 77));
    Require(ReadZoom(database.Path, "late") == 3, "A new profile takes the zoom step of its model's framing at once.");
  }

  // ------------------------------------------------------------------ analyze_color

  private static void AnalysesTheShownSmallTierLikeTheReference(string repoRoot)
  {
    if (!Directory.Exists(Path.Combine(repoRoot, "testdata", "corpora", "realworld")))
    {
      TestGroups.Skip("CaptureStageTests: colour reference corpus", "the test media testdata/corpora/realworld (see scripts/testdata/setup-testdata.py)");
      return;
    }
    using var database = ThumbnailTestSupport.CreateDatabase();
    var tiers = Path.Combine(database.Root, "tiers");
    Directory.CreateDirectory(tiers);
    using var references = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "expected", "color", "reference-results.json")));
    var items = new List<(string MinnexItemId, JsonElement Expected)>();
    var index = 0;
    foreach (var item in references.RootElement.GetProperty("items").EnumerateArray())
    {
      if (item.GetProperty("source").GetString() is not { } source)
      {
        continue;
      }

      // The tier holds exactly the 64 px bytes the reference was computed on, losslessly.
      var minnexItemId = item.GetProperty("id").GetString()!;
      byte[] rgb;
      using (var image = Image.NewFromFile(Path.Combine(repoRoot, "testdata", "corpora", source.Replace('/', Path.DirectorySeparatorChar))))
      {
        rgb = ColorThumbnailPixels.From(image).Rgb;
      }

      Require(Convert.ToHexString(SHA256.HashData(rgb)).ToLowerInvariant() == item.GetProperty("input_sha256").GetString(), $"The 64 px input of {minnexItemId} is the reference's.");
      var tierPath = Path.Combine(tiers, $"{index}.png");
      using (var tierImage = Image.NewFromMemory(rgb, item.GetProperty("width").GetInt32(), item.GetProperty("height").GetInt32(), 3, Enums.BandFormat.Uchar))
      {
        tierImage.Pngsave(tierPath);
      }

      var file = LibraryTestRecords.AddFile(database.Path, JobId, Path.Combine(database.Root, "sources"), $"{index}.jpg", $"coco_{index}", minnexItemId: minnexItemId);
      InsertSmallTier(database.Path, file.RevisionId, tierPath);
      items.Add((minnexItemId, item.GetProperty("expected").Clone()));
      index++;
    }

    Require(items.Count >= 20, "The public reference images are analysed through the stage.");
    var untiered = LibraryTestRecords.AddFile(database.Path, JobId, Path.Combine(database.Root, "sources"), "untiered.jpg", "untiered");
    var sink = new RecordingSink();
    var results = RunColor(database.Path, sink, FirstRun, items.Select(item => item.MinnexItemId).Append(untiered.MinnexItemId).ToArray());
    Require(!results[untiered.MinnexItemId].Success && results[untiered.MinnexItemId].BlockedReason == AnalyzeColorStageExecutor.MissingThumbnailReason, "An item without a small tier is blocked with 'Missing thumbnail'.");

    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      foreach (var (minnexItemId, expected) in items)
      {
        var stored = ColorProfileStore.ReadCurrent(connection, minnexItemId) ?? throw new InvalidOperationException($"{minnexItemId} has no current colour profile.");
        var profile = stored.Profile;
        var palette = profile.Palette.Select(swatch => new object[] { swatch.Hex, swatch.Share, swatch.Flags, swatch.L, swatch.A, swatch.B });
        void Same(string field, object? actual) => Require(
            JsonSerializer.Serialize(actual) == expected.GetProperty(field).GetRawText().Replace(" ", string.Empty).Replace("\n", string.Empty).Replace("\r", string.Empty),
            $"{minnexItemId}: the stage's {field} is {JsonSerializer.Serialize(actual)}, the reference says {expected.GetProperty(field).GetRawText()}.");
        Same("palette", palette);
        Same("dominant", profile.Dominant);
        Same("category", profile.Category);
        Same("shade", profile.Shade);
        Same("kelvin", profile.Kelvin);
        Same("brightness", profile.Brightness);
        Same("contrast", profile.Contrast);
        Same("dynamic_range", profile.DynamicRange);
        Same("colorfulness", profile.Colorfulness);
        Same("variety", profile.Variety);
        Same("black_and_white", profile.BlackAndWhite);
        Same("key", profile.Key);
        Require(profile.SourceArtifactId == $"thumb_{stored.SourceRevisionId}_small" && profile.SourceSha256 == ThumbnailTestSupport.Scalar<string>(database.Path, $"SELECT content_sha256 FROM thumbnail_artifacts WHERE revision_id = '{stored.SourceRevisionId}';"), "The profile names the tier and content version it describes.");
        var swatches = ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT COUNT(*) FROM color_swatches AS s JOIN minnex_items AS m ON m.id = s.minnex_item_id AND m.ordinal = s.ordinal WHERE s.minnex_item_id = '{minnexItemId}';");
        Require(swatches == profile.Palette.Count(swatch => swatch.Share >= 8 && !swatch.IsBackground), $"{minnexItemId}: the match swatches are the palette colours of 8% or more that are not background.");
      }
    }

    Require(sink.Changes.Count == items.Count && sink.Changes.All(change => change.Dimensions!.SequenceEqual(AnalyzeColorStageExecutor.Dimensions)), "Each analysed item is published with the colour dimensions.");

    // The same tier: kept. A new tier: analysed again. No tier: the profile goes.
    var first = items[0].MinnexItemId;
    RunColor(database.Path, sink, SecondRun, first);
    Require(ThumbnailTestSupport.Scalar<string>(database.Path, $"SELECT analyzed_at FROM color_profiles WHERE minnex_item_id = '{first}';") == "2026-09-29T10:00:00.000Z", "A profile of the same tier and algorithm version is kept.");
    var revision = ThumbnailTestSupport.Scalar<string>(database.Path, $"SELECT shown_revision_id FROM minnex_items WHERE id = '{first}';");
    var grey = Path.Combine(tiers, "grey.png");
    using (var flat = Image.Black(64, 48, bands: 3) + 128)
    {
      flat.Cast(Enums.BandFormat.Uchar).Pngsave(grey);
    }

    ThumbnailTestSupport.Execute(database.Path, "DELETE FROM thumbnail_artifacts WHERE revision_id = $id;", ("$id", revision));
    InsertSmallTier(database.Path, revision, grey);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(ColorProfileStore.ReadCurrent(connection, first) is null, "A profile of a replaced tier is no longer current.");
    }

    RunColor(database.Path, sink, SecondRun, first);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(ColorProfileStore.ReadCurrent(connection, first) is { Profile: { Category: "gray", BlackAndWhite: true } }, "A new tier is analysed again.");
    }

    ThumbnailTestSupport.Execute(database.Path, "DELETE FROM thumbnail_artifacts WHERE revision_id = $id;", ("$id", revision));
    var count = sink.Changes.Count;
    Require(RunColor(database.Path, sink, SecondRun, first)[first].BlockedReason == AnalyzeColorStageExecutor.MissingThumbnailReason
            && ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT COUNT(*) FROM color_profiles WHERE minnex_item_id = '{first}';") == 0
            && ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT COUNT(*) FROM color_swatches WHERE minnex_item_id = '{first}';") == 0
            && sink.Changes.Count == count + 1, "Without a small tier the item is blocked and loses its profile and swatches.");

    // A merge retires a minnex item: its profile goes with it.
    var survivor = items[1].MinnexItemId;
    var retired = items[2].MinnexItemId;
    var kept = new MinnexItemService(database.Path).Merge(survivor, retired, "test");
    var gone = kept == survivor ? retired : survivor;
    Require(ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT COUNT(*) FROM color_profiles WHERE minnex_item_id = '{gone}';") == 0
            && ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT COUNT(*) FROM color_swatches WHERE minnex_item_id = '{gone}';") == 0, "The retired minnex item's profile and swatches go with it.");

    // A merge between the lane's analysis and its write: the retired minnex item gets no profile and its item does not fail.
    var (third, fourth) = (items[3].MinnexItemId, items[4].MinnexItemId);
    ThumbnailTestSupport.Execute(database.Path, "DELETE FROM color_swatches WHERE minnex_item_id IN ($a, $b); DELETE FROM color_profiles WHERE minnex_item_id IN ($a, $b);", ("$a", third), ("$b", fourth));
    var executor = new AnalyzeColorStageExecutor(database.Path, null, () => SecondRun);
    var context = new StageLaneContext(database.Path, JobId, "subtask_color", CaptureStageContracts.AnalyzeColorStageId, PipelineExecutionClass.StreamingItemWorker, NoJobParams, 0, (_, _) => { });
    var outcomes = new[] { third, fourth }.ToDictionary(id => id, id => executor.ExecuteItem(new PipelineWorkItem($"item_{id}", 0, null, null, id), context, CancellationToken.None), StringComparer.Ordinal);
    var survived = new MinnexItemService(database.Path).Merge(third, fourth, "test");
    var retiredLate = survived == third ? fourth : third;
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var late = outcomes[retiredLate];
      Require(late is { Result.Success: true, Write: not null }, "The analysis of the minnex item that is retired next has a write.");
      late.Write!(command);
      transaction.Commit();
    }

    Require(ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT COUNT(*) FROM color_profiles WHERE minnex_item_id = '{retiredLate}';") == 0
            && ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT COUNT(*) FROM color_swatches WHERE minnex_item_id = '{retiredLate}';") == 0, "A write for a minnex item a merge retired since stores nothing.");
  }

  // ------------------------------------------------------------------ facets

  private static void FeedsTheCaptureDimensions()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var phone = LibraryTestRecords.AddFile(database.Path, JobId, root, "IMG_0001.HEIC", "phone", size: 2_400_000);
    var screenshot = LibraryTestRecords.AddFile(database.Path, JobId, root, "shot.png", "shot", size: 300_000);
    var clip = LibraryTestRecords.AddFile(database.Path, JobId, root, "clip.mov", "clip", size: 40_000_000);
    var pending = LibraryTestRecords.AddFile(database.Path, JobId, root, "later.cr2", "later", size: 25_000_000);
    var second = LibraryTestRecords.AddFile(database.Path, JobId, root, "IMG_0002.HEIC", "phone2", size: 2_500_000);
    var live = LibraryTestRecords.AddFile(database.Path, JobId, root, "IMG_0003.HEIC", "live", size: 2_000_000);
    var liveClip = LibraryTestRecords.AddFile(database.Path, JobId, root, "IMG_0003.MOV", "liveclip", size: 3_000_000);
    ThumbnailTestSupport.Execute(database.Path, """
        UPDATE file_copies SET minnex_item_id = 'minnex_item_live', capture_role = 'motion_clip' WHERE id = 'file_copy_liveclip';
        UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';
        DELETE FROM minnex_items WHERE id = 'minnex_item_liveclip';
        UPDATE minnex_items SET aspect_ratio = 1.5 WHERE id = 'minnex_item_later';
        INSERT INTO file_copy_intent (file_copy_id, quarter_turns) VALUES ('file_copy_phone2', 1);
        """);
    WriteProfile(database.Path, phone.RevisionId, PhoneProfile("iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Telephoto, 77, modes: new[] { CaptureModes.Portrait, CaptureModes.Hdr }));
    WriteProfile(database.Path, second.RevisionId, PhoneProfile("iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Main, 24));
    WriteProfile(database.Path, live.RevisionId, PhoneProfile("iPhone 14 Pro", CaptureProfiles.Front, "front", 23));
    WriteProfile(database.Path, screenshot.RevisionId, new CaptureProfile(1, "png", "photo", new[] { 1179, 2556 }, null, null, null, null, null, null, Array.Empty<string>(), CaptureOrigins.Screenshot, "iPhone Pro", false, null, null, "iPhone Pro", "other"));
    WriteProfile(database.Path, clip.RevisionId, new CaptureProfile(1, "mov", "video", new[] { 3840, 2160 }, "Canon", "EOS R6", null, null, "RF24-105mm F4 L IS USM", 50, new[] { CaptureModes.HighFrameRate, CaptureModes.Uhd }, CaptureOrigins.Camera, null, true, null, new CaptureVideo(125.4, 60, "hevc"), "Canon EOS R6", "camera"));
    ThumbnailTestSupport.Execute(database.Path, """
        INSERT INTO camera_framings (model, framing, sample_count, source, measured_at) VALUES ('iPhone 14 Pro', 24, 9, 'measured', '2026-09-29T10:00:00.000Z');
        UPDATE capture_profiles SET zoom_step = 3 WHERE revision_id = 'file_copy_revision_phone';
        UPDATE capture_profiles SET zoom_step = 1 WHERE revision_id = 'file_copy_revision_phone2';
        UPDATE minnex_items SET camera_make = 'Apple', camera_model = 'iPhone 14 Pro', lens_model = 'iPhone 14 Pro back triple camera 9mm f/2.8' WHERE id = 'minnex_item_phone';
        UPDATE minnex_items SET camera_make = 'Canon', camera_model = 'Canon EOS R6', lens_model = 'RF24-105mm F4 L IS USM' WHERE id = 'minnex_item_clip';
        """);

    var (index, ordinals) = BuildIndex(database.Path, new CaptureFacetSource());
    IReadOnlyList<string> Leaves(string minnexItemId, string dimension) => index.LeavesOf(ordinals[minnexItemId], dimension).OrderBy(id => id, StringComparer.Ordinal).ToArray();
    Require(Leaves(phone.MinnexItemId, "capture").SequenceEqual(new[] { "capture:mode:hdr", "capture:mode:portrait" }) && index.FindNode("capture", "capture:mode:portrait")?.GroupId == "capture:photo_modes", "Photo modes sit in their group.");
    Require(Leaves(live.MinnexItemId, "capture").SequenceEqual(new[] { "capture:mode:live" }) && index.FindNode("capture", "capture:mode:live")!.Label == "Live Photos", "A minnex item holding a paired clip is a Live Photo.");
    Require(Leaves(clip.MinnexItemId, "capture").SequenceEqual(new[] { "capture:mode:hfr", "capture:mode:uhd" }) && index.FindNode("capture", "capture:mode:uhd")?.GroupId == "capture:video_modes", "Video modes sit in their group.");
    Require(Leaves(phone.MinnexItemId, "camera").SequenceEqual(new[] { "camera:lens:tele", "camera:side:back", "camera:zoom:3" }), $"Side, lens and zoom; got {string.Join(", ", Leaves(phone.MinnexItemId, "camera"))}.");
    Require(Leaves(live.MinnexItemId, "camera").SequenceEqual(new[] { "camera:side:front" }), "The front camera is a side, not a lens.");
    Require(Leaves(clip.MinnexItemId, "camera").SequenceEqual(new[] { "camera:lens:name:RF24-105mm F4 L IS USM" }), "Another camera's lens is named.");
    Require(Leaves(screenshot.MinnexItemId, "origin").SequenceEqual(new[] { "origin:screenshot:iPhone Pro" }) && index.FindNode("origin", "origin:screenshot:iPhone Pro")!.ParentId == "origin:screenshot" && index.FindNode("origin", "origin:screenshot")!.Label == "Screenshots", "Origin kind, then the screen.");
    Require(Leaves(clip.MinnexItemId, "origin").SequenceEqual(new[] { "origin:camera" }) && Leaves(clip.MinnexItemId, "source").SequenceEqual(new[] { "source:camera:Canon EOS R6" }), "A camera file is from a camera; its source is its kind then its device.");
    Require(Leaves(pending.MinnexItemId, "origin").Count == 0 && Leaves(pending.MinnexItemId, "capture").Count == 0 && Leaves(pending.MinnexItemId, "source").Count == 0, "An item whose profile is not computed yet has no origin, capture or source value, so it is not counted under 'No camera data'.");
    Require(Leaves(pending.MinnexItemId, "file").SequenceEqual(new[] { "file:bytes:5", "file:format:cr2", "file:ratio:landscape:3/2" }) && index.FindNode("file", "file:format:cr2")!.ParentId == "file:kind:raw" && index.FindNode("file", "file:kind:raw")!.ParentId == "file:kind:photo", $"Without a profile the File values come from the file: the format by its extension (RAW under Photos), its size and its aspect ratio; got {string.Join(", ", Leaves(pending.MinnexItemId, "file"))}.");
    Require((index.FindNode("file", "file:size")!.Flags & FacetNodeFlags.OrderedChildren) != 0, $"File sizes read from small to large: {index.FindNode("file", "file:size")}.");
    Require(Leaves(screenshot.MinnexItemId, "file").SequenceEqual(new[] { "file:bytes:1", "file:format:png", "file:pixels:2556x1179", "file:ratio:portrait:19.5/9" }) && index.FindNode("file", "file:ratio:portrait:19.5/9")!.Label == "9:19.5" && index.FindNode("file", "file:pixels:2556x1179") is { Label: "2556 × 1179", Note: "iPhone Pro screen", ParentId: "file:res:hd" }, $"A screen-sized PNG: its size tier, exact size with the known note, and portrait shape; got {string.Join(", ", Leaves(screenshot.MinnexItemId, "file"))}.");
    Require(Leaves(clip.MinnexItemId, "file").Contains("file:length:3") && Leaves(clip.MinnexItemId, "file").Contains("file:format:mov") && index.FindNode("file", "file:format:mov")!.ParentId == "file:kind:video" && index.FindNode("file", "file:pixels:3840x2160")!.Note == "4K", "A video has its length band; a known size made mostly by videos is noted with the known size.");
    Require(Leaves(second.MinnexItemId, "file").Contains("file:ratio:portrait:4/3") && Leaves(phone.MinnexItemId, "file").Contains("file:ratio:landscape:4/3"), "The user's quarter turn turns the Shape, not the pixel size.");
    Require(index.FindNode("file", "file:pixels:4032x3024")!.Note == "iPhone 14 Pro", "Pixel sizes are counted over the whole library's minnex items.");
  }

  private static void TheLensGroupReadsTheMergedLens()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var photo = LibraryTestRecords.AddFile(database.Path, JobId, root, "stripped.jpg", "stripped");
    WriteProfile(
        database.Path,
        photo.RevisionId,
        new CaptureProfile(1, "jpeg", CaptureProfiles.PhotoKind, new[] { 4000, 3000 }, null, null, null, null, null, null, Array.Empty<string>(), CaptureOrigins.None, null, false, null, null, "No camera data", "other"));
    ThumbnailTestSupport.Execute(
        database.Path,
        "UPDATE minnex_items SET camera_make = 'Canon', camera_model = 'Canon EOS 40D', lens_model = 'EF 70-300mm' WHERE id = $id;",
        ("$id", photo.MinnexItemId));

    var (index, ordinals) = BuildIndex(database.Path, new CaptureFacetSource());
    var leaves = index.LeavesOf(ordinals[photo.MinnexItemId], "camera").OrderBy(id => id, StringComparer.Ordinal).ToArray();
    Require(
        leaves.Contains("camera:lens:name:EF 70-300mm"),
        $"The Lens group reads the merged lens_model; got [{string.Join(", ", leaves)}].");

    // Negative check: with merged lens_model NULL, even if the shown profile carries a lens, the item is in no Lens node.
    WriteProfile(
        database.Path,
        photo.RevisionId,
        new CaptureProfile(1, "jpeg", CaptureProfiles.PhotoKind, new[] { 4000, 3000 }, "Canon", "EOS 40D", null, null, "Stale Profile Lens", null, Array.Empty<string>(), CaptureOrigins.Camera, null, true, null, null, "Canon EOS 40D", "camera"));
    ThumbnailTestSupport.Execute(
        database.Path,
        "UPDATE minnex_items SET lens_model = NULL WHERE id = $id;",
        ("$id", photo.MinnexItemId));

    var (withoutLensIndex, withoutLensOrdinals) = BuildIndex(database.Path, new CaptureFacetSource());
    var withoutLensLeaves = withoutLensIndex.LeavesOf(withoutLensOrdinals[photo.MinnexItemId], "camera").ToArray();
    Require(
        !withoutLensLeaves.Any(id => id.StartsWith("camera:lens:", StringComparison.Ordinal)),
        $"With merged lens_model NULL the item is in no Lens node; got [{string.Join(", ", withoutLensLeaves)}].");
  }

  private static void FeedsTheColorDimensions()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var tiers = Path.Combine(database.Root, "tiers");
    Directory.CreateDirectory(tiers);
    var colours = new (string Key, byte R, byte G, byte B)[] { ("sky", 110, 170, 230), ("sky2", 104, 164, 224), ("grass", 60, 140, 40), ("black", 0, 0, 0) };
    var files = new Dictionary<string, DiscoveredFileRow>(StringComparer.Ordinal);
    foreach (var (key, r, g, b) in colours)
    {
      files[key] = LibraryTestRecords.AddFile(database.Path, JobId, root, key + ".jpg", key);
      var tier = Path.Combine(tiers, key + ".png");
      using (var image = Image.Black(64, 48, bands: 3).NewFromImage(r, g, b))
      {
        image.Cast(Enums.BandFormat.Uchar).Pngsave(tier);
      }

      InsertSmallTier(database.Path, files[key].RevisionId, tier);
    }

    var unanalysed = LibraryTestRecords.AddFile(database.Path, JobId, root, "later.jpg", "later");
    RunColor(database.Path, null, FirstRun, files.Values.Select(file => file.MinnexItemId).ToArray());
    var (index, ordinals) = BuildIndex(database.Path, new ColorFacetSource());
    ColorProfile Profile(string key)
    {
      using var connection = PipelineSqlite.OpenRead(database.Path);
      return ColorProfileStore.ReadCurrent(connection, files[key].MinnexItemId)!.Profile;
    }

    var sky = Profile("sky");
    var sky2 = Profile("sky2");
    Require(index.LeavesOf(ordinals[files["sky"].MinnexItemId], "color").SequenceEqual(new[] { ColorFacetSource.ShadeNode(sky.Shade) }), "An analysed item's Colors value is its shade.");
    var shadeNode = index.FindNode("color", ColorFacetSource.ShadeNode(sky.Shade))!;
    var categoryNode = index.FindNode("color", shadeNode.ParentId!)!;
    Require(categoryNode.Id == ColorFacetSource.CategoryNode(sky.Category) && categoryNode.ParentId == ColorFacetSource.FamilyNode(sky.Family) && shadeNode.Label == ColorNames.ShadeLabel(sky.Shade), "Shade under category under family.");
    Require(sky.Shade == sky2.Shade, $"The two sky tiers share a shade; got {sky.Shade} and {sky2.Shade}.");
    var meanL = (ColorProfileStore.DominantSwatch(sky).L + ColorProfileStore.DominantSwatch(sky2).L) / 2;
    var meanA = (ColorProfileStore.DominantSwatch(sky).A + ColorProfileStore.DominantSwatch(sky2).A) / 2;
    var meanB = (ColorProfileStore.DominantSwatch(sky).B + ColorProfileStore.DominantSwatch(sky2).B) / 2;
    var (red, green, blue) = ColorSpaces.LabToRgb(meanL, meanA, meanB);
    Require(shadeNode.Swatch == ColorSpaces.Hex(red, green, blue), $"A shade's swatch is the Lab mean of its items' dominant colours; got {shadeNode.Swatch}.");

    Require(index.LeavesOf(ordinals[unanalysed.MinnexItemId], "color").SequenceEqual(new[] { ColorFacetSource.NotAnalyzed }) && index.LeavesOf(ordinals[unanalysed.MinnexItemId], "hue").Count == 0 && index.LeavesOf(ordinals[unanalysed.MinnexItemId], "tone").Count == 0, "An item without a profile is 'Not analyzed' and has no hue or tone.");
    Require(index.FindNode("color", ColorFacetSource.NotAnalyzed)!.Flags.HasFlag(FacetNodeFlags.Missing), "'Not analyzed' is the missing row.");
    Require(index.LeavesOf(ordinals[files["sky"].MinnexItemId], "hue").SequenceEqual(new[] { ColorFacetSource.HueNode(sky.HueSegment) }) && index.FindNode("hue", ColorFacetSource.HueNode(sky.HueSegment))!.Label.StartsWith("Hue ", StringComparison.Ordinal), "The hue segment of the dominant colour.");
    var black = Profile("black");
    Require(index.LeavesOf(ordinals[files["black"].MinnexItemId], "hue").SequenceEqual(new[] { "hue:black" }) && black.Kelvin is null, "A black image sits on the black neutral and has no kelvin.");
    var blackTone = index.LeavesOf(ordinals[files["black"].MinnexItemId], "tone");
    Require(!blackTone.Any(leaf => leaf.StartsWith("tone:k:", StringComparison.Ordinal)) && blackTone.Contains("tone:m:bw") && index.FindNode("tone", "tone:m:bw")!.GroupId == "tone:mono", "Without kelvin there is no colour temperature band; tone bands sit in their groups.");
    Require(index.LeavesOf(ordinals[files["sky"].MinnexItemId], "tone").OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(ColorBands.ToneLeaves(sky).Select(ColorFacetSource.ToneNode).OrderBy(id => id, StringComparer.Ordinal)), "The tone values are the profile's bands.");
    Require(index.FindDimension("hue")!.Has(FacetDimensionOptions.Hidden) && index.FindDimension("tone")!.Has(FacetDimensionOptions.NaturalOrder), "Hue is not listed; tone keeps its designed order.");
  }

  // ------------------------------------------------------------------ detail parts

  private static void WritesTheCaptureAndColorDetailParts()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var phone = LibraryTestRecords.AddFile(database.Path, JobId, root, "IMG_0001.HEIC", "phone", size: 2_400_000);
    var pending = LibraryTestRecords.AddFile(database.Path, JobId, root, "later.jpg", "later");
    WriteProfile(database.Path, phone.RevisionId, PhoneProfile("iPhone 14 Pro", CaptureProfiles.Back, CaptureProfiles.Telephoto, 77, modes: new[] { CaptureModes.Night, CaptureModes.Motion }));
    ThumbnailTestSupport.Execute(database.Path, "UPDATE capture_profiles SET zoom_step = 3 WHERE revision_id = $id;", ("$id", phone.RevisionId));
    ThumbnailTestSupport.Execute(
        database.Path,
        """
        UPDATE minnex_items
        SET camera_make = 'Apple',
            camera_model = 'iPhone 14 Pro',
            lens_model = 'iPhone 14 Pro back triple camera 9mm f/2.8',
            aperture = 1.8,
            exposure_time = 0.01,
            iso = 50
        WHERE id = $id;
        """,
        ("$id", phone.MinnexItemId));
    var tier = Path.Combine(database.Root, "tier.png");
    using (var image = Image.Black(64, 48, bands: 3).NewFromImage(200, 120, 60))
    {
      image.Cast(Enums.BandFormat.Uchar).Pngsave(tier);
    }

    InsertSmallTier(database.Path, phone.RevisionId, tier);
    RunColor(database.Path, null, FirstRun, phone.MinnexItemId);
    using var connection = PipelineSqlite.OpenRead(database.Path);
    using var capture = Detail(new CaptureDetailPart(), connection, phone.MinnexItemId);
    var root0 = capture.RootElement;
    Require(root0.GetProperty("state").GetString() == "classified" && root0.GetProperty("zoomStep").GetDouble() == 3 && root0.GetProperty("modes").EnumerateArray().Select(mode => mode.GetString()).SequenceEqual(new[] { "motion", "night" })
            && root0.GetProperty("pixels")[0].GetInt32() == 4032 && root0.GetProperty("megapixels").GetDouble() == 12.2 && root0.GetProperty("fileSize").GetInt64() == 2_400_000
            && root0.GetProperty("lensClass").GetString() == "telephoto" && root0.GetProperty("exposure").GetProperty("iso").GetInt32() == 50, $"The capture part holds the profile, zoom, modes and file size; got {root0.GetRawText()}.");
    using var notClassified = Detail(new CaptureDetailPart(), connection, pending.MinnexItemId);
    Require(notClassified.RootElement.GetProperty("state").GetString() == "not_classified", "An item without a profile says so.");
    using var color = Detail(new ColorDetailPart(), connection, phone.MinnexItemId);
    Require(color.RootElement.GetProperty("state").GetString() == "analyzed" && color.RootElement.GetProperty("palette").GetArrayLength() >= 1 && color.RootElement.GetProperty("tileColor").GetString()!.StartsWith('#')
            && color.RootElement.GetProperty("shadeLabel").GetString() == ColorNames.ShadeLabel(color.RootElement.GetProperty("shade").GetString()!), $"The colour part holds the profile with the shade label; got {color.RootElement.GetRawText()}.");
    using var noThumbnail = Detail(new ColorDetailPart(), connection, pending.MinnexItemId);
    Require(noThumbnail.RootElement.GetProperty("state").GetString() == "no_thumbnail", "An item without a small tier says so.");
  }

  private static void TheCaptureRowsReadTheMergedValues()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var original = LibraryTestRecords.AddFile(database.Path, JobId, root, "original.mov", "orig");
    var stripped = LibraryTestRecords.AddFile(database.Path, JobId, root, "stripped.mov", "stripped");
    ThumbnailTestSupport.Execute(
        database.Path,
        """
        UPDATE file_copies SET minnex_item_id = $itemId WHERE id = $strippedCopyId;
        DELETE FROM minnex_items WHERE id = $strippedItemId;
        UPDATE minnex_items
        SET canonical_file_copy_id = $strippedCopyId,
            shown_revision_id = $strippedRevId,
            camera_make = 'Canon',
            camera_model = 'Canon EOS 40D',
            lens_model = 'EF 70-300mm',
            aperture = 6.3,
            exposure_time = 0.008,
            iso = 200,
            duration_seconds = 12.5
        WHERE id = $itemId;
        """,
        ("$itemId", original.MinnexItemId),
        ("$strippedCopyId", stripped.FileCopyId),
        ("$strippedItemId", stripped.MinnexItemId),
        ("$strippedRevId", stripped.RevisionId));
    WriteProfile(
        database.Path,
        original.RevisionId,
        new CaptureProfile(1, "mov", CaptureProfiles.VideoKind, new[] { 1920, 1080 }, "Canon", "EOS 40D", null, null, "EF 70-300mm", null, Array.Empty<string>(), CaptureOrigins.Camera, null, true, new CaptureExposure(6.3, 0.008, 200), new CaptureVideo(12.5, 30, "h264"), "Canon EOS 40D", "camera"));
    WriteProfile(
        database.Path,
        stripped.RevisionId,
        new CaptureProfile(1, "mov", CaptureProfiles.VideoKind, new[] { 1920, 1080 }, null, null, null, null, null, null, Array.Empty<string>(), CaptureOrigins.None, null, false, null, new CaptureVideo(9.0, 24, "hevc"), "No camera data", "other"));

    using var connection = PipelineSqlite.OpenRead(database.Path);
    using var capture = Detail(new CaptureDetailPart(), connection, original.MinnexItemId);
    var root0 = capture.RootElement;
    Require(
        root0.GetProperty("make").GetString() == "Canon"
        && root0.GetProperty("model").GetString() == "Canon EOS 40D"
        && root0.GetProperty("lensName").GetString() == "EF 70-300mm"
        && !root0.TryGetProperty("lensClass", out _)
        && root0.GetProperty("exposure").GetProperty("fNumber").GetDouble() == 6.3
        && root0.GetProperty("exposure").GetProperty("exposureSeconds").GetDouble() == 0.008
        && root0.GetProperty("exposure").GetProperty("iso").GetInt32() == 200
        && root0.GetProperty("video").GetProperty("durationSeconds").GetDouble() == 12.5
        && root0.GetProperty("video").GetProperty("framesPerSecond").GetDouble() == 24
        && root0.GetProperty("video").GetProperty("codec").GetString() == "hevc",
        $"The capture part reads make, model, lens, exposure and video duration from minnex_items while keeping video fps/codec from the shown profile; got {root0.GetRawText()}.");

    // Negative check: with all merged values NULL, make, model, lens and exposure are absent even if the shown profile has them.
    WriteProfile(
        database.Path,
        stripped.RevisionId,
        new CaptureProfile(1, "mov", CaptureProfiles.VideoKind, new[] { 1920, 1080 }, "Sony", "A7", null, null, "FE 50mm", null, Array.Empty<string>(), CaptureOrigins.Camera, null, true, new CaptureExposure(1.8, 0.01, 100), new CaptureVideo(9.0, 24, "hevc"), "Sony A7", "camera"));
    ThumbnailTestSupport.Execute(
        database.Path,
        """
        UPDATE minnex_items
        SET camera_make = NULL, camera_model = NULL, lens_model = NULL,
            aperture = NULL, exposure_time = NULL, iso = NULL, duration_seconds = NULL
        WHERE id = $itemId;
        """,
        ("$itemId", original.MinnexItemId));

    using var cleared = Detail(new CaptureDetailPart(), connection, original.MinnexItemId);
    var root1 = cleared.RootElement;
    Require(
        !root1.TryGetProperty("make", out _)
        && !root1.TryGetProperty("model", out _)
        && !root1.TryGetProperty("lensClass", out _)
        && !root1.TryGetProperty("lensName", out _)
        && !root1.TryGetProperty("exposure", out _)
        && root1.TryGetProperty("video", out var video1)
        && !video1.TryGetProperty("durationSeconds", out _)
        && video1.GetProperty("framesPerSecond").GetDouble() == 24
        && video1.GetProperty("codec").GetString() == "hevc",
        $"With all merged values NULL, make, model, lens and exposure are absent; got {root1.GetRawText()}.");

    // Video formatKind with null profile.Video still writes video with merged durationSeconds.
    WriteProfile(
        database.Path,
        stripped.RevisionId,
        new CaptureProfile(1, "mov", CaptureProfiles.VideoKind, new[] { 1920, 1080 }, null, null, null, null, null, null, Array.Empty<string>(), CaptureOrigins.None, null, false, null, null, "No camera data", "other"));
    ThumbnailTestSupport.Execute(
        database.Path,
        "UPDATE minnex_items SET duration_seconds = 12.5 WHERE id = $itemId;",
        ("$itemId", original.MinnexItemId));
    using var videoWithoutProfileBlock = Detail(new CaptureDetailPart(), connection, original.MinnexItemId);
    var root2 = videoWithoutProfileBlock.RootElement;
    Require(
        root2.TryGetProperty("video", out var video2)
        && video2.GetProperty("durationSeconds").GetDouble() == 12.5
        && !video2.TryGetProperty("framesPerSecond", out _)
        && !video2.TryGetProperty("codec", out _),
        $"A video formatKind with no profile.Video still writes merged durationSeconds; got {root2.GetRawText()}.");
  }

  // ------------------------------------------------------------------ colour match

  private static void MatchesColorsLikeAScanOfEveryProfile()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var random = new Random(20260929);
    var profiles = new Dictionary<int, ColorProfile>();
    for (var item = 0; item < 400; item++)
    {
      LibraryTestRecords.AddFile(database.Path, JobId, root, $"{item}.jpg", $"m{item}");
    }

    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    {
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      for (var item = 0; item < 400; item++)
      {
        var palette = Enumerable.Range(0, 5).Select(_ => new ColorSwatch(
            "#000000",
            Math.Round(random.NextDouble() * 20, 1),
            random.Next(4) == 0 ? ColorSwatch.BackgroundFlag : 0,
            Math.Round(random.NextDouble() * 100, 1),
            Math.Round(random.NextDouble() * 160 - 80, 1),
            Math.Round(random.NextDouble() * 160 - 80, 1))).ToArray();
        var profile = new ColorProfile(1, palette, "#000000", new[] { 0d, 0, 0 }, "neutral", "gray", "silver", "gray", "neutral", null, 0, 50, 10, 5, 0, "limited", false, null, "#000000");
        ColorProfileStore.Upsert(command, $"minnex_item_m{item}", $"file_copy_revision_m{item}", "tier", null, profile, "2026-09-29T10:00:00.000Z");
        command.Parameters.Clear();
        command.CommandText = "SELECT ordinal FROM minnex_items WHERE id = $id;";
        command.Parameters.AddWithValue("$id", $"minnex_item_m{item}");
        profiles[Convert.ToInt32(command.ExecuteScalar())] = profile;
      }

      transaction.Commit();
    }

    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var index = ColorMatchIndex.Load(connection);
      var matched = RequireMatchesAScan(index, profiles, random, 200);
      Require(matched > 200, $"The random queries find matches; got {matched}.");

      // Changed and removed profiles leave the index once their items are refreshed.
      using (var writer = PipelineSqlite.OpenReadWrite(database.Path))
      using (var transaction = writer.BeginTransaction(deferred: false))
      using (var command = writer.CreateCommand())
      {
        command.Transaction = transaction;
        foreach (var (ordinal, profile) in profiles.Take(40).ToArray())
        {
          var id = ReadRow(connection, "SELECT id FROM minnex_items WHERE ordinal = $id;", ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture))[0]!.ToString()!;
          if (ordinal % 2 == 0)
          {
            ColorProfileStore.Delete(command, id);
            profiles.Remove(ordinal);
          }
          else
          {
            var moved = profile with { Palette = profile.Palette.Select(swatch => swatch with { L = Math.Round(100 - swatch.L, 1), A = -swatch.A }).ToArray() };
            ColorProfileStore.Upsert(command, id, $"revision_{ordinal}", "tier", null, moved, "2026-09-29T11:00:00.000Z");
            profiles[ordinal] = moved;
          }
        }

        transaction.Commit();
      }

      var refreshed = ReadColumn(connection, "SELECT id || ' ' || ordinal FROM minnex_items;", 0)
          .Select(row => row.Split(' '))
          .Select(parts => new FacetItem(parts[0], int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)))
          .OrderBy(item => item.Ordinal)
          .Take(50)
          .ToArray();
      index.Refresh(connection, refreshed);
      RequireMatchesAScan(index, profiles, random, 100);
      Require(index.Count == profiles.Values.Sum(profile => profile.Palette.Count(swatch => swatch.Share >= 8 && !swatch.IsBackground)), "The index holds exactly the stored match swatches after a refresh.");
    }
  }

  private static int RequireMatchesAScan(ColorMatchIndex index, IReadOnlyDictionary<int, ColorProfile> profiles, Random random, int queries)
  {
    var matched = 0;
    for (var query = 0; query < queries; query++)
    {
      var (l, a, b) = (random.NextDouble() * 100, random.NextDouble() * 160 - 80, random.NextDouble() * 160 - 80);
      var expected = profiles.Where(entry => ColorBands.MatchesColor(entry.Value, l, a, b)).Select(entry => entry.Key).OrderBy(ordinal => ordinal).ToArray();
      var actual = index.Match(l, a, b);
      Require(actual.SequenceEqual(expected), $"The colour match index finds what a scan of every profile finds at Lab {l:0.0} {a:0.0} {b:0.0}: {actual.Length} against {expected.Length}.");
      Require(index.MatchSet(l, a, b).Equals(OrdinalBitmap.FromSorted(expected)), "The colour match as a scope set holds the same ordinals.");
      var distances = index.MatchDistances(l, a, b);
      Require(
          distances.Select(match => match.Ordinal).SequenceEqual(expected)
              && distances.All(match => Math.Abs(match.Distance - ColorProfileStore.MatchableSwatches(profiles[match.Ordinal]).Min(entry => ColorSpaces.DeltaE00(entry.Swatch.L, entry.Swatch.A, entry.Swatch.B, l, a, b))) < 1e-3),
          "The colour match gives each minnex item the difference of its closest palette colour.");
      matched += expected.Length;
    }

    return matched;
  }

  // ------------------------------------------------------------------ support

  private sealed class RecordingSink : ILibraryChangeSink
  {
    public List<LibraryChange> Changes { get; } = new();

    public void Publish(LibraryChange change) => Changes.Add(change);
  }

  private sealed record Fixture(string FileName, JsonElement Exiftool, JsonElement? Ffprobe);

  private static Fixture LoadFixture(string repoRoot, string fileName)
  {
    foreach (var path in Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "exiftool"), "*.json"))
    {
      using var fixture = JsonDocument.Parse(File.ReadAllText(path));
      var source = fixture.RootElement.GetProperty("source");
      var relativePath = source.GetProperty("relative_path").GetString()!;
      if (!relativePath.EndsWith("/" + fileName, StringComparison.Ordinal) && !Path.GetFileName(path).StartsWith(fileName + ".", StringComparison.Ordinal))
      {
        continue;
      }

      var sha = source.GetProperty("sha256").GetString()!;
      var ffprobePath = Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "ffprobe"), $"*.{sha}.json").FirstOrDefault();
      JsonElement? ffprobe = null;
      if (ffprobePath is not null)
      {
        using var probe = JsonDocument.Parse(File.ReadAllText(ffprobePath));
        ffprobe = probe.RootElement.TryGetProperty("parsed_json", out var parsed) && parsed.ValueKind == JsonValueKind.Object ? parsed.Clone() : null;
      }

      return new Fixture(Path.GetFileName(relativePath), fixture.RootElement.GetProperty("parsed_json")[0].Clone(), ffprobe);
    }

    throw new InvalidOperationException($"No exiftool fixture for '{fileName}'.");
  }

  private static MetadataEvidenceDocument StoreEvidence(string databasePath, DiscoveredFileRow file, Fixture fixture)
  {
    var tools = new Dictionary<string, string>(StringComparer.Ordinal) { [MetadataEvidenceBuilder.ExiftoolTool] = "13.59" };
    if (fixture.Ffprobe is not null)
    {
      tools[MetadataEvidenceBuilder.FfprobeTool] = "8.1.2";
    }

    var document = MetadataEvidenceBuilder.Build(file.DiscoveredFilePath, tools, fixture.Exiftool, fixture.Ffprobe, Array.Empty<CapturedSidecar>(), null, Array.Empty<EvidenceNote>());
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    MetadataEvidenceStore.Upsert(command, file.RevisionId, EvidenceTestSupport.ExtractionJobId, EvidenceTestSupport.ExtractedAt, Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document)));
    transaction.Commit();
    return document;
  }

  /// <summary>The classifier and frame signal reader run on the evidence directly, mapped and resolved as resolve does.</summary>
  private static (CaptureProfile Profile, FrameSignals Signals) ClassifyDirectly(MetadataEvidenceDocument document, DiscoveredFileRow file)
  {
    var resolution = new MetadataResolutionEngine(() => FirstRun).Resolve(MetadataEvidenceMapper.Map(document, 1, file).Candidates, DefaultResolutionRules.All);
    var evidence = CaptureEvidence.From(document, file.RelativePath, resolution);
    var profile = CaptureProfiles.Classify(evidence);
    var time = FileCaptureTimes.From(resolution.Decisions.GetValueOrDefault("captured_at"), file.RelativePath);
    return (profile, FrameSignalReader.Read(evidence.Exiftool, time, profile.Model is not null || profile.OriginKind == CaptureOrigins.Camera, profile.Exposure));
  }

  private static Dictionary<string, StageExecutionResult> RunClassify(string databasePath, ILibraryChangeSink sink, DateTimeOffset now, IReadOnlyList<DiscoveredFileRow> files)
  {
    var items = files.Select((file, index) => new PipelineWorkItem(file.DiscoveredFileId, index, null, file.DiscoveredFileId, file.MinnexItemId)).ToList();
    return PipelineEngineTestSupport.RunLaneBatch(new ClassifyCaptureStageExecutor(databasePath, sink, () => now), databasePath, JobId, "subtask_classify", CaptureStageContracts.ClassifyCaptureStageId, items, NoJobParams)
        .ToDictionary(result => result.ItemId, result => result.Result, StringComparer.Ordinal);
  }

  private static Dictionary<string, StageExecutionResult> RunSweep(string databasePath, ILibraryChangeSink sink, IReadOnlyList<DiscoveredFileRow> files)
  {
    var items = files.Select((file, index) => new PipelineWorkItem(file.DiscoveredFileId, index, null, file.DiscoveredFileId, file.MinnexItemId)).ToList();
    return PipelineEngineTestSupport.RunLaneBatch(new CameraFramingSweepExecutor(sink, () => FirstRun), databasePath, JobId, "subtask_framing", CaptureStageContracts.MeasureCameraFramingStageId, items, NoJobParams)
        .ToDictionary(result => result.ItemId, result => result.Result, StringComparer.Ordinal);
  }

  private static Dictionary<string, StageExecutionResult> RunColor(string databasePath, ILibraryChangeSink? sink, DateTimeOffset now, params string[] minnexItemIds)
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"item_{id}", index, null, null, id)).ToList();
    return PipelineEngineTestSupport.RunLaneBatch(new AnalyzeColorStageExecutor(databasePath, sink, () => now), databasePath, JobId, "subtask_color", CaptureStageContracts.AnalyzeColorStageId, items, NoJobParams)
        .ToDictionary(result => result.ItemId["item_".Length..], result => result.Result, StringComparer.Ordinal);
  }

  private static CaptureProfile PhoneProfile(string model, string side, string? lensClass, int focal, IReadOnlyList<string>? modes = null) =>
      new(1, "heic", "photo", new[] { 4032, 3024 }, "Apple", model, side, lensClass, null, focal, modes ?? Array.Empty<string>(), CaptureOrigins.Camera, null, true, new CaptureExposure(1.8, 0.01, 50), null, model, "phone");

  private static void WriteProfile(string databasePath, string revisionId, CaptureProfile profile)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    CaptureProfileStore.Upsert(command, revisionId, 1, profile, new FrameSignals(null, new FrameCounters(null, null, null), null, null, null, profile.Model, profile.Exposure), "2026-09-29T10:00:00.000Z");
    transaction.Commit();
  }

  private static double? ReadZoom(string databasePath, string key) =>
      ThumbnailTestSupport.ScalarOrNull(databasePath, $"SELECT zoom_step FROM capture_profiles WHERE revision_id = '{FileCopyRevisions.IdPrefix}{key}';") is double zoom ? zoom : null;

  private static void InsertSmallTier(string databasePath, string revisionId, string path)
  {
    using var header = Image.NewFromFile(path);
    ThumbnailTestSupport.Execute(databasePath, """
        INSERT INTO thumbnail_artifacts (
                id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at,
                artifact_class, decode_path, encode_path, quality, settings, source_lineage, content_sha256)
        VALUES ($id, $revisionId, 'small', $path, $width, $height, $bytes, 'jpeg', '2026-09-29T09:00:00.000Z',
                'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 82, '{}', '{}', $sha256);
        """,
        ("$id", $"thumb_{revisionId}_small"),
        ("$revisionId", revisionId),
        ("$path", path),
        ("$width", header.Width),
        ("$height", header.Height),
        ("$bytes", new FileInfo(path).Length),
        ("$sha256", ThumbnailTestSupport.ContentSha256(File.ReadAllBytes(path))));
  }

  private static (FacetIndex Index, Dictionary<string, int> Ordinals) BuildIndex(string databasePath, IFacetSource source)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, ordinal FROM minnex_items;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ordinals[reader.GetString(0)] = reader.GetInt32(1);
      }
    }

    var index = new FacetIndex();
    var batch = new FacetIndexBatch();
    foreach (var definition in source.Dimensions)
    {
      batch.DefineDimension(definition);
    }

    foreach (var ordinal in ordinals.Values)
    {
      batch.AddItem(ordinal);
    }

    source.Fill(batch, connection, ordinals.Select(entry => new FacetItem(entry.Key, entry.Value)).ToArray(), CancellationToken.None);
    index.Apply(batch);
    return (index, ordinals);
  }

  private static JsonDocument Detail(IMinnexItemDetailPart part, SqliteConnection connection, string minnexItemId)
  {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream))
    {
      part.Write(writer, connection, minnexItemId, CancellationToken.None);
    }

    return JsonDocument.Parse(stream.ToArray());
  }

  private static object?[] ReadRow(SqliteConnection connection, string sql, string id)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      throw new InvalidOperationException($"No row for '{id}'.");
    }

    var values = new object?[reader.FieldCount];
    for (var index = 0; index < values.Length; index++)
    {
      values[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
    }

    return values;
  }

  private static IReadOnlyList<string> ReadColumn(SqliteConnection connection, string sql, int column)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var values = new List<string>();
    while (reader.Read())
    {
      values.Add(reader.GetValue(column).ToString()!);
    }

    return values;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
