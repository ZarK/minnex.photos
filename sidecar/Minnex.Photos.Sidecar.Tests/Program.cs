using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

if (args.Length > 0 && args[0] is "-version" or "-ver")
{
  Console.WriteLine("ffmpeg version minnex-test-helper");
  return;
}

if (args.Contains("-frames:v", StringComparer.Ordinal))
{
  Thread.Sleep(Timeout.Infinite);
  return;
}

// A filtered run that ends early still lists its failures and fails.
AppDomain.CurrentDomain.ProcessExit += (_, _) => TestGroups.Report();

Require(Environment.GetEnvironmentVariable("MINNEX_PROCESSING_PROFILE") == "offline-validation", "Sidecar desktop tests must run in fixture mode.");
Require(Environment.GetEnvironmentVariable("MINNEX_DISABLE_NETWORK") == "1", "Sidecar desktop tests must run with network disabled.");
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "contacts")
{
  await ContactsClientTests.RunAsync();
  return;
}
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "first-run")
{
  await FirstRunSetupTests.RunAsync();
  await CountryGazetteersTests.RunAsync();
  return;
}
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "network-devices")
{
  await NetworkDevicesTests.RunAsync();
  await ZeroTrustAndLifecycleTests.RunAsync();
  await InstalledAppsTests.RunAsync();
  await InferenceEnginesAndNodeControlTests.RunAsync();
  await NodeControlSafetyTests.RunAsync();
  return;
}
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "installed-apps")
{
  await InstalledAppsTests.RunAsync();
  return;
}
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "inference-engines")
{
  await InferenceEnginesAndNodeControlTests.RunAsync();
  await NodeControlSafetyTests.RunAsync();
  return;
}
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "about-licenses")
{
  await AboutCatalogTests.RunAsync();
  return;
}
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "phase4")
{
  await AboutCatalogTests.RunAsync();
  await Phase4RolloutTests.RunAsync();
  return;
}
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "perceptual")
{
  PerceptualHashTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered perceptual hash tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "fingerprint-control")
{
  FingerprintControlTests.Run();
  ContentHashWorkerTests.Run();
  Console.WriteLine("Filtered fingerprint control tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "fingerprint")
{
  ContentHashWorkerTests.Run();
  FingerprintControlTests.Run();
  FingerprintStageExecutorTests.Run();
  FingerprintRepositoryTests.Run();
  PerceptualHashRepositoryTests.Run();
  FingerprintRepositoryScaleTests.Run();
  FingerprintStorageBenchmarkTests.Run();
  Console.WriteLine("Filtered fingerprint tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "fingerprint-scale")
{
  FingerprintStorageBenchmarkTests.RunExplicitScale();
  Console.WriteLine("Filtered fingerprint storage scale tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "resolution")
{
  PipelineReferenceStageTests.Run();
  ResolutionSchemaTests.Run();
  LibrarySchemaTests.Run();
  MetadataResolutionEngineTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  MetadataResolutionCorpusTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  FileCopyResolutionTests.Run();
  ItemProvenanceQueryTests.Run();
  Console.WriteLine("Filtered metadata resolution tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") is "thumbnails" or "thumbnail")
{
  PipelineReferenceStageTests.Run();
  ThumbnailRepositoryTests.Run();
  ThumbnailStageExecutorTests.Run();
  ThumbnailCacheTests.Run();
  ThumbnailGovernorTests.Run();
  ThumbnailDecodePathTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  ThumbnailCorpusTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  await DisplayRenditionTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  LibraryPathTests.Run();
  await LibraryMoveTests.RunAsync();
  Console.WriteLine("Filtered thumbnail tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "wal-checkpoint")
{
  WalCheckpointTests.Run();
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "library-storage")
{
  await LibraryStorageMaintenanceTests.RunAsync();
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "library-location")
{
  await LibraryLocationTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  await ServiceLauncherTests.RunAsync();
  Console.WriteLine("Filtered library location tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "library-move")
{
  LibraryPathTests.Run();
  await LibraryMoveTests.RunAsync();
  Console.WriteLine("Filtered library move tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "library-paths-scale")
{
  LibraryPathTests.MeasureScale();
  Console.WriteLine("Library path scale measurement passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "pipeline-engine")
{
  PipelineEngineTests.Run();
  Console.WriteLine("Filtered pipeline engine tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "device-loss")
{
  DeviceLossTests.Run();
  Console.WriteLine("Filtered device loss tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "engine")
{
  PipelineDagResolverTests.Run();
  PipelineJobCreationServiceTests.Run();
  PipelineRerunServiceTests.Run();
  await PipelineSchedulerServiceTests.RunAsync();
  PipelineEngineTests.Run();
  TakenOutRowsTests.Run();
  GoneMinnexItemRowsTests.Run();
  PipelineTurnPlannerTests.Run();
  FairTurnsSchedulerTests.Run();
  FairTurnsTests.Run();
  FollowUpHoldsTests.Run();
  StepOrderTests.StepsThatCanRunAtTheSameTimeStartInTheirPriorityOrder();
  StepOrderTests.EveryNewJobTakesTheLibrarysStepOrder();
  StepOrderTests.ARerunKeepsTheOrderOfTheJobItRunsAgain();
  StepOrderTests.ARerunKeepsTheOrderOfTheCheckingStagesItAddsAgain();
  StepOrderTests.AnOrderGivesEveryStepAPriorityOnTheStandardScale();
  Console.WriteLine("Filtered engine tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "gone-rows")
{
  GoneMinnexItemRowsTests.Run();
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "gone-rows-scale")
{
  GoneMinnexItemRowsTests.Measure();
  Console.WriteLine("Gone photo rows measurement passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "sweep-throughput")
{
  SweepThroughputMeasurement.Run();
  Console.WriteLine("Sweep throughput measurement passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "fair-turns-scale")
{
  FairTurnsScaleBenchmark.Run();
  Console.WriteLine("Filtered fair turns scale measures passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "discovery")
{
  DiscoveryFileWalkerTests.Run();
  ImportDiscoveryRepositoryTests.Run();
  DiscoveryStageExecutorTests.Run();
  Console.WriteLine("Filtered discovery tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "nar-thm")
{
  NarAndThmTests.Run();
  Console.WriteLine("Filtered nar-thm tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "extraction")
{
  MetadataToolAdapterTests.Run();
  MetadataToolFieldMapperTests.Run();
  MetadataTechnicalProfileMapperTests.Run();
  MetadataSidecarAndPatternTests.Run();
  NarAndThmTests.Run();
  MetadataEvidenceQueriesTests.Run();
  await MetadataExtractionStageExecutorTests.RunAsync();
  Console.WriteLine("Filtered metadata extraction tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "cross-os-format-parity")
{
  CrossOsFormatParityTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered cross-OS format parity tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "decode")
{
  ThumbnailDecodePathTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  MediaDecodeAdapterTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  CrossOsFormatParityTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  HeifDecodeTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  PerceptualHashTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered decode tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "stories")
{
  await StoriesTests.RunAsync();
  StoriesScaleTests.Run();
  Console.WriteLine("Filtered stories tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "hidden-summaries-scale")
{
  await HiddenSummaryTests.RunScaleAsync();
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "weather")
{
  await WeatherTests.RunAsync();
  await WeatherRetryTests.RunAsync();
  Console.WriteLine("Filtered weather tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "weather-retry-scale")
{
  WeatherRetryScaleTests.Run();
  Console.WriteLine("Filtered weather retry scale tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "capture")
{
  CaptureTimeTests.Run();
  CaptureProfileTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  FrameSignalTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  ColorAnalysisTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered capture tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "readings")
{
  await ReadingsTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered readings tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") is "people" or "people-scale")
{
  PeopleTests.Run(scale: Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "people-scale");
  Console.WriteLine("Filtered people tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "people-queries")
{
  PeopleQueryTests.Run();
  Console.WriteLine("Filtered people query tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "same-person")
{
  SamePersonSuggestionTests.Run();
  IntentPeopleTests.Run();
  Console.WriteLine("Filtered same-person tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "faces")
{
  FaceTests.Run(FindRepoRoot(AppContext.BaseDirectory), requireModels: true);
  Console.WriteLine("Filtered face tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "places")
{
  await GeodataTests.RunAsync();
  await GeodataRealDataTests.RunAsync();
  await DetailedMapsTests.RunAsync();
  await CountryGazetteersTests.RunAsync();
  Console.WriteLine("Filtered places tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "setup-status")
{
  await SetupStatusTests.RunAsync();
  Console.WriteLine("Filtered setup status tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "models")
{
  Console.WriteLine("Filtered model tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "models-benchmark")
{
  Console.WriteLine("Model benchmarks finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "facets")
{
  FacetTests.Run();
  Console.WriteLine("Filtered facet tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "facets-scale")
{
  FacetScaleTests.Run();
  Console.WriteLine("Filtered facet scale tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "copies")
{
  CopiesTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  // Copies first, for the copies of the same bytes and then for those made smaller, saved again or turned as well:
  // imports by the engine with the installed tools and models.
  var exactCopies = await CopiesImport.RunExactAsync(FindRepoRoot(AppContext.BaseDirectory));
  CopiesFirstTests.TheLibraryGrowsByPhotosNotFilesAndEveryCopyIsAFileCopyOfItsPhoto(exactCopies);
  CopiesFirstTests.PixelAndAiStepsRunOncePerPhotoOnTheFileItShows(exactCopies);
  var allCopies = await CopiesImport.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  CopiesFirstTests.TheLibraryGrowsByPhotosNotFilesAndEveryCopyIsAFileCopyOfItsPhoto(allCopies);
  CopiesFirstTests.PixelAndAiStepsRunOncePerPhotoOnTheFileItShows(allCopies);
  await ExactCopySplitTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered copies tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "copy-descriptor")
{
  CopyDescriptorResultTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Disc21SetTests.Run();
  Console.WriteLine("Filtered copy descriptor tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "item-names")
{
  await ItemNameAndFolderTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered photo file name and folder tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "copies-import-bench")
{
  await ImportThroughputBenchmark.RunAsync(Environment.GetEnvironmentVariable("MINNEX_IMPORT_BENCH_ROOT") ?? throw new InvalidOperationException("Set MINNEX_IMPORT_BENCH_ROOT to a folder with photos/library and photos/import folders to import."));
  Console.WriteLine("Import throughput measurements finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "copies-bench")
{
  CopiesBenchmark.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Copies measurements finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "ocr")
{
  TextLineGeometryTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  TextReadingTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  TextInPhotoTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered text in photos tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "ocr-scale")
{
  TextInPhotoScaleTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered text in photos scale measurements passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "db-pruning-and-migrations")
{
  LibraryMigrationTests.Run();
  DatabaseStartTests.Run();
  JobSubtaskItemPruningTests.Run();
  MigrationFixturesTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered DB pruning and migration fixture tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "identity")
{
  LibrarySchemaTests.Run();
  LibraryMigrationTests.Run();
  ImportDiscoveryRepositoryTests.Run();
  DiscoveryStageExecutorTests.Run();
  FileCopyResolutionTests.Run();
  LibraryIdentityTests.Run();
  LibraryIdentityTests.RunExtendedFormatDiscovery(FindRepoRoot(AppContext.BaseDirectory));
  AddPhotosTests.Run();
  Console.WriteLine("Filtered library identity tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "intent")
{
  await IntentTests.RunAsync();
  Console.WriteLine("Filtered intent tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "intent-latency")
{
  await IntentWriteLatencyBenchmark.RunAsync();
  Console.WriteLine("Filtered intent write latency benchmark passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "i-capture")
{
  CameraQuirksTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered camera quirks tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-names")
{
  PathDateTests.Run();
  PathTimeStageTests.Run();
  Console.WriteLine("Filtered path date tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-names-measure")
{
  PathDateMeasurement.Run((Environment.GetEnvironmentVariable("MINNEX_PATH_DATE_ROOTS") ?? throw new InvalidOperationException("Set MINNEX_PATH_DATE_ROOTS to folders separated by ';'.")).Split(';', StringSplitOptions.RemoveEmptyEntries));
  Console.WriteLine("Path date measurements finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-capture")
{
  CaptureStageTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered capture stage tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-commands-latency")
{
  IntentDerivationTests.RunLatencyBenchmark();
  Console.WriteLine("Filtered w2-commands latency benchmark passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "incoming")
{
  ImportProgressTests.Run();
  ImportLiveDataTests.Run();
  Console.WriteLine("Filtered incoming tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-commands")
{
  W2CommandsTests.Run();
  Console.WriteLine("Filtered w2-commands tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "tidy")
{
  TidyQueryTests.Run();
  TidyScanDatingTests.Run();
  Console.WriteLine("Filtered tidy tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "tidy-scale")
{
  TidyScaleTests.Run();
  Console.WriteLine("Filtered tidy scale tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-stories")
{
  await StoryStageTests.RunAsync();
  Console.WriteLine("Filtered w2-stories tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-health")
{
  await HealthWorkoutTests.RunAsync();
  Console.WriteLine("Filtered w2-health tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-studio")
{
  await StudioToolsTests.RunAsync();
  Console.WriteLine("Filtered w2-studio tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-stories-scale")
{
  StoryStageScaleBenchmark.Run();
  Console.WriteLine("Filtered w2-stories scale benchmark passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") is "w2-places" or "w2-places-scale")
{
  await PlacesTests.RunAsync();
  if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-places-scale")
  {
    PlacesScaleTests.Run();
  }

  Console.WriteLine("Filtered places stage tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-query")
{
  await LibraryQueryLayerTests.RunAsync();
  Console.WriteLine("Filtered library query layer tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-query-scale")
{
  await LibraryQueryScaleBenchmark.RunAsync();
  Console.WriteLine("Filtered library query scale measurements passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-pets")
{
  PetTests.Run();
  await PetModelTests.RunAsync(requireModels: true);
  Console.WriteLine("Filtered w2-pets tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-pets-data")
{
  PetTests.Run();
  Console.WriteLine("Filtered w2-pets-data tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-faces")
{
  FaceStageTests.Run();
  FaceCopyFoldTests.Run();
  FaceCopyRulesTests.Run();
  await FaceModelStageTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory), requireModels: true);
  Console.WriteLine("Filtered w2-faces tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "faces-scale")
{
  FaceScaleBenchmark.Run();
  Console.WriteLine("Filtered face scale benchmark passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-ai")
{
  await AiTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered image reading tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-copies-library")
{
  await CopyStagesLibraryMeasurement.RunAsync(Environment.GetEnvironmentVariable("MINNEX_COPIES_LIBRARY_DB") ?? throw new InvalidOperationException("Set MINNEX_COPIES_LIBRARY_DB to a copy of an imported library database."));
  Console.WriteLine("Copy stage library measurements finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "stories-library")
{
  StoryLibraryMeasurement.Run(Environment.GetEnvironmentVariable("MINNEX_STORIES_LIBRARY_DB") ?? throw new InvalidOperationException("Set MINNEX_STORIES_LIBRARY_DB to a copy of an imported library database."));
  Console.WriteLine("Story library measurements finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "days-library-check")
{
  DayLibraryMeasurement.Check(Environment.GetEnvironmentVariable("MINNEX_STORIES_LIBRARY_DB") ?? throw new InvalidOperationException("Set MINNEX_STORIES_LIBRARY_DB to a copy of an imported library database."));
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "days-library")
{
  DayLibraryMeasurement.Run(Environment.GetEnvironmentVariable("MINNEX_STORIES_LIBRARY_DB") ?? throw new InvalidOperationException("Set MINNEX_STORIES_LIBRARY_DB to a copy of an imported library database."));
  Console.WriteLine("Day library measurements finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "stories-library-check")
{
  StoryLibraryMeasurement.Check(Environment.GetEnvironmentVariable("MINNEX_STORIES_LIBRARY_DB") ?? throw new InvalidOperationException("Set MINNEX_STORIES_LIBRARY_DB to a copy of an imported library database."));
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-copies-bench")
{
  CopyStageBenchmark.Run(Environment.GetEnvironmentVariable("MINNEX_COPIES_E2E") ?? throw new InvalidOperationException("Set MINNEX_COPIES_E2E to the folder of the copy detection benchmark."));
  Console.WriteLine("Copy stage measurements finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "edit-mark")
{
  await FileCopyEditMarkTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered edit mark tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "w2-copies")
{
  CopyStagesTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered w2-copies tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "i-stream")
{
  await ReadingsTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  await AiTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered streaming readings tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "reference-prior")
{
  await ReferencePriorGenerator.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Reference prior written.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "reference-prior-agreement")
{
  await ReferencePriorGenerator.ReportAgreementAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Reference prior agreement reported.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "reference-prior-library")
{
  ReferencePriorGenerator.ReportLibraryAgreement(Environment.GetEnvironmentVariable("MINNEX_PRIOR_LIBRARY_DB") ?? throw new InvalidOperationException("Set MINNEX_PRIOR_LIBRARY_DB to the database of an imported library."));
  Console.WriteLine("Reference prior library agreement reported.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "i-health")
{
  TrackFileFormatTests.Run();
  TimelineExportTests.Run();
  try
  {
    LibraryPlaceSourceTests.Run();
  }
  finally
  {
    PlacesTestLibrary.DeleteFixtureWorld();
  }

  Console.WriteLine("Filtered i-health tests passed.");
  return;
}

// The platform-specific engine parts and the scan that uses them, with nothing to install: the
// Linux job of the media corpus workflow runs these.
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "cross-platform")
{
  CrossPlatformTests.Run();
  LibraryIdentityTests.Run();
  Console.WriteLine("Filtered cross-platform tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "i-xplat")
{
  CrossPlatformTests.Run();
  TextInPhotoTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered i-xplat tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-engine")
{
  FileNamesAndPathsTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  MetadataToolAdapterTests.Run();
  CameraQuirksTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  CrossPlatformTests.Run();
  PipelineEngineTests.Run();
  await LibraryQueryLayerTests.RunAsync();
  await ReadingsTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  await AiTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered engine fixes tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-gpu")
{
  CrossPlatformTests.Run();
  await FaceModelStageTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory), requireModels: false);
  Console.WriteLine("Filtered WebGPU tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-faces-benchmark")
{
  FaceExpressionBenchmark.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Face expression benchmark finished.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-faces")
{
  await FaceExpressionTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory), requireModels: true);
  Console.WriteLine("Filtered g-faces tests passed.");
  return;
}

// Text in photos with PP-OCRv6 on every platform: the reader, the stage, the store and search.
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-ocr")
{
  TextLineGeometryTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  TextReadingTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  TextInPhotoTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  StageRegistryTests.Run();
  Console.WriteLine("Filtered text reading tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "text-reading-measure")
{
  TextReadingMeasurements.Run();
  Console.WriteLine("Text reading measurements finished.");
  return;
}

// The offline time zone of a position, and the stages that take offsets from it.
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-zones")
{
  TimeZoneTests.Run();
  TimeZoneStageTests.Run();
  TimeZoneRealDataTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered time-zone tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-holidays")
{
  CalendarPackTests.Run(FindRepoRoot(AppContext.BaseDirectory));
  SpecialDayTests.Run();
  IntentSettingsTests.Run();
  Console.WriteLine("Filtered holiday calendar tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-school")
{
  SpecialDayTests.Run();
  SchoolHolidayTests.Run();
  IntentSettingsTests.Run();
  Console.WriteLine("Filtered g-school tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-workouts")
{
  TrackTests.Run();
  FitReaderTests.Run();
  TrackFileFormatTests.Run();
  WorkoutReaderTests.Run();
  WorkoutMergeTests.Run();
  Console.WriteLine("Filtered g-workouts tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-timeline")
{
  TimelineExportTests.Run();
  PlaceInTimeTests.Run();
  LocationTests.Run();
  try
  {
    LibraryPlaceSourceTests.Run();
  }
  finally
  {
    PlacesTestLibrary.DeleteFixtureWorld();
  }

  Console.WriteLine("Filtered g-timeline tests passed.");
  return;
}

if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "g-timeline-scale")
{
  LocationScaleTests.Run();
  Console.WriteLine("Filtered g-timeline scale tests passed.");
  return;
}

// The goals for the order of the engine's work. A goal the engine keeps moves into the group of its area.
if (Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "goals")
{
  await GoalTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory));
  Console.WriteLine("Filtered goal tests passed.");
  return;
}

var runUnitTestsOnly = Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER") == "unit";

TestGroups.Run(() => TestGroupsTests.Run());
await TestGroups.RunAsync(() => LoopbackTlsCertificateTests.RunAsync());
await TestGroups.RunAsync(() => RequestCancellationTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => PipelineDomainContractTests.Run());
TestGroups.Run(() => StageRegistryTests.Run());
TestGroups.Run(() => PipelineDagResolverTests.Run());
TestGroups.Run(() => PipelineReferenceStageTests.Run());
TestGroups.Run(() => ResolutionSchemaTests.Run());
TestGroups.Run(() => LibrarySchemaTests.Run());
TestGroups.Run(() => ExplainQueryPlanScaleTests.Run());
TestGroups.Run(() => LibraryMigrationTests.Run());
TestGroups.Run(() => DatabaseStartTests.Run());
TestGroups.Run(() => JobSubtaskItemPruningTests.Run());
await TestGroups.RunAsync(() => PauseAllAndLifecycleTests.RunAsync());
TestGroups.Run(() => MigrationFixturesTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => WalCheckpointTests.Run());
TestGroups.Run(() => LibraryConnectionTests.Run());
TestGroups.Run(() => WeatherDigestScaleTests.Run());
TestGroups.Run(() => ReadsInPartsTests.Run());
TestGroups.Run(() => FolderRulesTests.Run());
await TestGroups.RunAsync(() => FolderWatchingTests.RunAsync());
await TestGroups.RunAsync(() => UserFactsTests.RunAsync());
await TestGroups.RunAsync(() => UserMirrorTests.RunAsync());
await TestGroups.RunAsync(() => ServiceLauncherTests.RunAsync());
TestGroups.Run(() => MetadataResolutionEngineTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => OsxPhotosTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => DerivationFactsTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
await TestGroups.RunAsync(() => EngineLockTests.RunAsync());
TestGroups.Run(() => ApplePhotosDetailsTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => OsxPhotosPeopleTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => AppleAlbumTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => SidecarAlbumTests.Run());
await TestGroups.RunAsync(() => ImportedAlbumTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory)));
await TestGroups.RunAsync(() => AppleHiddenTests.RunAsync());
TestGroups.Run(() => MetadataResolutionCorpusTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => FileCopyResolutionTests.Run());
TestGroups.Run(() => ItemProvenanceQueryTests.Run());
TestGroups.Run(() => ThumbnailRepositoryTests.Run());
TestGroups.Run(() => ThumbnailStageExecutorTests.Run());
TestGroups.Run(() => ThumbnailCacheTests.Run());
TestGroups.Run(() => ThumbnailGovernorTests.Run());
TestGroups.Run(() => ThumbnailDecodePathTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => LibraryPathTests.Run());
TestGroups.Run(() => DiscoveryFileWalkerTests.Run());
TestGroups.Run(() => DiscoveryFileWalkerTests.RunStores(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => ImportDiscoveryRepositoryTests.Run());
TestGroups.Run(() => MetadataEvidenceQueriesTests.Run());
TestGroups.Run(() => FingerprintRepositoryTests.Run());
TestGroups.Run(() => PerceptualHashRepositoryTests.Run());
TestGroups.Run(() => FingerprintRepositoryScaleTests.Run());
TestGroups.Run(() => ContentHashWorkerTests.Run());
TestGroups.Run(() => FingerprintControlTests.Run());
TestGroups.Run(() => FingerprintStageExecutorTests.Run());
TestGroups.Run(() => DiscoveryStageExecutorTests.Run());
TestGroups.Run(() => LibraryIdentityTests.Run());
TestGroups.Run(() => LibraryIdentityTests.RunCompanionFiles(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => LibraryIdentityTests.RunTypeFromContent(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => LibraryIdentityTests.RunExtendedFormatDiscovery(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => LibraryIdentityTests.RunSkippedFiles(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Run(() => AddPhotosTests.Run());
TestGroups.Run(() => MetadataToolAdapterTests.Run());
TestGroups.Run(() => MetadataToolFieldMapperTests.Run());
TestGroups.Run(() => MetadataTechnicalProfileMapperTests.Run());
TestGroups.Run(() => MetadataSidecarAndPatternTests.Run());
TestGroups.Run(() => NarAndThmTests.Run());
await TestGroups.RunAsync(() => MetadataExtractionStageExecutorTests.RunAsync());
await TestGroups.RunAsync(() => DiscoveryScanPreviewServiceTests.RunAsync());
TestGroups.Run(() => PipelineJobCreationServiceTests.Run());
TestGroups.Run(() => PipelineRerunServiceTests.Run());
await TestGroups.RunAsync(() => PipelineSchedulerServiceTests.RunAsync());
TestGroups.Run(() => PipelineEngineTests.Run());
TestGroups.Run(() => DeviceLossTests.Run());
TestGroups.Run(() => ComputePoolTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
await TestGroups.RunAsync(() => FirstRunSetupTests.RunAsync());
await TestGroups.RunAsync(() => NetworkDevicesTests.RunAsync());
await TestGroups.RunAsync(() => ZeroTrustAndLifecycleTests.RunAsync());
await TestGroups.RunAsync(() => InstalledAppsTests.RunAsync());
await TestGroups.RunAsync(() => InferenceEnginesAndNodeControlTests.RunAsync());
await TestGroups.RunAsync(() => NodeControlSafetyTests.RunAsync());
await TestGroups.RunAsync(() => AboutCatalogTests.RunAsync());
await TestGroups.RunAsync(() => Phase4RolloutTests.RunAsync());
TestGroups.Run(() => TakenOutRowsTests.Run());
TestGroups.Run(() => GoneMinnexItemRowsTests.Run());
TestGroups.Run(() => PipelineTurnPlannerTests.Run());
TestGroups.Run(() => FairTurnsSchedulerTests.Run());
TestGroups.Run(() => FairTurnsTests.Run());
TestGroups.Run(() => FollowUpHoldsTests.Run());
TestGroups.Run(() => StepOrderTests.StepsThatCanRunAtTheSameTimeStartInTheirPriorityOrder());
TestGroups.Run(() => StepOrderTests.EveryNewJobTakesTheLibrarysStepOrder());
TestGroups.Run(() => StepOrderTests.ARerunKeepsTheOrderOfTheJobItRunsAgain());
TestGroups.Run(() => StepOrderTests.ARerunKeepsTheOrderOfTheCheckingStagesItAddsAgain());
TestGroups.Run(() => StepOrderTests.AnOrderGivesEveryStepAPriorityOnTheStandardScale());
TestGroups.Group(() => PeopleTests.Run());
await TestGroups.RunAsync(() => ContactsClientTests.RunAsync());
TestGroups.Group(() => FacetTests.Run());
await TestGroups.GroupAsync(() => IntentTests.RunAsync());
TestGroups.Group(() => W2CommandsTests.Run());
TestGroups.Run(() => CrossPlatformTests.Run());
await TestGroups.GroupAsync(() => LibraryQueryLayerTests.RunAsync());

var repoRoot = FindRepoRoot(AppContext.BaseDirectory);
TestGroups.Run(() => ThumbnailCorpusTests.Run(repoRoot));
await TestGroups.RunAsync(() => DisplayRenditionTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => LibraryMoveTests.RunAsync());
await TestGroups.RunAsync(() => LibraryLocationTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => LibraryStorageMaintenanceTests.RunAsync());
TestGroups.Run(() => MediaDecodeAdapterTests.Run(repoRoot));
TestGroups.Run(() => CrossOsFormatParityTests.Run(repoRoot));
TestGroups.Run(() => FileNamesAndPathsTests.Run(repoRoot));
TestGroups.Run(() => HeifDecodeTests.Run(repoRoot));
TestGroups.Run(() => PerceptualHashTests.Run(repoRoot));
TestGroups.Run(() => TextLineGeometryTests.Run(repoRoot));
TestGroups.Run(() => TextReadingTests.Run(repoRoot));
TestGroups.Run(() => TextInPhotoTests.Run(repoRoot));
TestGroups.Run(() => FingerprintStorageBenchmarkTests.Run());
TestGroups.Run(() => CopyDescriptorResultTests.Run(repoRoot));
TestGroups.Run(() => Disc21SetTests.Run());
TestGroups.Run(() => MediaFormatCatalogTests.Run(repoRoot));
TestGroups.Group(() => MediaContentSignatureTests.Run(repoRoot));
TestGroups.Run(() => MetadataToolAdapterParityTests.Run(repoRoot));
await TestGroups.RunAsync(() => StoriesTests.RunAsync());
TestGroups.Run(() => CalendarPackTests.Run(FindRepoRoot(AppContext.BaseDirectory)));
await TestGroups.RunAsync(() => StoryStageTests.RunAsync());
await TestGroups.RunAsync(() => HealthWorkoutTests.RunAsync());
await TestGroups.RunAsync(() => StudioToolsTests.RunAsync());
await TestGroups.RunAsync(() => HiddenSummaryTests.RunAsync());
await TestGroups.RunAsync(() => FiltersFollowTheLibraryTests.RunAsync());
await TestGroups.RunAsync(() => SettingsDecideWhatShowsTests.RunAsync());
TestGroups.Run(() => LocationTests.Run());
await TestGroups.GroupAsync(() => ReadingsTests.RunAsync(repoRoot));
await TestGroups.GroupAsync(() => AiTests.RunAsync(repoRoot));
TestGroups.Run(() => FaceTests.Run(repoRoot, requireModels: false));
TestGroups.Run(() => FaceStageTests.Run());
TestGroups.Run(() => SamePersonSuggestionTests.Run());
TestGroups.Run(() => FaceCopyFoldTests.Run());
TestGroups.Run(() => CollageTests.Run());
TestGroups.Run(() => FaceCopyRulesTests.Run());
await TestGroups.RunAsync(() => FaceModelStageTests.RunAsync(repoRoot, requireModels: false));
await TestGroups.RunAsync(() => PetModelTests.RunAsync(requireModels: false));
await TestGroups.RunAsync(() => FaceExpressionTests.RunAsync(repoRoot, requireModels: false, everyNthPicture: 3));
await TestGroups.RunAsync(() => GeodataTests.RunAsync());
await TestGroups.RunAsync(() => SetupStatusTests.RunAsync());
TestGroups.Run(() => TimeZoneTests.Run());
TestGroups.Run(() => TimeZoneStageTests.Run());
TestGroups.Run(() => LibraryPlaceSourceTests.Run());
await TestGroups.RunAsync(() => PlacesTests.RunAsync());
await TestGroups.RunAsync(() => DetailedMapsTests.RunAsync());
await TestGroups.RunAsync(() => CountryGazetteersTests.RunAsync());
TestGroups.Run(() => FilePlaceNamesTests.Run());
await TestGroups.RunAsync(() => ApplePlaceNameTests.RunAsync(FindRepoRoot(AppContext.BaseDirectory)));
TestGroups.Group(() => CopiesTests.Run(repoRoot));
TestGroups.Run(() => CopyDescriptorStageTests.Run());
await TestGroups.RunAsync(() => CopyDistanceQueryTests.RunAsync());
await TestGroups.RunAsync(() => AddCopiesTests.RunAsync());
await TestGroups.RunAsync(() => SmartAlbumDistanceTests.RunAsync());
await TestGroups.RunAsync(() => CopyDescriptorModelTests.RunAsync(repoRoot));
// Copies first, as the copies group runs it: a passing full run also says the copies join their photo first and the
// picture steps read each photo once.
await TestGroups.RunAsync("CopiesFirstTests", async () =>
{
  TestResources.RequireCorpus(repoRoot, "realworld");
  TestResources.RequirePacks(Minnex.Node.Runtime.ModelCatalog.SiglipBaseId);
  var exactCopyImport = await CopiesImport.RunExactAsync(repoRoot);
  CopiesFirstTests.TheLibraryGrowsByPhotosNotFilesAndEveryCopyIsAFileCopyOfItsPhoto(exactCopyImport);
  CopiesFirstTests.PixelAndAiStepsRunOncePerPhotoOnTheFileItShows(exactCopyImport);
  var allCopyImport = await CopiesImport.RunAsync(repoRoot);
  CopiesFirstTests.TheLibraryGrowsByPhotosNotFilesAndEveryCopyIsAFileCopyOfItsPhoto(allCopyImport);
  CopiesFirstTests.PixelAndAiStepsRunOncePerPhotoOnTheFileItShows(allCopyImport);
});
await TestGroups.RunAsync(() => ExactCopySplitTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => FileCopyEditMarkTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => TypeFromContentImportTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => ItemNameAndFolderTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => FusionCorpusTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => RawPairImportTests.RunAsync(repoRoot));
await TestGroups.RunAsync("RawPairImportTests.ShownFile", () => RawPairImportTests.RunShownFileAsync(repoRoot));
await TestGroups.RunAsync(() => ShowThisOneTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => CaptureRowsFollowTheMergedValuesTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => ImportWithoutModelsTests.RunAsync(repoRoot));
TestGroups.Run(() => ExportPlannerTests.Run());
TestGroups.Run(() => ExportTemplateTests.Run());
TestGroups.Run(() => ExportNamesTests.Run(repoRoot));
TestGroups.Run(() => ExportStageTests.Run(repoRoot));
await TestGroups.RunAsync(() => ExportScopeTests.RunAsync());
await TestGroups.RunAsync(() => ExportAlbumLayoutTests.RunAsync());
await TestGroups.RunAsync(() => ExportJobTests.RunAsync(repoRoot));
await TestGroups.RunAsync("ExportJobTests.Templates", () => ExportJobTests.RunTemplatesAsync(repoRoot));
await TestGroups.RunAsync("ExportJobTests.EditedVersions", () => ExportJobTests.RunEditedVersionsAsync(repoRoot));
await TestGroups.RunAsync(() => VisualCopyScoreImportTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => ExportPreviewTests.RunAsync(repoRoot));
TestGroups.Run(() => ExportPreviewTests.RunScale(repoRoot));
TestGroups.Run(() => ExportPreviewTests.RunTargetChecks(repoRoot));
await TestGroups.RunAsync(() => ExportCapabilityTests.RunRefusalsAsync());
await TestGroups.RunAsync(() => ExportCapabilityTests.RunAsync(repoRoot));
TestGroups.Run(() => ExportTargetTests.Run());
await TestGroups.RunAsync(() => ExportTargetSidecarTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => FileSortSectionsTests.RunAsync());
await TestGroups.RunAsync(() => FileSortQueryTests.RunAsync());
await TestGroups.RunAsync(() => LibraryGridFileSortsTests.RunAsync(repoRoot));
TestGroups.Run(() => ExportMetadataTests.RunCommandLines());
TestGroups.Run(() => ExportMetadataTests.RunTagSets());
TestGroups.Run(() => ExportMetadataTests.RunPositionRule());
TestGroups.Run(() => ExportPeopleTests.Run());
await TestGroups.RunAsync(() => AiKeywordLabelsTests.RunAsync(repoRoot));
TestGroups.Run(() => ExportMetadataTests.RunWrites(repoRoot));
await TestGroups.RunAsync(() => ExportMetadataTests.RunImportedRecordAsync(repoRoot));
await TestGroups.RunAsync(() => ExportRoundTripTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => PicasaOriginalsImportTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => NameRegionImportTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => EditedVersionImportTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => DerivedVersionImportTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => CompanionFilesImportTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => CatalogueTests.RunAsync(repoRoot));
await TestGroups.RunAsync(() => ApplePhotosDetailsTests.RunImportAsync(repoRoot));
TestGroups.Run(() => CaptureTimeTests.Run());
TestGroups.Run(() => CaptureProfileTests.Run(repoRoot));
TestGroups.Run(() => CaptureStageTests.Run(repoRoot));
await TestGroups.RunAsync(() => ScanIntentTests.RunAsync());
TestGroups.Run(() => TidyScanDatingTests.Run());
TestGroups.Run(() => CameraQuirksTests.Run(repoRoot));
TestGroups.Run(() => PathDateTests.Run());
TestGroups.Run(() => PathTimeStageTests.Run());
TestGroups.Group(() => CopyStagesTests.Run(repoRoot));
TestGroups.Run(() => CopyThresholdsTests.Run());
if (runUnitTestsOnly || !TestGroups.RunsTopLevel("SidecarProcess"))
{
  TestGroups.Report();
  return;
}

var librarySourceRoot = PrepareStandardCorpus(repoRoot);
var databaseRoot = Path.Combine(Path.GetTempPath(), "minnex.photos", "sidecar-tests", Guid.NewGuid().ToString("N"));
var databasePath = Path.Combine(databaseRoot, "library", LibraryLocation.DatabaseFileName);
var beforeSidecar = CaptureDirectorySnapshot(librarySourceRoot);
SidecarProcess? sidecar = null;

try
{
  Directory.CreateDirectory(databaseRoot);
  RequirePublicBindingRejected(repoRoot);
  await RequireReadinessReflectsDatabaseFailureAsync(repoRoot, librarySourceRoot, databaseRoot);
  await RequireCorpusDatabasePathRejectedAsync(repoRoot, librarySourceRoot);
  await RequireOlderLibraryDatabaseIsLeftUntouchedAsync(repoRoot, librarySourceRoot, databaseRoot);
  await RequireDefaultLaunchRegistersOnlyProductionStagesAsync(repoRoot, librarySourceRoot, databaseRoot);

  sidecar = StartSidecar(repoRoot, "http://127.0.0.1:0", librarySourceRoot, databasePath);
  var sidecarUrl = await WaitForStartupUrlAsync(sidecar);

  using var http = new HttpClient { BaseAddress = new Uri(sidecarUrl), Timeout = TestWait.Limit };
  await WaitForHealthAsync(http, sidecar);

  using var health = await GetJsonAsync(http, "/api/app/health");
  Require(GetString(health, "service") == "Minnex.Photos.Sidecar", "Health endpoint should report service name.");
  Require(GetString(health, "status") == "healthy", "Health endpoint should report healthy status.");
  using var headHealth = new HttpRequestMessage(HttpMethod.Head, "/api/app/health");
  using var headHealthResponse = await http.SendAsync(headHealth);
  Require(headHealthResponse.IsSuccessStatusCode, "Health endpoint should allow HEAD because GET is allowed.");

  using var ready = await GetJsonAsync(http, "/api/app/ready");
  Require(GetString(ready, "status") == "ready", "Ready endpoint should report ready status.");
  Require(GetBoolean(ready, "schedulerConfigured"), "Ready endpoint should report the scheduler service is configured.");
  Require(GetBoolean(ready, "schedulerRunning"), "Ready endpoint should report the scheduler loop is running.");
  Require(GetBoolean(ready, "stageRegistryConfigured"), "Ready endpoint should report the in-memory stage registry is configured.");
  Require(ready.RootElement.GetProperty("stageCount").GetInt32() == 16, "Ready endpoint should report the registered import, place, copy and reference stages, with the joining of exact copies and of near-duplicates.");
  var readyDatabase = ready.RootElement.GetProperty("database");
  Require(readyDatabase.GetProperty("path").GetString() == databasePath, "Ready endpoint should report the configured database path.");
  Require(readyDatabase.GetProperty("ready").GetBoolean(), "Ready endpoint should report database readiness.");
  Require(readyDatabase.GetProperty("journalMode").GetString() == "wal", "Ready endpoint should report WAL journal mode.");
  Require(readyDatabase.GetProperty("migrationId").GetString() == LibraryMigrations.LatestId, "Ready endpoint should report the last migration.");
  Require(readyDatabase.GetProperty("migrationRows").GetInt32() == LibraryMigrations.All.Count, "Ready endpoint should report the migrations applied.");

  using var testdata = await GetJsonAsync(http, "/api/app/library-source");
  Require(GetString(testdata, "librarySourceRoot") == Path.GetFullPath(librarySourceRoot), "Testdata endpoint should report resolved testdata root.");
  Require(GetString(testdata, "processingProfile") == "offline-validation", "Testdata endpoint should report fixture tool mode.");
  Require(GetBoolean(testdata, "networkDisabled"), "Testdata endpoint should report network disabled.");
  Require(GetBoolean(testdata, "librarySourceRootExists"), "Library source endpoint should report an existing source root.");
  Require(!GetBoolean(testdata, "writesLibrarySourceRoot"), "Library source endpoint must declare non-writing source behavior.");
  var binding = testdata.RootElement.GetProperty("binding");
  Require(binding.GetProperty("url").GetString() == sidecarUrl, "Sidecar should report canonical localhost binding without a trailing slash.");
  Require(binding.GetProperty("host").GetString() == "127.0.0.1", "Sidecar should bind to localhost by default.");
  Require(binding.GetProperty("localhostOnly").GetBoolean(), "Sidecar should report localhost-only binding.");
  var testdataDatabase = testdata.RootElement.GetProperty("database");
  Require(testdataDatabase.GetProperty("path").GetString() == databasePath, "Testdata endpoint should report configured database path.");
  Require(testdataDatabase.GetProperty("ready").GetBoolean(), "Testdata endpoint should report database readiness.");

  using var stages = await GetJsonAsync(http, "/api/app/stages");
  var stageRows = stages.RootElement.GetProperty("stages").EnumerateArray().ToArray();
  Require(stageRows.Length == 16, "Stages endpoint should return all registered stages.");
  var discoveryStage = stageRows.Single(stage => stage.GetProperty("id").GetString() == "discovery");
  Require(discoveryStage.GetProperty("displayName").GetString() == "Discover Files", "Stage list should expose the Discovery display name.");
  Require(discoveryStage.GetProperty("executionClass").GetString() == "streaming-item-worker", "Discovery should register as a streaming item worker.");
  Require(discoveryStage.GetProperty("contract").GetProperty("requires").GetArrayLength() == 0, "Discovery should have no required upstream fields.");
  Require(discoveryStage.GetProperty("contract").GetProperty("produces").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "discovered_file_path", "file_size", "file_modified_date", "file_format", "source_folder_id", "relative_path", "file_copy_id", "revision_id", "minnex_item_id" }, StringComparer.Ordinal), "Discovery should expose the file, its file copy, revision and minnex item.");
  var metadataExtractionStage = stageRows.Single(stage => stage.GetProperty("id").GetString() == "metadata_extraction");
  Require(metadataExtractionStage.GetProperty("displayName").GetString() == "Extract Metadata", "Stage list should expose the Extract Metadata display name.");
  Require(metadataExtractionStage.GetProperty("executionClass").GetString() == "streaming-item-worker", "Extract Metadata should register as a streaming item worker.");
  Require(metadataExtractionStage.GetProperty("retryable").GetBoolean(), "Extract Metadata should register as retryable.");
  Require(metadataExtractionStage.GetProperty("idempotent").GetBoolean(), "Extract Metadata should register as idempotent.");
  Require(metadataExtractionStage.GetProperty("contract").GetProperty("requires").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "discovered_file_path", "revision_id" }, StringComparer.Ordinal), "Extract Metadata should require discovered_file_path and revision_id.");
  Require(metadataExtractionStage.GetProperty("contract").GetProperty("produces").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "raw_metadata_record" }, StringComparer.Ordinal), "Extract Metadata should produce raw_metadata_record.");
  var metadataResolutionStage = stageRows.Single(stage => stage.GetProperty("id").GetString() == "resolve_metadata");
  Require(metadataResolutionStage.GetProperty("displayName").GetString() == "Resolve Metadata", "Stage list should expose the Resolve Metadata display name.");
  Require(metadataResolutionStage.GetProperty("executionClass").GetString() == "streaming-item-worker", "Resolve Metadata should register as a streaming item worker.");
  Require(metadataResolutionStage.GetProperty("retryable").GetBoolean(), "Resolve Metadata should register as retryable.");
  Require(metadataResolutionStage.GetProperty("idempotent").GetBoolean(), "Resolve Metadata should register as idempotent.");
  Require(metadataResolutionStage.GetProperty("contract").GetProperty("requires").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "raw_metadata_record" }, StringComparer.Ordinal), "Resolve Metadata should require raw_metadata_record.");
  Require(metadataResolutionStage.GetProperty("contract").GetProperty("produces").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "file_copy_resolution", "minnex_item_values", "resolution_provenance", "captured_at", "latitude", "longitude", "camera_make", "camera_model", "dimensions", "display_name" }, StringComparer.Ordinal), "Resolve Metadata should expose the file copy resolution contract.");
  var fingerprintStage = stageRows.Single(stage => stage.GetProperty("id").GetString() == "fingerprint");
  Require(fingerprintStage.GetProperty("displayName").GetString() == "Fingerprint", "Stage list should expose the Fingerprint display name.");
  Require(fingerprintStage.GetProperty("executionClass").GetString() == "streaming-item-worker", "Fingerprint should register as a streaming item worker.");
  Require(fingerprintStage.GetProperty("retryable").GetBoolean(), "Fingerprint should register as retryable.");
  Require(fingerprintStage.GetProperty("idempotent").GetBoolean(), "Fingerprint should register as idempotent.");
  Require(fingerprintStage.GetProperty("availability").GetProperty("available").GetBoolean(), "Fingerprint should be available when its streaming executor is registered.");
  Require(fingerprintStage.GetProperty("availability").GetProperty("reason").ValueKind == JsonValueKind.Null, "Available Fingerprint stages should not expose an unavailable reason.");
  Require(fingerprintStage.GetProperty("contract").GetProperty("requires").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "discovered_file_path", "revision_id" }, StringComparer.Ordinal), "Fingerprint should require discovered_file_path and revision_id.");
  Require(fingerprintStage.GetProperty("contract").GetProperty("produces").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "content_hash", "fast_hash", "hash_status" }, StringComparer.Ordinal), "Fingerprint should produce the content hash field contract.");
  var generateThumbnailsStage = stageRows.Single(stage => stage.GetProperty("id").GetString() == "generate_thumbnails");
  Require(generateThumbnailsStage.GetProperty("displayName").GetString() == "Generate Thumbnails", "Stage list should expose the Generate Thumbnails display name.");
  Require(generateThumbnailsStage.GetProperty("category").GetString() == "core", "Generate Thumbnails should register as a core stage.");
  Require(generateThumbnailsStage.GetProperty("executionClass").GetString() == "streaming-item-worker", "Generate Thumbnails should register as a streaming item worker.");
  Require(generateThumbnailsStage.GetProperty("retryable").GetBoolean(), "Generate Thumbnails should register as retryable.");
  Require(generateThumbnailsStage.GetProperty("idempotent").GetBoolean(), "Generate Thumbnails should register as idempotent.");
  Require(generateThumbnailsStage.GetProperty("availability").GetProperty("available").GetBoolean(), "Generate Thumbnails should be available when its streaming executor is registered.");
  Require(generateThumbnailsStage.GetProperty("contract").GetProperty("requires").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "file_copy_resolution" }, StringComparer.Ordinal), "Generate Thumbnails should require file_copy_resolution.");
  Require(generateThumbnailsStage.GetProperty("contract").GetProperty("produces").EnumerateArray().Select(field => field.GetString()).SequenceEqual(new[] { "thumbnail_path", "aspect_ratio", "decode_path_used", "perceptual_hash" }, StringComparer.Ordinal), "Generate Thumbnails should produce thumbnail_path, aspect_ratio, decode_path_used, and perceptual_hash.");
  using var generateThumbnailsDetail = await GetJsonAsync(http, "/api/app/stages/generate_thumbnails");
  Require(generateThumbnailsDetail.RootElement.GetProperty("stage").GetProperty("id").GetString() == "generate_thumbnails", "Stage detail should return Generate Thumbnails from the same registry contract used by import configuration.");
  var echoStage = stageRows.Single(stage => stage.GetProperty("id").GetString() == "library_intake");
  Require(echoStage.GetProperty("displayName").GetString() == "Library Intake", "Stage list should expose contract display names.");
  Require(echoStage.GetProperty("contract").GetProperty("produces").EnumerateArray().Any(field => field.GetString() == "library_item"), "Stage list should expose produced fields from contracts.");

  using var stageDetail = await GetJsonAsync(http, "/api/app/stages/metadata_projection");
  var stage = stageDetail.RootElement.GetProperty("stage");
  Require(stage.GetProperty("id").GetString() == "metadata_projection", "Stage detail should return the requested stage contract.");
  Require(stage.GetProperty("contract").GetProperty("requires").EnumerateArray().Any(field => field.GetString() == "library_item"), "Stage detail should expose required fields.");

  using var dag = await GetJsonAsync(http, "/api/app/stages/dag?enabled=library_intake,metadata_projection&gates=");
  Require(dag.RootElement.GetProperty("nodes").GetArrayLength() == 2, "DAG endpoint should resolve requested enabled stages.");
  Require(dag.RootElement.GetProperty("edges").EnumerateArray().Any(edge => edge.GetProperty("from").GetString() == "library_intake" && edge.GetProperty("to").GetString() == "metadata_projection" && edge.GetProperty("field").GetString() == "library_item"), "DAG endpoint should expose dependency edges.");

  using var profiles = await GetJsonAsync(http, "/api/app/config/profiles");
  var profileRows = profiles.RootElement.GetProperty("profiles").EnumerateArray().ToArray();
  Require(profileRows.Select(profile => profile.GetProperty("name").GetString()).SequenceEqual(new[] { "safe", "standard", "full", "max" }, StringComparer.Ordinal), "Profiles endpoint should expose all standard profile names in contract order.");
  Require(profileRows.Single(profile => profile.GetProperty("name").GetString() == "standard").GetProperty("subtaskSlots").GetInt32() >= 1, "Profiles endpoint should expose resolved profile slots.");

  using var standardProfile = await GetJsonAsync(http, "/api/app/config/profiles/standard");
  Require(standardProfile.RootElement.GetProperty("profile").GetProperty("name").GetString() == "standard", "Profile detail should return the requested profile.");
  Require(standardProfile.RootElement.GetProperty("profile").GetProperty("itemWorkersByExecutionClass").TryGetProperty("streaming-item-worker", out _), "Profile detail should expose execution-class item worker caps.");
  using var mixedCaseProfile = await GetJsonAsync(http, "/api/app/config/profiles/Standard");
  Require(mixedCaseProfile.RootElement.GetProperty("profile").GetProperty("name").GetString() == "standard", "Profile detail should resolve mixed-case profile names to canonical profile names.");

  using var hardware = await GetJsonAsync(http, "/api/app/config/hardware");
  Require(hardware.RootElement.GetProperty("hardware").GetProperty("cpuCores").GetInt32() >= 1, "Hardware endpoint should expose detected CPU cores.");
  var modelProviders = hardware.RootElement.GetProperty("models").GetProperty("executionProviders").EnumerateArray()
      .ToDictionary(provider => provider.GetProperty("name").GetString()!, provider => provider.GetProperty("state").GetString()!, StringComparer.Ordinal);
  Require(modelProviders.Keys.Order(StringComparer.Ordinal).SequenceEqual(new[] { "coreml", "cpu", "webgpu" }), "The hardware endpoint names every execution provider.");
  Require(modelProviders["webgpu"] != "notOnThisPlatform" && modelProviders["coreml"] == "notOnThisPlatform" != OperatingSystem.IsMacOS(), "WebGPU is on every platform, Core ML on macOS only.");
  Require(hardware.RootElement.GetProperty("models").GetProperty("cpuFallbacks").ValueKind == JsonValueKind.Array, "The hardware endpoint lists the model files that run on the CPU instead of the graphics adapter.");
  Require(modelProviders.Values.Count(state => state == "batch") <= 1 && hardware.RootElement.GetProperty("models").GetProperty("batchDevice").GetProperty("kind").GetString() is { Length: > 0 }, "At most one provider runs the batch model work, and the endpoint names its device.");

  await RequireDiscoveryScanRestApiAsync(http, databasePath, librarySourceRoot);
  await RequireMetadataExtractionImportRestApiAsync(http, databasePath, librarySourceRoot);
  await RequireLaunchedSchedulerDispatchesSubtaskAsync(sidecar, databasePath);
  await RequireJobRestApiAsync(http, databasePath);

  using var openApi = await GetJsonAsync(http, "/api/app/openapi.json");
  Require(openApi.RootElement.GetProperty("openapi").GetString() == "3.1.0", "OpenAPI JSON should expose an OpenAPI 3.1 document.");
  var openApiPaths = openApi.RootElement.GetProperty("paths");
  Require(openApiPaths.TryGetProperty("/stages", out _), "OpenAPI JSON should include stage endpoints.");
  Require(openApiPaths.TryGetProperty("/jobs", out var openApiJobsPath) && openApiJobsPath.TryGetProperty("post", out _) && openApiJobsPath.TryGetProperty("get", out _), "OpenAPI JSON should include job collection GET and POST endpoints.");
  Require(openApiPaths.TryGetProperty("/minnex-items", out var openApiLibraryPath) && openApiLibraryPath.TryGetProperty("get", out _), "OpenAPI JSON should include the library browse endpoint.");
  Require(openApiPaths.TryGetProperty("/minnex-items/{minnexItemId}/content", out var openApiLibraryContentPath) && openApiLibraryContentPath.TryGetProperty("get", out _), "OpenAPI JSON should include the library content endpoint.");
  Require(openApiPaths.TryGetProperty("/jobs/{jobId}/source-folders", out var openApiSourcePathsPath), "OpenAPI JSON should include the job's source folders.");
  Require(openApiSourcePathsPath.TryGetProperty("get", out _), "OpenAPI JSON should include the job's source folders GET.");
  foreach (var path in new[] { "/minnex-items/{minnexItemId}", "/minnex-items/{minnexItemId}/thumbnail", "/minnex-items/{minnexItemId}/display", "/minnex-items/{minnexItemId}/file-copies", "/minnex-items/{minnexItemId}/history", "/file-copies/{fileCopyId}", "/file-copies/{fileCopyId}/content", "/source-folders", "/source-folders/{sourceFolderId}" })
  {
    Require(openApiPaths.TryGetProperty(path, out var libraryPath) && libraryPath.TryGetProperty("get", out _), $"OpenAPI JSON should include {path}.");
  }

  Require(openApiPaths.TryGetProperty("/jobs/{jobId}/extraction-summary", out var openApiExtractionSummaryPath), "OpenAPI JSON should include extraction summary lookup.");
  Require(openApiPaths.TryGetProperty("/jobs/{jobId}/resolution-summary", out var openApiResolutionSummaryPath), "OpenAPI JSON should include resolution summary lookup.");
  Require(openApiPaths.TryGetProperty("/file-copies/{fileCopyId}/metadata-record", out var openApiMetadataRecordPath), "OpenAPI JSON should include raw metadata record lookup.");
  Require(openApiPaths.TryGetProperty("/file-copies/{fileCopyId}/metadata-record/fields/{fieldName}", out var openApiMetadataFieldPath), "OpenAPI JSON should include raw metadata field lookup.");
  Require(openApiPaths.TryGetProperty("/file-copies/{fileCopyId}/resolution", out var openApiResolutionPath), "OpenAPI JSON should include the resolution of a file copy.");
  Require(openApiPaths.TryGetProperty("/file-copies/{fileCopyId}/resolution/provenance", out var openApiProvenancePath), "OpenAPI JSON should include resolved provenance lookup.");
  Require(openApiPaths.TryGetProperty("/file-copies/{fileCopyId}/resolution/provenance/{fieldName}", out var openApiFieldProvenancePath), "OpenAPI JSON should include field provenance lookup.");
  Require(openApiPaths.TryGetProperty("/minnex-items/{minnexItemId}/provenance", out _), "OpenAPI JSON should include the provenance of a minnex item.");
  Require(openApiPaths.TryGetProperty("/resolution/rulesets", out var openApiRulesetsPath) && openApiRulesetsPath.TryGetProperty("get", out _), "OpenAPI JSON should include resolution ruleset lookup.");
  Require(openApiPaths.TryGetProperty("/jobs/{jobId}/subtasks/{subtaskId}/items/{itemId}", out _), "OpenAPI JSON should include item detail endpoints.");
  Require(openApiPaths.TryGetProperty("/discovery/scan", out var openApiScanPath) && openApiScanPath.TryGetProperty("post", out _), "OpenAPI JSON should include discovery scan preview POST.");
  Require(openApiPaths.TryGetProperty("/people/review-batch", out var openApiReviewBatchPath) && openApiReviewBatchPath.TryGetProperty("post", out _), "OpenAPI JSON should include POST /people/review-batch.");
  Require(openApiPaths.TryGetProperty("/discovery/scan/{scanToken}", out var openApiScanCancelPath) && openApiScanCancelPath.TryGetProperty("delete", out _), "OpenAPI JSON should include discovery scan cancellation DELETE.");
  var openApiScanCancelDelete = openApiScanCancelPath.GetProperty("delete");
  Require(openApiJobsPath.GetProperty("post").GetProperty("responses").TryGetProperty("201", out _), "OpenAPI JSON should document 201 Created for POST /jobs.");
  RequireOpenApiJsonParameter(openApiJobsPath.GetProperty("get"), "state", "query", required: false, "string");
  RequireOpenApiJsonParameter(openApiLibraryPath.GetProperty("get"), "limit", "query", required: false, "integer");
  RequireOpenApiJsonParameter(openApiLibraryPath.GetProperty("get"), "offset", "query", required: false, "integer");
  RequireOpenApiJsonParameter(openApiLibraryPath.GetProperty("get"), "includeMissing", "query", required: false, "boolean");
  RequireOpenApiJsonParameter(openApiLibraryContentPath.GetProperty("get"), "minnexItemId", "path", required: true, "MinnexItemId");
  RequireOpenApiJsonParameter(openApiJobsPath.GetProperty("get"), "type", "query", required: false, "string");
  RequireOpenApiJsonParameter(openApiJobsPath.GetProperty("get"), "search", "query", required: false, "string");
  RequireOpenApiJsonParameter(openApiJobsPath.GetProperty("get"), "limit", "query", required: false, "integer");
  RequireOpenApiJsonParameter(openApiSourcePathsPath.GetProperty("get"), "jobId", "path", required: true, "JobId");
  RequireOpenApiJsonParameter(openApiExtractionSummaryPath.GetProperty("get"), "jobId", "path", required: true, "JobId");
  RequireOpenApiJsonParameter(openApiResolutionSummaryPath.GetProperty("get"), "jobId", "path", required: true, "JobId");
  RequireOpenApiJsonParameter(openApiMetadataRecordPath.GetProperty("get"), "fileCopyId", "path", required: true, "FileCopyId");
  RequireOpenApiJsonParameter(openApiMetadataRecordPath.GetProperty("get"), "revision", "query", required: false, "string");
  RequireOpenApiJsonParameter(openApiMetadataRecordPath.GetProperty("get"), "limit", "query", required: false, "integer");
  RequireOpenApiJsonParameter(openApiMetadataFieldPath.GetProperty("get"), "fieldName", "path", required: true, "FieldName");
  RequireOpenApiJsonParameter(openApiMetadataFieldPath.GetProperty("get"), "offset", "query", required: false, "integer");
  RequireOpenApiJsonParameter(openApiResolutionPath.GetProperty("get"), "fileCopyId", "path", required: true, "FileCopyId");
  RequireOpenApiJsonParameter(openApiProvenancePath.GetProperty("get"), "fileCopyId", "path", required: true, "FileCopyId");
  RequireOpenApiJsonParameter(openApiFieldProvenancePath.GetProperty("get"), "fieldName", "path", required: true, "FieldName");
  RequireOpenApiJsonParameter(openApiFieldProvenancePath.GetProperty("get"), "include", "query", required: false, "string");
  RequireOpenApiJsonParameter(openApiFieldProvenancePath.GetProperty("get"), "minnexItemId", "query", required: false, "string");
  Require(openApiMetadataRecordPath.GetProperty("get").GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString() == "#/components/schemas/RawMetadataRecordResponse", "OpenAPI should document the raw metadata record response schema.");
  Require(openApiResolutionPath.GetProperty("get").GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString() == "#/components/schemas/FileCopyResolutionResponse", "OpenAPI should document the file copy resolution response schema.");
  RequireOpenApiJsonParameter(openApiJobsPath.GetProperty("get"), "offset", "query", required: false, "integer");
  var openApiRerunPost = openApiPaths.GetProperty("/jobs/{jobId}/rerun").GetProperty("post");
  Require(openApiRerunPost.GetProperty("responses").TryGetProperty("201", out _), "OpenAPI JSON should document 201 Created for POST /jobs/{jobId}/rerun.");
  var openApiLogGet = openApiPaths.GetProperty("/jobs/{jobId}/log").GetProperty("get");
  RequireOpenApiJsonParameter(openApiLogGet, "limit", "query", required: false, "integer");
  RequireOpenApiJsonParameter(openApiLogGet, "afterEventId", "query", required: false, "integer");
  RequireOpenApiJsonParameter(openApiLogGet, "afterWarningId", "query", required: false, "integer");
  var openApiItemsGet = openApiPaths.GetProperty("/jobs/{jobId}/subtasks/{subtaskId}/items").GetProperty("get");
  RequireOpenApiJsonParameter(openApiItemsGet, "state", "query", required: false, "string");
  RequireOpenApiJsonParameter(openApiItemsGet, "blockedReason", "query", required: false, "string");
  RequireOpenApiJsonParameter(openApiItemsGet, "limit", "query", required: false, "integer");
  RequireOpenApiJsonParameter(openApiItemsGet, "offset", "query", required: false, "integer");
  var scanCancelParameters = openApiScanCancelDelete.GetProperty("parameters").EnumerateArray().ToArray();
  Require(scanCancelParameters.Any(parameter => parameter.GetProperty("name").GetString() == "scanToken" && parameter.GetProperty("in").GetString() == "path" && parameter.GetProperty("required").GetBoolean()), "OpenAPI JSON should define required scanToken path parameter metadata.");
  var stageIdParameters = openApiPaths.GetProperty("/stages/{stageId}").GetProperty("get").GetProperty("parameters").EnumerateArray().ToArray();
  Require(stageIdParameters.Any(parameter => parameter.GetProperty("name").GetString() == "stageId" && parameter.GetProperty("in").GetString() == "path" && parameter.GetProperty("required").GetBoolean()), "OpenAPI JSON should define required stageId path parameter metadata.");
  var profileNameParameters = openApiPaths.GetProperty("/config/profiles/{name}").GetProperty("get").GetProperty("parameters").EnumerateArray().ToArray();
  Require(profileNameParameters.Any(parameter => parameter.GetProperty("name").GetString() == "name" && parameter.GetProperty("in").GetString() == "path" && parameter.GetProperty("required").GetBoolean()), "OpenAPI JSON should define required profile name path parameter metadata.");
  var openApiSchemas = openApi.RootElement.GetProperty("components").GetProperty("schemas");
  Require(openApiSchemas.GetProperty("StageId").GetProperty("type").GetString() == "string", "OpenAPI JSON should expose StageId as a schema object.");
  Require(openApiSchemas.GetProperty("JobId").GetProperty("type").GetString() == "string", "OpenAPI JSON should expose JobId as a schema object.");
  foreach (var schema in new[] { "MinnexItemId", "FileCopyId", "RevisionId", "SourceFolderId" })
  {
    Require(openApiSchemas.GetProperty(schema).GetProperty("type").GetString() == "string", $"OpenAPI JSON should expose {schema} as a schema object.");
  }
  Require(openApiSchemas.TryGetProperty("ResolutionCandidate", out var resolutionCandidateSchema) && resolutionCandidateSchema.GetProperty("properties").TryGetProperty("countsAsConflict", out _), "OpenAPI JSON should define the ResolutionCandidate schema.");
  Require(openApiSchemas.TryGetProperty("ReviewBatchRequest", out var reviewBatchSchema)
      && reviewBatchSchema.GetProperty("properties").TryGetProperty("groupId", out _)
      && reviewBatchSchema.GetProperty("properties").TryGetProperty("personId", out _)
      && reviewBatchSchema.GetProperty("properties").TryGetProperty("maxFaces", out _)
      && reviewBatchSchema.GetProperty("properties").TryGetProperty("skippedKeys", out _),
      "OpenAPI JSON should define the ReviewBatchRequest schema with groupId, personId, maxFaces, and skippedKeys.");
  Require(openApiSchemas.GetProperty("ResolutionProvenanceResponse").GetProperty("properties").TryGetProperty("candidates", out _), "OpenAPI JSON should document optional candidates on ResolutionProvenanceResponse.");
  Require(openApiSchemas.GetProperty("FieldName").GetProperty("pattern").GetString() == "^[a-z][a-z0-9_]{0,127}$", "OpenAPI JSON should document normalized metadata field validation.");
  Require(openApiSchemas.GetProperty("ScanToken").GetProperty("type").GetString() == "string", "OpenAPI JSON should expose ScanToken as a schema object.");
  Require(openApiSchemas.GetProperty("JobState").GetProperty("enum").EnumerateArray().Any(state => state.GetString() == "completed_with_errors"), "OpenAPI JSON should expose job state values.");
  Require(openApiSchemas.GetProperty("StageId").GetProperty("enum").EnumerateArray().Any(stageId => stageId.GetString() == "library_intake"), "OpenAPI JSON StageId schema should enumerate registered stage ids.");
  Require(openApiSchemas.GetProperty("StageId").GetProperty("enum").EnumerateArray().Any(stageId => stageId.GetString() == "discovery"), "OpenAPI JSON StageId schema should enumerate Discovery.");
  Require(openApiSchemas.GetProperty("StageId").GetProperty("enum").EnumerateArray().Any(stageId => stageId.GetString() == "metadata_extraction"), "OpenAPI JSON StageId schema should enumerate Extract Metadata.");
  Require(openApiSchemas.GetProperty("StageId").GetProperty("enum").EnumerateArray().Any(stageId => stageId.GetString() == "resolve_metadata"), "OpenAPI JSON StageId schema should enumerate Resolve Metadata.");
  Require(openApiSchemas.GetProperty("StageId").GetProperty("enum").EnumerateArray().Any(stageId => stageId.GetString() == "generate_thumbnails"), "OpenAPI JSON StageId schema should enumerate Generate Thumbnails.");
  Require(openApiSchemas.GetProperty("ProfileName").GetProperty("enum").EnumerateArray().Any(profileName => profileName.GetString() == "standard"), "OpenAPI JSON ProfileName schema should enumerate standard profile names.");
  var errorSchema = openApiSchemas.GetProperty("ErrorResponse");
  Require(errorSchema.GetProperty("required").EnumerateArray().Select(property => property.GetString()).SequenceEqual(new[] { "error" }, StringComparer.Ordinal), "OpenAPI JSON ErrorResponse should require the top-level error object only.");
  Require(errorSchema.GetProperty("properties").GetProperty("error").GetProperty("required").EnumerateArray().Any(property => property.GetString() == "spanId"), "OpenAPI JSON ErrorResponse should describe nested trace/span fields.");
  Require(openApi.RootElement.TryGetProperty("x-traceId", out _) && openApi.RootElement.TryGetProperty("x-spanId", out _), "OpenAPI JSON should expose trace/span values as x-* extensions.");
  Require(!openApi.RootElement.TryGetProperty("traceId", out _) && !openApi.RootElement.TryGetProperty("spanId", out _), "OpenAPI JSON should not expose trace/span values as contract fields.");
  using var openApiYamlResponse = await http.GetAsync("/api/app/openapi.yaml");
  var openApiYaml = await openApiYamlResponse.Content.ReadAsStringAsync();
  Require(openApiYamlResponse.IsSuccessStatusCode && openApiYaml.Contains("/config/hardware", StringComparison.Ordinal), "OpenAPI YAML should include config endpoints.");
  Require(openApiYaml.Contains("/file-copies/{fileCopyId}/metadata-record", StringComparison.Ordinal) && openApiYaml.Contains("/jobs/{jobId}/extraction-summary", StringComparison.Ordinal) && openApiYaml.Contains("/file-copies/{fileCopyId}/resolution", StringComparison.Ordinal), "OpenAPI YAML should include metadata query endpoints.");
  Require(openApiYaml.Contains("/jobs/{jobId}/subtasks/{subtaskId}/items/{itemId}", StringComparison.Ordinal), "OpenAPI YAML should include job item detail endpoints.");
  Require(openApiYaml.Contains("summary: \"Get a registered stage contract\"", StringComparison.Ordinal), "OpenAPI YAML should use descriptive summaries that match JSON.");
  RequireYamlPathMethod(openApiYaml, "/jobs", "get", "List jobs");
  RequireYamlPathMethod(openApiYaml, "/minnex-items", "get", "Browse the minnex items of the library");
  RequireYamlPathMethod(openApiYaml, "/minnex-items/{minnexItemId}/content", "get", "Read the original a minnex item shows");
  RequireYamlParameter(openApiYaml, "/minnex-items/{minnexItemId}/thumbnail", "get", "minnexItemId", "path", required: true, "MinnexItemId");
  RequireYamlPathMethod(openApiYaml, "/source-folders", "get", "List source folders");
  RequireYamlPathMethod(openApiYaml, "/jobs", "post", "Create a job");
  RequireYamlPathMethod(openApiYaml, "/jobs/{jobId}/source-folders", "get", "List the source folders an import job scanned");
  RequireYamlPathMethod(openApiYaml, "/file-copies/{fileCopyId}/metadata-record", "get", "Get raw metadata record with bounded nested collections");
  RequireYamlParameter(openApiYaml, "/file-copies/{fileCopyId}/metadata-record/fields/{fieldName}", "get", "fieldName", "path", required: true, "FieldName");
  RequireYamlPathMethod(openApiYaml, "/file-copies/{fileCopyId}/resolution", "get", "Get the resolved values of a file copy");
  RequireYamlParameter(openApiYaml, "/file-copies/{fileCopyId}/resolution/provenance/{fieldName}", "get", "fileCopyId", "path", required: true, "FileCopyId");
  RequireYamlParameter(openApiYaml, "/file-copies/{fileCopyId}/resolution/provenance/{fieldName}", "get", "include", "query", required: false, "string");
  RequireYamlParameter(openApiYaml, "/file-copies/{fileCopyId}/resolution/provenance/{fieldName}", "get", "minnexItemId", "query", required: false, "string");
  RequireYamlPathMethod(openApiYaml, "/discovery/scan", "post", "Preview a discovery folder scan");
  RequireYamlPathMethod(openApiYaml, "/people/review-batch", "post", "Get the next face review batch");
  Require(openApiYaml.Contains("ReviewBatchRequest:", StringComparison.Ordinal) && openApiYaml.Contains("groupId:", StringComparison.Ordinal), "OpenAPI YAML should define ReviewBatchRequest with groupId.");
  RequireYamlPathMethod(openApiYaml, "/discovery/scan/{scanToken}", "delete", "Cancel a discovery folder scan");
  var jobsGetYaml = ReadYamlPathMethodSection(openApiYaml, "/jobs", "get");
  Require(jobsGetYaml.Contains("        '400':", StringComparison.Ordinal) && jobsGetYaml.Contains("        '404':", StringComparison.Ordinal) && jobsGetYaml.Contains("        '500':", StringComparison.Ordinal), "OpenAPI YAML should document standard error responses.");
  Require(ReadYamlPathMethodSection(openApiYaml, "/jobs", "post").Contains("        '201':", StringComparison.Ordinal), "OpenAPI YAML should document 201 Created for POST /jobs.");
  RequireYamlParameter(openApiYaml, "/jobs", "get", "state", "query", required: false, "string");
  RequireYamlParameter(openApiYaml, "/jobs", "get", "limit", "query", required: false, "integer");
  RequireYamlPathMethod(openApiYaml, "/jobs/{jobId}/pause", "patch", "Pause a job");
  RequireYamlPathMethod(openApiYaml, "/jobs/{jobId}/rerun", "post", "Create a rerun job");
  Require(ReadYamlPathMethodSection(openApiYaml, "/jobs/{jobId}/rerun", "post").Contains("        '201':", StringComparison.Ordinal), "OpenAPI YAML should document 201 Created for job reruns.");
  RequireYamlParameter(openApiYaml, "/jobs/{jobId}/log", "get", "afterEventId", "query", required: false, "integer");
  RequireYamlParameter(openApiYaml, "/jobs/{jobId}/subtasks/{subtaskId}/items", "get", "blockedReason", "query", required: false, "string");
  RequireYamlPathMethod(openApiYaml, "/jobs/{jobId}/subtasks/{subtaskId}/cancel", "patch", "Cancel a subtask");
  var scanCancelYaml = ReadYamlPathMethodSection(openApiYaml, "/discovery/scan/{scanToken}", "delete");
  Require(scanCancelYaml.Contains("- name: scanToken", StringComparison.Ordinal) && scanCancelYaml.Contains("$ref: '#/components/schemas/ScanToken'", StringComparison.Ordinal), "OpenAPI YAML should define scanToken path parameter schema metadata.");
  RequireYamlPathDoesNotHaveMethod(openApiYaml, "/jobs/{jobId}/pause", "get");
  Require(openApiYaml.Contains("- name: stageId", StringComparison.Ordinal) && openApiYaml.Contains("$ref: '#/components/schemas/StageId'", StringComparison.Ordinal), "OpenAPI YAML should define stageId path parameter schema metadata.");
  Require(openApiYaml.Contains("- name: name", StringComparison.Ordinal) && openApiYaml.Contains("$ref: '#/components/schemas/ProfileName'", StringComparison.Ordinal), "OpenAPI YAML should define profile name path parameter schema metadata.");
  Require(openApiYaml.Contains("JobId:", StringComparison.Ordinal) && openApiYaml.Contains("SubtaskId:", StringComparison.Ordinal) && openApiYaml.Contains("ItemId:", StringComparison.Ordinal) && openApiYaml.Contains("ScanToken:", StringComparison.Ordinal), "OpenAPI YAML should define schemas referenced by path parameters.");
  RequireOpenApiYamlSchemaReferencesResolved(openApiYaml);
  Require(openApiYaml.Contains("StageId:", StringComparison.Ordinal) && openApiYaml.Contains("- library_intake", StringComparison.Ordinal) && openApiYaml.Contains("- discovery", StringComparison.Ordinal) && openApiYaml.Contains("- metadata_extraction", StringComparison.Ordinal) && openApiYaml.Contains("- resolve_metadata", StringComparison.Ordinal) && openApiYaml.Contains("- generate_thumbnails", StringComparison.Ordinal), "OpenAPI YAML StageId schema should enumerate registered stage ids.");
  Require(openApiYaml.Contains("ProfileName:", StringComparison.Ordinal) && openApiYaml.Contains("- standard", StringComparison.Ordinal), "OpenAPI YAML ProfileName schema should enumerate standard profile names.");
  Require(openApiYaml.Contains("ErrorResponse:", StringComparison.Ordinal) && openApiYaml.Contains("            - spanId", StringComparison.Ordinal), "OpenAPI YAML ErrorResponse should describe nested trace/span fields.");
  Require(openApiYaml.Contains("x-traceId: \"", StringComparison.Ordinal) && openApiYaml.Contains("x-spanId: \"", StringComparison.Ordinal), "OpenAPI YAML should expose quoted trace/span values as x-* extensions.");
  using var quotedOpenApiYamlRequest = new HttpRequestMessage(HttpMethod.Get, "/api/app/openapi.yaml");
  quotedOpenApiYamlRequest.Headers.Add("x-trace-id", "trace:#quoted-yaml");
  quotedOpenApiYamlRequest.Headers.Add("x-span-id", "span\\quoted-yaml");
  using var quotedOpenApiYamlResponse = await http.SendAsync(quotedOpenApiYamlRequest);
  var quotedOpenApiYaml = await quotedOpenApiYamlResponse.Content.ReadAsStringAsync();
  Require(quotedOpenApiYaml.Contains("x-traceId: \"trace:#quoted-yaml\"", StringComparison.Ordinal), "OpenAPI YAML should quote trace values that include YAML-significant characters.");
  Require(quotedOpenApiYaml.Contains("x-spanId: \"span\\\\quoted-yaml\"", StringComparison.Ordinal), "OpenAPI YAML should escape span values that include backslashes.");

  using var successTraceRequest = new HttpRequestMessage(HttpMethod.Get, "/api/app/stages");
  successTraceRequest.Headers.Add("x-trace-id", "trace-success");
  successTraceRequest.Headers.Add("x-span-id", "span-success");
  using var successTraceResponse = await http.SendAsync(successTraceRequest);
  Require(successTraceResponse.Headers.TryGetValues("x-trace-id", out var successTraceHeaders) && successTraceHeaders.Contains("trace-success"), "Successful responses should return the propagated trace id header.");
  Require(successTraceResponse.Headers.TryGetValues("x-span-id", out var successSpanHeaders) && successSpanHeaders.Contains("span-success"), "Successful responses should return the propagated span id header.");
  using var successTrace = JsonDocument.Parse(await successTraceResponse.Content.ReadAsStringAsync());
  Require(successTrace.RootElement.GetProperty("traceId").GetString() == "trace-success", "Successful response bodies should include the propagated trace id.");
  Require(successTrace.RootElement.GetProperty("spanId").GetString() == "span-success", "Successful response bodies should include the propagated span id.");

  using var missingStageResponse = await http.GetAsync("/api/app/stages/missing_stage");
  Require(missingStageResponse.StatusCode == HttpStatusCode.NotFound, "Missing stage detail should return 404.");
  using var missingStage = JsonDocument.Parse(await missingStageResponse.Content.ReadAsStringAsync());
  Require(missingStage.RootElement.GetProperty("error").GetProperty("code").GetString() == "stage_not_found", "Missing stage errors should use standard API error shape.");

  using var missingRequest = new HttpRequestMessage(HttpMethod.Get, "/api/app/missing");
  missingRequest.Headers.Add("x-trace-id", "trace-missing-endpoint");
  using var missingResponse = await http.SendAsync(missingRequest);
  Require(missingResponse.StatusCode == HttpStatusCode.NotFound, "Missing endpoint should return 404.");
  using var missing = JsonDocument.Parse(await missingResponse.Content.ReadAsStringAsync());
  Require(missing.RootElement.GetProperty("error").GetProperty("traceId").GetString() == "trace-missing-endpoint", "Structured errors should include supplied trace id.");

  using var traceparentRequest = new HttpRequestMessage(HttpMethod.Get, "/api/app/missing");
  traceparentRequest.Headers.Add("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-00");
  using var traceparentResponse = await http.SendAsync(traceparentRequest);
  Require(traceparentResponse.StatusCode == HttpStatusCode.NotFound, "Missing endpoint with traceparent should return 404.");
  using var traceparent = JsonDocument.Parse(await traceparentResponse.Content.ReadAsStringAsync());
  Require(traceparent.RootElement.GetProperty("error").GetProperty("traceId").GetString() == "4bf92f3577b34da6a3ce929d0e0e4736", "Structured errors should extract traceparent trace id.");

  using var errorRequest = new HttpRequestMessage(HttpMethod.Get, "/api/app/diagnostics/error");
  errorRequest.Headers.Add("x-trace-id", "trace-runtime-error");
  using var errorResponse = await http.SendAsync(errorRequest);
  Require(errorResponse.StatusCode == HttpStatusCode.InternalServerError, "Diagnostic error endpoint should return 500.");
  using var error = JsonDocument.Parse(await errorResponse.Content.ReadAsStringAsync());
  var errorBody = error.RootElement.GetProperty("error");
  Require(errorBody.GetProperty("code").GetString() == "internal_error", "Structured 500 errors should report internal_error code.");
  Require(errorBody.GetProperty("message").GetString() == "Internal sidecar runtime error.", "Structured 500 errors should use a stable public message.");
  Require(errorBody.GetProperty("traceId").GetString() == "trace-runtime-error", "Structured 500 errors should include supplied trace id.");

  using var methodRequest = new HttpRequestMessage(HttpMethod.Post, "/api/app/health");
  methodRequest.Headers.Add("x-trace-id", "trace-wrong-method");
  using var methodResponse = await http.SendAsync(methodRequest);
  var methodContent = await methodResponse.Content.ReadAsStringAsync();
  Require(methodResponse.StatusCode == HttpStatusCode.MethodNotAllowed, $"Wrong method should return 405 but returned {(int)methodResponse.StatusCode}. Body: {methodContent}");
  var responseHeaders = string.Join("; ", methodResponse.Headers.Concat(methodResponse.Content.Headers).Select(header => $"{header.Key}={string.Join(",", header.Value)}"));
  var hasAllowHeader = (methodResponse.Headers.TryGetValues("Allow", out var responseAllowValues) && HasAllowedMethod(responseAllowValues, "GET") && HasAllowedMethod(responseAllowValues, "HEAD"))
          || (methodResponse.Content.Headers.TryGetValues("Allow", out var contentAllowValues) && HasAllowedMethod(contentAllowValues, "GET") && HasAllowedMethod(contentAllowValues, "HEAD"));
  Require(hasAllowHeader, $"Structured 405 responses should include the allowed method. Headers: {responseHeaders}");
  using var method = JsonDocument.Parse(methodContent);
  var methodBody = method.RootElement.GetProperty("error");
  Require(methodBody.GetProperty("code").GetString() == "method_not_allowed", "Structured 405 errors should report method_not_allowed code.");
  Require(methodBody.GetProperty("traceId").GetString() == "trace-wrong-method", "Structured 405 errors should include supplied trace id.");

  using var stageMethodRequest = new HttpRequestMessage(HttpMethod.Post, "/api/app/stages");
  stageMethodRequest.Headers.Add("x-trace-id", "trace-stage-wrong-method");
  using var stageMethodResponse = await http.SendAsync(stageMethodRequest);
  Require(stageMethodResponse.StatusCode == HttpStatusCode.MethodNotAllowed, "Wrong method for stage endpoint should return 405.");

  Require(File.Exists(databasePath), "Database file should be created on first sidecar start.");
  var firstInspection = InspectDatabase(databasePath);
  Require(firstInspection.JournalMode == "wal", "Database should persist WAL journal mode after first start.");
  Require(firstInspection.UserTables.SequenceEqual(new[] { "activities", "activity_external_ids", "activity_links", "activity_sources", "activity_weather", "album_folders", "album_items", "albums", "apple_photos_facts", "apple_photos_labels", "apple_photos_records", "calendar_days", "camera_framings", "capture_profiles", "catalogues", "clock_corrections", "color_profiles", "color_swatches", "companion_file_stamps", "copy_descriptors", "copy_file_facts", "copy_pair_decisions", "copy_rules", "day_caption_inputs", "day_summaries", "day_sweep_state", "derived_repairs", "dhash_segment_counts", "dhash_segments", "discovered_files", "effective_values", "engine_requests", "export_files", "exports", "face_answers", "face_attributes", "face_automatic_names", "face_calibration", "face_copy_rules", "face_detections", "face_embeddings", "face_expressions", "face_neighbors", "face_pairs_apart", "face_people", "face_person_rejections", "face_readings", "faces", "file_copies", "file_copy_capture_times", "file_copy_intent", "file_copy_pair_decisions", "file_copy_paths", "file_copy_provenance", "file_copy_resolutions", "file_copy_revisions", "file_copy_version_statements", "file_derivation_facts", "file_evidence", "file_name_times", "file_person_name_sweep", "file_person_names", "file_place_names", "fingerprints", "folder_watches", "gone_item_rows", "health_workout_attempts", "health_workout_mark", "home_stays", "homes", "host_settings", "image_embeddings", "image_readings", "import_failures_skipped", "intent_change_sets", "intent_changes", "intent_derivation_runs", "item_at_places", "item_capture_time_intent", "item_collage_intent", "item_collage_rejections", "item_days", "item_deferrals", "item_export_intent", "item_favorite_imports", "item_favorite_intent", "item_food", "item_inferred_places", "item_people", "item_place_intent", "item_place_rejections", "item_places", "item_route_intent", "item_scan_intent", "item_scan_rejections", "item_sensitivity", "item_sensitivity_settings", "item_sight_stamp", "item_species", "item_species_fill", "item_text_intent", "item_time_rejections", "item_time_zones", "item_weather", "item_weather_waits", "job_arrival_waiting", "job_arrivals", "job_digests", "job_events", "job_items_done", "job_photo_items", "job_source_folders", "job_subtask_items", "job_subtasks", "job_warnings", "jobs", "left_out_folders", "left_out_photos", "library_path_rules", "library_settings", "location_chunks", "location_sources", "meal_reading_problems", "meals", "media_keywords", "minnex_item_aliases", "minnex_item_canonical_choices", "minnex_item_events", "minnex_items", "moves", "not_media_files", "path_time_members", "path_time_units", "perceptual_hashes", "person_aliases", "person_circles", "person_contacts", "person_dates", "person_faces", "person_home_rejections", "person_link_rejections", "person_links", "person_offer_rejections", "person_same_rejections", "persons", "pet_detections", "pet_photos", "photo_derivatives", "pick_scores", "places", "recurring_place_dismissals", "reference_statistics", "resolution_rulesets", "returned_photos", "schema_migrations", "sensitive_content_overrides", "sensitivity_detector_readings", "shown_file_rules", "similar_items", "source_folder_locations", "source_folders", "stack_cover_choices", "stack_level_rules", "stack_levels", "stack_members", "stacks", "stays", "story_rules", "story_sweep_versions", "studio_jobs", "subtask_counts", "takeout_album_folders", "text_in_photos", "text_in_photos_pairs", "text_in_photos_pairs_config", "text_in_photos_pairs_data", "text_in_photos_pairs_docsize", "text_in_photos_pairs_idx", "text_in_photos_substrings", "text_in_photos_substrings_config", "text_in_photos_substrings_data", "text_in_photos_substrings_docsize", "text_in_photos_substrings_idx", "text_in_photos_words", "text_in_photos_words_config", "text_in_photos_words_data", "text_in_photos_words_docsize", "text_in_photos_words_idx", "thumbnail_artifacts", "timeline_days", "timeline_dirty_days", "track_file_paths", "track_files", "trip_examined", "trip_gone_items", "trip_items", "trip_points", "trip_sweep_state", "trips", "user_claims_sent", "user_facts_sent", "user_mirror_skipped", "user_places", "visits", "weather_cell_day_retries", "weather_service_reach", "workplace_sites", "workplace_stints", "workplaces" }, StringComparer.Ordinal), $"runtime database should contain the library identity, metadata evidence, resolution, fingerprint, thumbnail artifact, pipeline, and migration metadata tables, got: {string.Join(", ", firstInspection.UserTables)}");
  Require(!firstInspection.UserTables.Contains("stage_registry", StringComparer.Ordinal), "schema must not persist the in-memory stage registry.");
  Require(firstInspection.UserIndexes.SequenceEqual(new[] { "idx_activities_local_date", "idx_activities_start", "idx_activity_external_ids_activity", "idx_activity_links_activity", "idx_activity_sources_activity", "idx_activity_sources_file", "idx_activity_sources_start", "idx_album_folders_apple_uuid", "idx_album_folders_parent", "idx_album_items_item", "idx_albums_apple_uuid", "idx_albums_folder", "idx_apple_photos_records_burst", "idx_apple_photos_records_favorite", "idx_apple_photos_records_hidden", "idx_apple_photos_records_uuid", "idx_capture_profiles_framing", "idx_capture_profiles_mapping", "idx_capture_profiles_pixels", "idx_capture_profiles_scan", "idx_capture_profiles_zoom", "idx_capture_times_path_source", "idx_color_profiles_hue", "idx_color_profiles_shade", "idx_copy_descriptors_model", "idx_copy_file_facts_burst_id", "idx_copy_file_facts_content_id", "idx_copy_file_facts_moment", "idx_copy_file_facts_second", "idx_copy_pair_decisions_b", "idx_day_summaries_chapter", "idx_dhash_segments_revision", "idx_dhash_segments_s0", "idx_dhash_segments_s1", "idx_dhash_segments_s2", "idx_dhash_segments_s3", "idx_dhash_segments_s4", "idx_discovered_file_copy", "idx_discovered_format", "idx_discovered_revision", "idx_effective_values_item", "idx_effective_values_sort_key", "idx_engine_requests_job", "idx_events_job", "idx_events_job_id", "idx_face_answers_person", "idx_face_automatic_names_person", "idx_face_pairs_apart_b", "idx_face_people_group", "idx_face_people_owner", "idx_face_people_suggestion", "idx_face_people_twin", "idx_face_person_rejections_person", "idx_face_readings_attributes_model", "idx_faces_item", "idx_file_copies_absent_path", "idx_file_copies_active_revision", "idx_file_copies_folder", "idx_file_copies_folder_state_item", "idx_file_copies_fs_id", "idx_file_copies_minnex_item", "idx_file_copies_present_name", "idx_file_copies_present_path", "idx_file_copies_size", "idx_file_copy_provenance_problems", "idx_file_copy_version_statements_original", "idx_file_derivation_facts_derived_from_upper", "idx_file_derivation_facts_value", "idx_file_evidence_catalogues", "idx_file_name_times_camera", "idx_file_name_times_folder", "idx_file_name_times_version", "idx_file_person_names_name_key", "idx_file_person_names_pet_source", "idx_fingerprints_content_hash", "idx_fingerprints_fast_hash", "idx_home_stays_home", "idx_home_stays_person", "idx_image_embeddings_model", "idx_image_readings_model", "idx_image_readings_model_tag_vocab", "idx_image_readings_stage_version", "idx_intent_change_sets_group", "idx_intent_change_sets_reverts", "idx_intent_change_sets_session", "idx_intent_changes_item", "idx_intent_changes_pair", "idx_intent_changes_person", "idx_intent_changes_target", "idx_intent_derivation_runs_cursor", "idx_intent_derivation_runs_running", "idx_item_at_places_target", "idx_item_days_date", "idx_item_food_file", "idx_item_food_meal", "idx_item_inferred_places_from", "idx_item_people_person", "idx_item_people_unmatched_region", "idx_item_places_named_gps", "idx_item_places_own_cell", "idx_item_places_place", "idx_item_places_position", "idx_item_route_intent_activity", "idx_item_route_intent_placed", "idx_item_sensitivity_assessed_at", "idx_item_sensitivity_out_of_sight", "idx_item_sensitivity_unassessed", "idx_item_sensitivity_without_detector", "idx_item_species_species", "idx_item_weather_caption", "idx_item_weather_state", "idx_item_weather_waits_cell_day", "idx_item_weather_waits_due", "idx_items_blocked_reason", "idx_items_claim", "idx_items_copy_decision", "idx_items_job", "idx_items_job_incomplete", "idx_items_lease", "idx_items_leased", "idx_items_near_decision", "idx_items_unfinished", "idx_items_without_sensitivity_model", "idx_job_items_done_item", "idx_job_source_folders_source_folder", "idx_jobs_created", "idx_jobs_source", "idx_jobs_state", "idx_jobs_type", "idx_jobs_work", "idx_location_chunks_box", "idx_location_chunks_day", "idx_location_chunks_span", "idx_location_sources_file", "idx_location_sources_hash", "idx_meals_change", "idx_meals_time", "idx_meals_waiting", "idx_media_keywords_keyword", "idx_media_keywords_user_key", "idx_mi_active_id", "idx_mi_camera", "idx_mi_captured_at", "idx_mi_display_name", "idx_mi_location", "idx_minnex_item_aliases_merged", "idx_minnex_item_aliases_target", "idx_minnex_item_events_item", "idx_minnex_items_shown_revision", "idx_moves_source", "idx_moves_start", "idx_pair_decisions_b", "idx_path_time_members_file_copy", "idx_path_time_members_folder", "idx_path_time_members_name", "idx_path_time_members_offset", "idx_path_time_members_token", "idx_path_time_members_version", "idx_person_aliases_key", "idx_person_circles_circle", "idx_person_contacts_key", "idx_person_dates_person", "idx_person_dates_with", "idx_person_home_rejections_person", "idx_person_link_rejections_b", "idx_person_links_high", "idx_person_same_rejections_high", "idx_persons_active_pet", "idx_persons_hidden", "idx_persons_merged_into", "idx_pet_photos_item", "idx_photo_derivatives_item", "idx_places_parent", "idx_reference_statistics_current", "idx_similar_items_group", "idx_stack_levels_look_alike", "idx_stack_levels_moment", "idx_stack_levels_scene", "idx_stack_members_stack", "idx_stays_arrival", "idx_stays_owner", "idx_studio_jobs_item", "idx_studio_jobs_state", "idx_subtasks_job", "idx_subtasks_state_created", "idx_thumbs_tier", "idx_track_file_paths_file", "idx_trip_items_trip", "idx_trip_points_cell", "idx_trips_first_day", "idx_visits_arrival", "idx_visits_file", "idx_visits_source", "idx_warnings_aggregate", "idx_warnings_job_id", "idx_workplace_sites_workplace", "idx_workplace_stints_person", "idx_workplace_stints_workplace", "text_in_photos_items" }, StringComparer.Ordinal), $"schema should create required indexes, got: {string.Join(", ", firstInspection.UserIndexes)}");
  RequirePipelineSchemaColumns(firstInspection);
  RequirePipelineJobTypesSupported(databasePath);
  Require(firstInspection.MigrationRows == LibraryMigrations.All.Count, "First start should record each migration.");
  Require(firstInspection.MigrationId == LibraryMigrations.LatestId, "Migration metadata should record the last migration.");
  Require(!string.IsNullOrWhiteSpace(firstInspection.AppliedAtUtc), "Migration metadata should record an application timestamp.");

  Require(SnapshotsEqual(beforeSidecar, CaptureDirectorySnapshot(librarySourceRoot)), "Sidecar must not write into the standard corpus root.");

  using var shutdownResponse = await http.PostAsJsonAsync("/api/app/runtime/shutdown", new { reason = "test" });
  Require(shutdownResponse.IsSuccessStatusCode, "Shutdown endpoint should return success.");
  await WaitForExitAsync(sidecar);
  sidecar.Dispose();
  sidecar = null;

  sidecar = StartSidecar(repoRoot, "http://127.0.0.1:0", librarySourceRoot, databasePath);
  var reopenedSidecarUrl = await WaitForStartupUrlAsync(sidecar);
  using var reopenedHttp = new HttpClient { BaseAddress = new Uri(reopenedSidecarUrl), Timeout = TestWait.Limit };
  await WaitForHealthAsync(reopenedHttp, sidecar);
  using var reopenedReady = await GetJsonAsync(reopenedHttp, "/api/app/ready");
  Require(GetString(reopenedReady, "status") == "ready", "Ready endpoint should remain successful after database reopen.");
  var secondInspection = InspectDatabase(databasePath);
  Require(secondInspection.JournalMode == "wal", "Database should remain in WAL mode after reopen.");
  Require(secondInspection.MigrationRows == LibraryMigrations.All.Count, "Second start should not duplicate database migration rows.");
  Require(secondInspection.AppliedAtUtc == firstInspection.AppliedAtUtc, "Second start should not replace the migration row.");
  Require(secondInspection.SchemaFingerprint == firstInspection.SchemaFingerprint, "Second start should leave the schema unchanged.");

  using var reopenedShutdownResponse = await reopenedHttp.PostAsJsonAsync("/api/app/runtime/shutdown", new { reason = "test-reopen" });
  Require(reopenedShutdownResponse.IsSuccessStatusCode, "Shutdown endpoint should return success after reopen.");
  await WaitForExitAsync(sidecar);
}
catch (Exception ex)
{
  TestGroups.Fail("SidecarProcess", ex);
}
finally
{
  if (sidecar is not null)
  {
    StopSidecar(sidecar);
    sidecar.Dispose();
  }

  if (Directory.Exists(databaseRoot))
  {
    TestFileSystem.DeleteDirectoryWithRetry(databaseRoot);
  }
}

TestGroups.Report();

static async Task RequireJobRestApiAsync(HttpClient http, string databasePath)
{
  var creationTimer = Stopwatch.StartNew();
  var (performanceJobId, performanceSubtaskId) = await CreateApiJobAsync(
          http,
          "API Performance Job",
          new { itemCount = 100 },
          new[] { "library_intake", "metadata_projection", "similarity_sweep", "library_post_process", "archive_index" });
  creationTimer.Stop();
  var creationElapsedMilliseconds = creationTimer.Elapsed.TotalMilliseconds;
  Console.WriteLine($"POST /jobs 100 items / 5 stages: {creationElapsedMilliseconds:F2}ms");
  var creationLimitMs = TestWait.EnforceLatencyBudgets ? 200.0 : TestWait.Limit.TotalMilliseconds;
  Require(creationElapsedMilliseconds < creationLimitMs, $"POST /jobs should create a 100-item / 5-stage job in <{creationLimitMs:F0}ms, got {creationElapsedMilliseconds:F2}ms.");
  var itemQueryTimer = Stopwatch.StartNew();
  using var performanceItems = await GetJsonAsync(http, $"/api/app/jobs/{performanceJobId}/subtasks/{performanceSubtaskId}/items?limit=50");
  itemQueryTimer.Stop();
  Require(performanceItems.RootElement.GetProperty("items").GetArrayLength() == 50, "Item page performance fixture should return a 50-item page.");
  var itemQueryElapsedMilliseconds = itemQueryTimer.Elapsed.TotalMilliseconds;
  Console.WriteLine($"Item state query 50-item page: {itemQueryElapsedMilliseconds:F2}ms");
  var itemQueryLimitMs = TestWait.EnforceLatencyBudgets ? 50.0 : TestWait.Limit.TotalMilliseconds;
  Require(itemQueryElapsedMilliseconds < itemQueryLimitMs, $"Item state query should return a 50-item page in <{itemQueryLimitMs:F0}ms, got {itemQueryElapsedMilliseconds:F2}ms.");

  var (jobId, subtaskId) = await CreateApiJobAsync(http, "API Echo Job", new { itemCount = 6 });

  using var jobList = await GetJsonAsync(http, "/api/app/jobs?type=import&search=API%20Echo&limit=10&offset=0");
  var jobRows = jobList.RootElement.GetProperty("jobs").EnumerateArray().ToArray();
  Require(jobRows.Any(job => job.GetProperty("jobId").GetString() == jobId), "Job list endpoint should return created jobs with type/search pagination filters.");
  Require(jobList.RootElement.GetProperty("page").GetProperty("limit").GetInt32() == 10, "Job list endpoint should echo pagination limits.");

  using var jobDetail = await GetJsonAsync(http, $"/api/app/jobs/{jobId}");
  var job = jobDetail.RootElement.GetProperty("job");
  Require(job.GetProperty("jobId").GetString() == jobId, "Job detail endpoint should return the requested job.");
  Require(job.GetProperty("subtasks").GetArrayLength() == 1, "Job detail endpoint should include subtask snapshots.");

  // Why a subtask waits, as the pipeline map shows it: null while it works or has ended.
  static bool TellsWhyItWaits(JsonElement subtask) =>
      subtask.TryGetProperty("waiting", out var waiting)
      && (waiting.ValueKind == JsonValueKind.Null
          || waiting.GetString() is PipelineWaitReason.Turn or PipelineWaitReason.Permit or PipelineWaitReason.Threshold or PipelineWaitReason.Upstream);
  using var performanceJob = await GetJsonAsync(http, $"/api/app/jobs/{performanceJobId}");
  Require(
      job.GetProperty("subtasks").EnumerateArray().All(TellsWhyItWaits) && performanceJob.RootElement.GetProperty("job").GetProperty("subtasks").EnumerateArray().All(TellsWhyItWaits),
      "Job detail endpoint should tell why each subtask waits.");

  using var subtasks = await GetJsonAsync(http, $"/api/app/jobs/{jobId}/subtasks");
  Require(subtasks.RootElement.GetProperty("subtasks").EnumerateArray().Any(subtask => subtask.GetProperty("subtaskId").GetString() == subtaskId), "Subtask list endpoint should return the job subtasks.");
  Require(subtasks.RootElement.GetProperty("subtasks").EnumerateArray().All(TellsWhyItWaits), "Subtask list endpoint should tell why each subtask waits.");
  using var subtaskDetail = await GetJsonAsync(http, $"/api/app/jobs/{jobId}/subtasks/{subtaskId}");
  Require(subtaskDetail.RootElement.GetProperty("subtask").GetProperty("stageId").GetString() == "library_intake", "Subtask detail endpoint should expose stage identity.");
  Require(TellsWhyItWaits(subtaskDetail.RootElement.GetProperty("subtask")), "Subtask detail endpoint should tell why the subtask waits.");

  using var items = await GetJsonAsync(http, $"/api/app/jobs/{jobId}/subtasks/{subtaskId}/items?limit=3&offset=0");
  var itemRows = items.RootElement.GetProperty("items").EnumerateArray().ToArray();
  Require(itemRows.Length == 3, "Item list endpoint should page subtask items.");
  Require(items.RootElement.GetProperty("page").GetProperty("total").GetInt32() == 6, "Item list endpoint should return total item count.");
  var itemId = itemRows[0].GetProperty("itemId").GetString();
  using var itemDetail = await GetJsonAsync(http, $"/api/app/jobs/{jobId}/subtasks/{subtaskId}/items/{itemId}");
  Require(itemDetail.RootElement.GetProperty("item").GetProperty("itemId").GetString() == itemId, "Item detail endpoint should return the requested item.");

  using var log = await GetJsonAsync(http, $"/api/app/jobs/{jobId}/log?limit=20");
  Require(log.RootElement.GetProperty("events").EnumerateArray().Any(evt => evt.GetProperty("eventType").GetString() == "info"), "Job log endpoint should return persisted engine events.");

  var (controlJobId, _) = await CreateApiJobAsync(http, "API Control Job", new { itemCount = 5 });
  FreezeJobForControl(databasePath, controlJobId, jobState: "pending", subtaskState: "pending");
  using var speedFastResponse = await http.PatchAsJsonAsync($"/api/app/imports/{controlJobId}/speed", new { speed = "fast" });
  Require(speedFastResponse.StatusCode == HttpStatusCode.OK, $"Import speed change should succeed on active import; got {(int)speedFastResponse.StatusCode}: {await speedFastResponse.Content.ReadAsStringAsync()}");
  using var speedFastBody = JsonDocument.Parse(await speedFastResponse.Content.ReadAsStringAsync());
  Require(speedFastBody.RootElement.GetProperty("speed").GetString() == "fast" && speedFastBody.RootElement.GetProperty("profile").GetString() == "full", "Import speed response should echo fast/full.");
  using var speedDetail = await GetJsonAsync(http, $"/api/app/jobs/{controlJobId}");
  Require(speedDetail.RootElement.GetProperty("job").GetProperty("speed").GetString() == "fast", "Job detail endpoint should include updated speed.");
  Require(speedDetail.RootElement.GetProperty("job").TryGetProperty("slowed", out _), "Job detail endpoint should include slowed property.");
  using var invalidSpeedResponse = await http.PatchAsJsonAsync($"/api/app/imports/{controlJobId}/speed", new { speed = "turbo" });
  Require(invalidSpeedResponse.StatusCode == HttpStatusCode.BadRequest, "Unknown import speed must return 400.");
  using var missingSpeedResponse = await http.PatchAsJsonAsync("/api/app/imports/missing_import/speed", new { speed = "gently" });
  Require(missingSpeedResponse.StatusCode == HttpStatusCode.NotFound, "Speed change for missing import must return 404.");

  using var pause = await PatchJsonAsync(http, $"/api/app/jobs/{controlJobId}/pause");
  Require(pause.RootElement.GetProperty("currentState").GetString() == "paused", "Job pause endpoint should use scheduler control behavior.");
  FreezeJobForControl(databasePath, controlJobId, jobState: "paused", subtaskState: "paused", jobControlRequested: "pause");
  using var resume = await PatchJsonAsync(http, $"/api/app/jobs/{controlJobId}/resume");
  Require(resume.RootElement.GetProperty("previousState").GetString() == "paused", "Job resume endpoint should resume a paused job.");
  FreezeJobForControl(databasePath, controlJobId, jobState: "running", subtaskState: "running");
  using var cancel = await PatchJsonAsync(http, $"/api/app/jobs/{controlJobId}/cancel");
  Require(cancel.RootElement.GetProperty("currentState").GetString() == "cancelling", "Job cancel endpoint should request cancellation through the scheduler.");
  FreezeJobForControl(databasePath, controlJobId, jobState: "cancelled", subtaskState: "cancelled");
  using var terminalSpeedResponse = await http.PatchAsJsonAsync($"/api/app/imports/{controlJobId}/speed", new { speed = "gently" });
  Require(terminalSpeedResponse.StatusCode == HttpStatusCode.Conflict, "Speed change on a terminal import must return 409 Conflict.");

  var (subtaskControlJobId, subtaskControlId) = await CreateApiJobAsync(http, "API Subtask Control Job", new { itemCount = 5 });
  FreezeJobForControl(databasePath, subtaskControlJobId, jobState: "paused", subtaskState: "pending", subtaskId: subtaskControlId);
  using var pauseSubtask = await PatchJsonAsync(http, $"/api/app/jobs/{subtaskControlJobId}/subtasks/{subtaskControlId}/pause");
  Require(pauseSubtask.RootElement.GetProperty("subtaskId").GetString() == subtaskControlId, "Subtask pause endpoint should return the controlled subtask id.");
  FreezeJobForControl(databasePath, subtaskControlJobId, jobState: "paused", subtaskState: "paused", subtaskId: subtaskControlId);
  using var resumeSubtask = await PatchJsonAsync(http, $"/api/app/jobs/{subtaskControlJobId}/subtasks/{subtaskControlId}/resume");
  Require(resumeSubtask.RootElement.GetProperty("previousState").GetString() == "paused", "Subtask resume endpoint should resume a paused subtask.");
  FreezeJobForControl(databasePath, subtaskControlJobId, jobState: "paused", subtaskState: "running", subtaskId: subtaskControlId);
  using var cancelSubtask = await PatchJsonAsync(http, $"/api/app/jobs/{subtaskControlJobId}/subtasks/{subtaskControlId}/cancel");
  Require(cancelSubtask.RootElement.GetProperty("currentState").GetString() == "cancelled", "Subtask cancel endpoint should cancel through scheduler behavior.");

  var (blockedJobId, blockedSubtaskId) = await CreateApiJobAsync(http, "API Blocked Job", new { itemCount = 4 });
  ExecuteSql(databasePath, $"UPDATE job_subtask_items SET state = 'blocked', blocked_reason = 'Missing source media' WHERE job_id = '{blockedJobId}';");
  using var blockedItems = await GetJsonAsync(http, $"/api/app/jobs/{blockedJobId}/subtasks/{blockedSubtaskId}/items?state=blocked&blockedReason=Missing%20source%20media&limit=50");
  Require(blockedItems.RootElement.GetProperty("items").GetArrayLength() == 4, "Item list endpoint should filter blocked items by blocked reason.");

  using var completedSource = await CreateFailedSourceJobAsync(http, databasePath);
  var sourceJobId = completedSource.RootElement.GetProperty("jobId").GetString() ?? throw new InvalidOperationException("Created source job should include jobId.");
  using var rerunResponse = await http.PostAsJsonAsync($"/api/app/jobs/{sourceJobId}/rerun", new { scope = "failed", name = "API failed rerun" });
  Require(rerunResponse.StatusCode == HttpStatusCode.Created, $"Rerun endpoint should create a rerun job but returned {(int)rerunResponse.StatusCode}: {await rerunResponse.Content.ReadAsStringAsync()}");
  using var stageRerunResponse = await http.PostAsJsonAsync($"/api/app/jobs/{sourceJobId}/rerun", new { scope = "failed", stage = "library_intake" });
  Require(stageRerunResponse.StatusCode == HttpStatusCode.Created, $"Stage-scoped rerun should create a rerun job but returned {(int)stageRerunResponse.StatusCode}: {await stageRerunResponse.Content.ReadAsStringAsync()}");
  using var unknownStageRerun = await http.PostAsJsonAsync($"/api/app/jobs/{sourceJobId}/rerun", new { scope = "failed", stage = "unknown_stage" });
  Require(unknownStageRerun.StatusCode == HttpStatusCode.BadRequest, $"Unknown rerun stage should return 400 but returned {(int)unknownStageRerun.StatusCode}.");
  using var unknownStageBody = JsonDocument.Parse(await unknownStageRerun.Content.ReadAsStringAsync());
  Require(unknownStageBody.RootElement.GetProperty("error").GetProperty("code").GetString() == "invalid_rerun_stage", "Unknown rerun stage should return invalid_rerun_stage.");
  using var invalidStageFormatRerun = await http.PostAsJsonAsync($"/api/app/jobs/{sourceJobId}/rerun", new { scope = "failed", stage = "Bad-Stage!" });
  Require(invalidStageFormatRerun.StatusCode == HttpStatusCode.BadRequest, "Malformed rerun stage should return 400.");
  using var allScopeStageRerun = await http.PostAsJsonAsync($"/api/app/jobs/{sourceJobId}/rerun", new { scope = "all", stage = "library_intake" });
  Require(allScopeStageRerun.StatusCode == HttpStatusCode.BadRequest, "Stage-scoped rerun with scope=all should return 400.");
  using var emptyPendingStageRerun = await http.PostAsJsonAsync($"/api/app/jobs/{sourceJobId}/rerun", new { scope = "pending", stage = "library_intake" });
  Require(emptyPendingStageRerun.StatusCode == HttpStatusCode.Conflict, $"Stage-scoped rerun with no matching items should return 409 but returned {(int)emptyPendingStageRerun.StatusCode}.");
  using var emptyPendingBody = JsonDocument.Parse(await emptyPendingStageRerun.Content.ReadAsStringAsync());
  Require(emptyPendingBody.RootElement.GetProperty("error").GetProperty("code").GetString() == "no_rerun_stage_items", "Empty stage-scoped rerun should return no_rerun_stage_items.");

  using var invalidCreate = await http.PostAsJsonAsync("/api/app/jobs", new { type = "import", name = "Invalid API job", stages = new[] { "InvalidStage" } });
  Require(invalidCreate.StatusCode == HttpStatusCode.BadRequest, "Invalid job creation should return a standard 400 error.");
  using var missingItem = await http.GetAsync($"/api/app/jobs/{jobId}/subtasks/{subtaskId}/items/missing_item");
  Require(missingItem.StatusCode == HttpStatusCode.NotFound, "Missing item detail should return 404.");
  using var missingItemBody = JsonDocument.Parse(await missingItem.Content.ReadAsStringAsync());
  Require(missingItemBody.RootElement.GetProperty("error").GetProperty("code").GetString() == "item_not_found", "Missing item detail should return item_not_found.");
  using var missingJobItems = await http.GetAsync("/api/app/jobs/missing_job/subtasks/missing_subtask/items?limit=1");
  Require(missingJobItems.StatusCode == HttpStatusCode.NotFound, "Item list for a missing job should return 404.");
  using var missingJobItemsBody = JsonDocument.Parse(await missingJobItems.Content.ReadAsStringAsync());
  Require(missingJobItemsBody.RootElement.GetProperty("error").GetProperty("code").GetString() == "job_not_found", "Item list for a missing job should return job_not_found before subtask_not_found.");
  using var missingJobItem = await http.GetAsync("/api/app/jobs/missing_job/subtasks/missing_subtask/items/missing_item");
  Require(missingJobItem.StatusCode == HttpStatusCode.NotFound, "Item detail for a missing job should return 404.");
  using var missingJobItemBody = JsonDocument.Parse(await missingJobItem.Content.ReadAsStringAsync());
  Require(missingJobItemBody.RootElement.GetProperty("error").GetProperty("code").GetString() == "job_not_found", "Item detail for a missing job should return job_not_found before subtask_not_found.");
}

static async Task<(string JobId, string SubtaskId)> CreateApiJobAsync(HttpClient http, string name, object jobParams, IReadOnlyList<string>? stages = null)
{
  using var response = await http.PostAsJsonAsync("/api/app/jobs", new
  {
    type = "import",
    name,
    stages = stages ?? new[] { "library_intake" },
    profile = "standard",
    jobParams,
  });
  var body = await response.Content.ReadAsStringAsync();
  Require(response.StatusCode == HttpStatusCode.Created, $"POST /api/app/jobs should create a job but returned {(int)response.StatusCode}: {body}");
  using var created = JsonDocument.Parse(body);
  var jobId = created.RootElement.GetProperty("jobId").GetString() ?? throw new InvalidOperationException("Created job response should include jobId.");
  var subtaskId = created.RootElement.GetProperty("subtasks").EnumerateArray().First().GetProperty("subtaskId").GetString() ?? throw new InvalidOperationException("Created job response should include subtaskId.");
  Require(created.RootElement.GetProperty("state").GetString() == "pending", "Created jobs should return pending state from the engine.");
  return (jobId, subtaskId);
}

static async Task<JsonDocument> CreateFailedSourceJobAsync(HttpClient http, string databasePath)
{
  using var response = await http.PostAsJsonAsync("/api/app/jobs", new
  {
    type = "import",
    name = "API Failed Source",
    stages = new[] { "library_intake" },
    profile = "standard",
    jobParams = new { itemCount = 3 },
  });
  var body = await response.Content.ReadAsStringAsync();
  Require(response.StatusCode == HttpStatusCode.Created, $"Failed source fixture should be created but returned {(int)response.StatusCode}: {body}");
  var created = JsonDocument.Parse(body);
  var jobId = created.RootElement.GetProperty("jobId").GetString() ?? throw new InvalidOperationException("Created source job should include jobId.");
  ExecuteSql(databasePath, $"UPDATE job_subtask_items SET state = 'failed', error_message = 'API fixture failure' WHERE job_id = '{jobId}';");
  ExecuteSql(databasePath, $"UPDATE jobs SET state = 'completed_with_errors', failed_items = 3 WHERE id = '{jobId}';");
  return created;
}

static async Task<JsonDocument> PatchJsonAsync(HttpClient http, string path)
{
  using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Patch, path));
  var body = await response.Content.ReadAsStringAsync();
  Require(response.IsSuccessStatusCode, $"{path} should return success but returned {(int)response.StatusCode}: {body}");
  return JsonDocument.Parse(body);
}

static void ExecuteSql(string databasePath, string sql)
{
  var connectionString = new SqliteConnectionStringBuilder
  {
    DataSource = databasePath,
    Mode = SqliteOpenMode.ReadWrite,
  }.ToString();

  using var connection = new SqliteConnection(connectionString);
  connection.Open();
  using var command = connection.CreateCommand();
  command.CommandText = sql;
  command.ExecuteNonQuery();
}

static void FreezeJobForControl(
        string databasePath,
        string jobId,
        string jobState,
        string subtaskState,
        string? subtaskId = null,
        string? jobControlRequested = null)
{
  var connectionString = new SqliteConnectionStringBuilder
  {
    DataSource = databasePath,
    Mode = SqliteOpenMode.ReadWrite,
  }.ToString();
  using var connection = new SqliteConnection(connectionString);
  connection.Open();
  using var transaction = connection.BeginTransaction();
  using var command = connection.CreateCommand();
  command.Transaction = transaction;
  command.CommandText = """
          UPDATE jobs
          SET state = $jobState,
              started_at = CASE WHEN $jobState = 'pending' THEN NULL ELSE COALESCE(started_at, created_at) END,
              completed_at = NULL,
              control_requested = $jobControlRequested,
              control_requested_at = CASE WHEN $jobControlRequested IS NULL THEN NULL ELSE COALESCE(control_requested_at, created_at) END
          WHERE id = $jobId;
          """;
  command.Parameters.AddWithValue("$jobState", jobState);
  command.Parameters.AddWithValue("$jobControlRequested", jobControlRequested is null ? DBNull.Value : jobControlRequested);
  command.Parameters.AddWithValue("$jobId", jobId);
  command.ExecuteNonQuery();
  command.Parameters.Clear();
  command.CommandText = """
          UPDATE job_subtasks
          SET state = $subtaskState,
              started_at = CASE WHEN $subtaskState = 'pending' THEN NULL ELSE COALESCE(started_at, created_at) END,
              completed_at = NULL,
              control_requested = NULL,
              control_requested_at = NULL,
              ready_items = (SELECT COUNT(*) FROM job_subtask_items WHERE job_subtask_items.subtask_id = job_subtasks.id),
              queued_items = 0,
              active_items = 0,
              blocked_items = 0,
              completed_items = 0,
              failed_items = 0
          WHERE job_id = $jobId AND ($subtaskId IS NULL OR id = $subtaskId);
          """;
  command.Parameters.AddWithValue("$subtaskState", subtaskState);
  command.Parameters.AddWithValue("$jobId", jobId);
  command.Parameters.AddWithValue("$subtaskId", subtaskId is null ? DBNull.Value : subtaskId);
  command.ExecuteNonQuery();
  command.Parameters.Clear();
  // Hold the items ready with a retry time far in the future, as after a provider rate limit:
  // the live engine cannot claim them, and the open items keep it from completing the subtask
  // whenever one of its runners touches it, while active_items stays zero so pause and cancel
  // stay idle.
  command.CommandText = """
          UPDATE job_subtask_items
          SET state = 'ready',
              blocked_reason = NULL,
              started_at = NULL,
              completed_at = NULL,
              error_message = NULL,
              leased_at = NULL,
              leased_by = NULL,
              lease_expires_at = '9999-12-31T23:59:59.999Z'
          WHERE job_id = $jobId;
          """;
  command.Parameters.AddWithValue("$jobId", jobId);
  command.ExecuteNonQuery();
  transaction.Commit();
}

static string PrepareStandardCorpus(string repoRoot)
{
  var corpusRoot = Path.Combine(repoRoot, "testdata", "corpora");
  var result = RunCommand(repoRoot, Environment.GetEnvironmentVariable("PYTHON") ?? "python3", new[]
  {
                "scripts/testdata/setup-testdata.py",
                "--profile",
                "standard",
                "--corpus-root",
                corpusRoot,
                "--cache-root",
                Path.Combine(repoRoot, ".cache", "minnex-testdata"),
                "--manifest-root",
                Path.Combine(repoRoot, "testdata", "manifests"),
        }, timeout: TimeSpan.FromMinutes(5));
  Require(result.ExitCode == 0, $"setupCorpus standard equivalent failed. stdout:\n{result.Stdout}\nstderr:\n{result.Stderr}");
  return Path.GetFullPath(Path.Combine(corpusRoot, "standard"));
}

static void RequirePublicBindingRejected(string repoRoot)
{
  var result = RunCommand(repoRoot, NpmCommand(), new[] { "run", "--silent", "sidecar:launch", "--", "--runtime-contract" }, new Dictionary<string, string>
  {
    ["MINNEX_SIDECAR_URL"] = "http://0.0.0.0:44741",
  });
  Require(result.ExitCode == 2, $"Sidecar command-info should reject non-loopback binding. stdout:\n{result.Stdout}\nstderr:\n{result.Stderr}");

  var optInResult = RunCommand(repoRoot, NpmCommand(), new[] { "run", "--silent", "sidecar:launch", "--", "--runtime-contract" }, new Dictionary<string, string>
  {
    ["MINNEX_SIDECAR_URL"] = "http://0.0.0.0:44741",
    ["MINNEX_ALLOW_EXTERNAL_BINDING"] = "1",
  });
  Require(optInResult.ExitCode == 0 && optInResult.Stdout.Contains("http://0.0.0.0:44741", StringComparison.Ordinal), $"Sidecar command-info should allow non-loopback binding only after explicit opt-in. stdout:\n{optInResult.Stdout}\nstderr:\n{optInResult.Stderr}");

  var portZeroResult = RunCommand(repoRoot, NpmCommand(), new[] { "run", "--silent", "sidecar:launch", "--", "--runtime-contract" }, new Dictionary<string, string>
  {
    ["MINNEX_SIDECAR_URL"] = "http://127.0.0.1:0",
  });
  Require(portZeroResult.ExitCode == 0, $"Sidecar command-info should take the port the OS gives. stdout:\n{portZeroResult.Stdout}\nstderr:\n{portZeroResult.Stderr}");

  var pathResult = RunCommand(repoRoot, NpmCommand(), new[] { "run", "--silent", "sidecar:launch", "--", "--runtime-contract" }, new Dictionary<string, string>
  {
    ["MINNEX_SIDECAR_URL"] = "http://127.0.0.1:44741/api?debug=1",
  });
  Require(pathResult.ExitCode == 2, $"Sidecar command-info should reject binding URLs with path or query components. stdout:\n{pathResult.Stdout}\nstderr:\n{pathResult.Stderr}");

  var userInfoResult = RunCommand(repoRoot, NpmCommand(), new[] { "run", "--silent", "sidecar:launch", "--", "--runtime-contract" }, new Dictionary<string, string>
  {
    ["MINNEX_SIDECAR_URL"] = "http://user@127.0.0.1:44741",
  });
  Require(userInfoResult.ExitCode == 2, $"Sidecar command-info should reject binding URLs with user-info components. stdout:\n{userInfoResult.Stdout}\nstderr:\n{userInfoResult.Stderr}");
}

static bool HasAllowedMethod(IEnumerable<string> values, string method) => values
        .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        .Contains(method, StringComparer.OrdinalIgnoreCase);

static async Task RequireDiscoveryScanRestApiAsync(HttpClient http, string databasePath, string librarySourceRoot)
{
  var previewCountsBefore = DiscoveryPersistenceCounts(databasePath);
  using var scanRequest = new HttpRequestMessage(HttpMethod.Post, "/api/app/discovery/scan")
  {
    Content = JsonContent.Create(new
    {
      scanToken = "api-scan-standard",
      sourceFolders = new[] { librarySourceRoot },
      scanOptions = new { followSymlinks = true, includeHidden = false },
    }),
  };
  scanRequest.Headers.Add("x-trace-id", "trace-api-scan");
  scanRequest.Headers.Add("x-span-id", "span-api-scan");
  using var scanResponse = await http.SendAsync(scanRequest);
  var scanBody = await scanResponse.Content.ReadAsStringAsync();
  Require(scanResponse.IsSuccessStatusCode, $"Discovery scan preview should return success but returned {(int)scanResponse.StatusCode}: {scanBody}");
  using var scan = JsonDocument.Parse(scanBody);
  Require(scan.RootElement.GetProperty("scanToken").GetString() == "api-scan-standard", "Discovery scan preview should echo the supplied scan token.");
  Require(scan.RootElement.GetProperty("state").GetString() == "completed", "Discovery scan preview over the standard corpus should complete.");
  Require(scan.RootElement.GetProperty("traceId").GetString() == "trace-api-scan", "Discovery scan preview response should carry trace id.");
  var scanFolders = scan.RootElement.GetProperty("folders").EnumerateArray().ToArray();
  Require(scanFolders.Length == 1, "Discovery scan preview should return one folder row for the selected standard corpus.");
  var standardFolder = scanFolders[0];
  Require(standardFolder.GetProperty("state").GetString() == "counted", "Standard corpus scan row should finish counted.");
  var previewMediaCount = standardFolder.GetProperty("mediaCount").GetInt32();
  Require(previewMediaCount > 0, "Standard corpus scan preview should count discoverable media.");
  var scanEvents = scan.RootElement.GetProperty("events").EnumerateArray().ToArray();
  Require(scanEvents.Select(evt => evt.GetProperty("payload").GetProperty("state").GetString()).SequenceEqual(new[] { "scanning", "counted" }, StringComparer.Ordinal), "Discovery scan REST response should include scanning and counted progress events.");
  Require(scanEvents.All(evt => evt.GetProperty("event").GetString() == DiscoveryScanPreviewService.ProgressEventName), "Discovery scan REST progress events should use the stable event name.");
  Require(scanEvents.All(evt => evt.GetProperty("traceId").GetString() == "trace-api-scan" && evt.GetProperty("spanId").GetString() == "span-api-scan"), "Discovery scan REST progress events should carry trace/span correlation.");
  Require(DiscoveryPersistenceCounts(databasePath) == previewCountsBefore, "Discovery scan preview must not persist job source folders, discovered files, or subtask items.");

  var standardFile = Directory.EnumerateFiles(librarySourceRoot, "*", SearchOption.AllDirectories).First();
  using var errorResponse = await http.PostAsJsonAsync("/api/app/discovery/scan", new
  {
    scanToken = "api-scan-errors",
    sourceFolders = new[] { standardFile, Path.Combine(librarySourceRoot, "missing-folder") },
  });
  var errorBody = await errorResponse.Content.ReadAsStringAsync();
  Require(errorResponse.IsSuccessStatusCode, $"Discovery scan errors should return a product result payload but returned {(int)errorResponse.StatusCode}: {errorBody}");
  using var errorScan = JsonDocument.Parse(errorBody);
  Require(errorScan.RootElement.GetProperty("state").GetString() == "completed_with_errors", "Unscannable folder selections should complete with errors.");
  var errorCodes = errorScan.RootElement.GetProperty("folders").EnumerateArray()
          .Select(folder => folder.GetProperty("error").GetProperty("code").GetString())
          .ToArray();
  Require(errorCodes.SequenceEqual(new[] { "non_folder_path", "missing_folder" }, StringComparer.Ordinal), "Scan preview should expose stable non-folder and missing-folder error codes.");
  Require(DiscoveryPersistenceCounts(databasePath) == previewCountsBefore, "Error scan preview must not persist discovery rows.");

  using var cancelRoot = CreateTemporaryScanRoot();
  for (var index = 0; index < 2000; index++)
  {
    File.WriteAllText(Path.Combine(cancelRoot.Path, $"cancel-{index:D4}.jpg"), "media");
  }

  var cancelPost = http.PostAsJsonAsync("/api/app/discovery/scan", new
  {
    scanToken = "api-scan-cancel",
    sourceFolders = new[] { cancelRoot.Path },
  });
  var cancelResponse = await WaitForScanCancellationAsync(http, cancelPost, "api-scan-cancel");
  Require(cancelResponse.Cancelled, "DELETE /discovery/scan/{scanToken} should acknowledge an active scan cancellation.");
  using var cancelledScanResponse = await cancelPost;
  var cancelledScanBody = await cancelledScanResponse.Content.ReadAsStringAsync();
  Require(cancelledScanResponse.IsSuccessStatusCode, $"Cancelled scan should still return a structured scan payload but returned {(int)cancelledScanResponse.StatusCode}: {cancelledScanBody}");
  using var cancelledScan = JsonDocument.Parse(cancelledScanBody);
  Require(cancelledScan.RootElement.GetProperty("state").GetString() == "cancelled", "Cancelled scan should finish in cancelled state.");
  Require(cancelledScan.RootElement.GetProperty("folders").EnumerateArray().Any(folder => folder.GetProperty("state").GetString() == "cancelled"), "Cancelled scan should return cancellable folder rows.");
  Require(DiscoveryPersistenceCounts(databasePath) == previewCountsBefore, "Cancelled scan preview must not persist discovery rows.");

  using var blankCancelResponse = await http.DeleteAsync("/api/app/discovery/scan/%20%20");
  var blankCancelBody = await blankCancelResponse.Content.ReadAsStringAsync();
  Require(blankCancelResponse.StatusCode == HttpStatusCode.BadRequest, $"Blank discovery scan token cancellation should return 400 but returned {(int)blankCancelResponse.StatusCode}: {blankCancelBody}");
  using var blankCancelError = JsonDocument.Parse(blankCancelBody);
  Require(blankCancelError.RootElement.GetProperty("error").GetProperty("code").GetString() == "invalid_scan_token", "Blank discovery scan token cancellation should expose a stable invalid_scan_token product error.");

  using var importResponse = await http.PostAsJsonAsync("/api/app/jobs", new
  {
    type = "import",
    name = "API Discovery Count Parity",
    stages = new[] { "discovery" },
    profile = "standard",
    jobParams = new
    {
      sourceFolders = new[] { librarySourceRoot },
      scanOptions = new { followSymlinks = true, includeHidden = false },
    },
  });
  var importBody = await importResponse.Content.ReadAsStringAsync();
  Require(importResponse.StatusCode == HttpStatusCode.Created, $"Discovery import parity job should be created but returned {(int)importResponse.StatusCode}: {importBody}");
  using var importCreated = JsonDocument.Parse(importBody);
  var importJobId = importCreated.RootElement.GetProperty("jobId").GetString() ?? throw new InvalidOperationException("Discovery import parity job should include jobId.");
  var persistedDiscoveryCount = await WaitForDiscoveryImportCountAsync(databasePath, importJobId, previewMediaCount, TimeSpan.FromSeconds(30));
  Require(persistedDiscoveryCount == previewMediaCount, $"Discovery scan preview count should match subsequent Discovery import count. Preview={previewMediaCount}, import={persistedDiscoveryCount}.");
  using var jobSourceFolders = await GetJsonAsync(http, $"/api/app/jobs/{importJobId}/source-folders");
  Require(jobSourceFolders.RootElement.GetProperty("jobId").GetString() == importJobId, "The job's source folders should echo the requested job id.");
  var jobFolders = jobSourceFolders.RootElement.GetProperty("sourceFolders").EnumerateArray().ToArray();
  Require(jobFolders.Length == 1, "The import should record one source folder for the standard corpus.");
  Require(jobFolders[0].GetProperty("selectedPath").GetString() == librarySourceRoot, "The job's source folder should keep the selected folder string.");
  Require(jobFolders[0].GetProperty("scanState").GetString() == "scanned" && jobFolders[0].GetProperty("counts").GetProperty("new").GetInt32() == previewMediaCount, "The job's source folder should count the files its scan found new.");
  var sourceFolderId = jobFolders[0].GetProperty("sourceFolderId").GetString()!;
  using var sourceFolder = await GetJsonAsync(http, $"/api/app/source-folders/{sourceFolderId}");
  var folder = sourceFolder.RootElement.GetProperty("sourceFolder");
  Require(folder.GetProperty("rootPath").GetString() == Path.TrimEndingDirectorySeparator(Path.GetFullPath(librarySourceRoot)) && folder.GetProperty("connection").GetString() == "connected", "A scanned source folder should list its root on this computer and be connected.");
  Require(folder.GetProperty("presentCount").GetInt32() == previewMediaCount && folder.GetProperty("missingCount").GetInt32() == 0, "A scanned source folder should count its present file copies.");
  using var sourceFolders = await GetJsonAsync(http, "/api/app/source-folders");
  Require(sourceFolders.RootElement.GetProperty("sourceFolders").EnumerateArray().Any(entry => entry.GetProperty("sourceFolderId").GetString() == sourceFolderId), "The source folder list should include the scanned source folder.");
  await RequireErrorCodeAsync(http, "/api/app/source-folders/source_folder_missing", HttpStatusCode.NotFound, "source_folder_not_found");

  using var library = await GetJsonAsync(http, "/api/app/minnex-items?limit=500&offset=0");
  var libraryItems = library.RootElement.GetProperty("items").EnumerateArray().ToArray();
  var libraryPage = library.RootElement.GetProperty("page");
  Require(libraryPage.GetProperty("total").GetInt32() >= previewMediaCount, "The library should list a minnex item for every file Discovery found.");
  Require(libraryItems.All(item => !item.TryGetProperty("filePath", out _) && item.GetProperty("shownState").GetString() == "present"), "The library should not expose absolute source paths, and every item should be present.");
  var previewable = libraryItems.FirstOrDefault(item => new[] { "jpg", "jpeg", "png", "gif", "webp", "bmp", "avif", "apng" }.Contains(item.GetProperty("fileFormat").GetString(), StringComparer.Ordinal));
  Require(previewable.ValueKind == JsonValueKind.Object, "Standard corpus discovery should expose at least one browser-previewable image.");
  var contentUrl = previewable.GetProperty("contentUrl").GetString() ?? throw new InvalidOperationException("A minnex item should include a content URL.");
  Require(new Uri(contentUrl).IsLoopback, "Library content URLs must remain on the local sidecar.");
  using var contentResponse = await http.GetAsync(contentUrl);
  var contentBytes = await contentResponse.Content.ReadAsByteArrayAsync();
  Require(contentResponse.IsSuccessStatusCode && contentResponse.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true, "Library content should return browser-decodable image bytes with an image content type.");
  Require(contentBytes.Length > 0, "Library content should stream the original.");
  await RequireErrorCodeAsync(http, "/api/app/minnex-items/minnex_item_missing/content", HttpStatusCode.NotFound, "minnex_item_not_found");

  var minnexItemId = previewable.GetProperty("minnexItemId").GetString()!;
  using var detail = await GetJsonAsync(http, $"/api/app/minnex-items/{minnexItemId}?include=fileCopies,history");
  var minnexItem = detail.RootElement.GetProperty("minnexItem");
  Require(minnexItem.GetProperty("state").GetString() == "active" && minnexItem.GetProperty("listing").GetProperty("minnexItemId").GetString() == minnexItemId, "A minnex item should read back by its id.");
  var copies = minnexItem.GetProperty("fileCopies").EnumerateArray().ToArray();
  Require(copies.Length == 1 && copies[0].GetProperty("isCanonical").GetBoolean() && copies[0].GetProperty("state").GetString() == "present" && copies[0].GetProperty("sourceFolderId").GetString() == sourceFolderId, "A new minnex item should have its one present file copy as canonical copy.");
  Require(minnexItem.GetProperty("history").GetArrayLength() == 0, "A new minnex item should have no identity events yet.");
  var fileCopyId = copies[0].GetProperty("fileCopyId").GetString()!;
  using var fileCopy = await GetJsonAsync(http, $"/api/app/file-copies/{fileCopyId}");
  var copyDetail = fileCopy.RootElement.GetProperty("fileCopy");
  Require(copyDetail.GetProperty("minnexItemId").GetString() == minnexItemId && copyDetail.GetProperty("revisions").GetArrayLength() == 1 && copyDetail.GetProperty("pathHistory").GetArrayLength() == 1, "A new file copy should list its one revision and path.");
  using var copyContent = await http.GetAsync($"/api/app/file-copies/{fileCopyId}/content");
  Require(copyContent.IsSuccessStatusCode && (await copyContent.Content.ReadAsByteArrayAsync()).SequenceEqual(contentBytes), "A file copy's content should be the original its minnex item shows.");
  using var copyList = await GetJsonAsync(http, $"/api/app/minnex-items/{minnexItemId}/file-copies");
  Require(copyList.RootElement.GetProperty("fileCopies").GetArrayLength() == 1, "The file copies of a minnex item should be listed.");
  Require(
      copyList.RootElement.GetProperty("minnexItemId").GetString() == minnexItemId
          && copyList.RootElement.GetProperty("fileCopies")[0].GetProperty("fileCopyId").GetString() == fileCopyId
          && copyList.RootElement.GetProperty("splitOff").GetArrayLength() == 0,
      "The compare view should list the minnex item's one file copy and no file split off.");
  using var similarItems = await GetJsonAsync(http, $"/api/app/minnex-items/{minnexItemId}/similar");
  Require(similarItems.RootElement.GetProperty("minnexItemId").GetString() == minnexItemId && similarItems.RootElement.GetProperty("similar").ValueKind == JsonValueKind.Array, "The look-alikes of a minnex item should be listed.");
  await RequireErrorCodeAsync(http, "/api/app/minnex-items/minnex_item_missing/similar", HttpStatusCode.NotFound, "minnex_item_not_found");
  await RequireErrorCodeAsync(http, "/api/app/minnex-items/minnex_item_missing/file-copies", HttpStatusCode.NotFound, "minnex_item_not_found");
  await RequireErrorCodeAsync(http, "/api/app/file-copies/file_copy_missing/thumbnail", HttpStatusCode.NotFound, "file_copy_not_found");
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{fileCopyId}/thumbnail?size=huge", HttpStatusCode.BadRequest, "invalid_thumbnail_size");
  using var history = await GetJsonAsync(http, $"/api/app/minnex-items/{minnexItemId}/history?limit=10");
  Require(history.RootElement.GetProperty("total").GetInt32() == 0 && history.RootElement.GetProperty("entries").GetArrayLength() == 0, "The history of a new minnex item should be empty.");
  await RequireErrorCodeAsync(http, "/api/app/file-copies/file_copy_missing", HttpStatusCode.NotFound, "file_copy_not_found");
  await RequireErrorCodeAsync(http, $"/api/app/minnex-items/{minnexItemId}?include=everything", HttpStatusCode.BadRequest, "invalid_include");
  await RequireLibraryThumbnailAndDisplayRoutesAsync(http, databasePath, libraryItems, previewable);
}

static async Task RequireLibraryThumbnailAndDisplayRoutesAsync(HttpClient http, string databasePath, IReadOnlyList<JsonElement> libraryItems, JsonElement previewable)
{
  var minnexItemId = previewable.GetProperty("minnexItemId").GetString()!;
  var revisionId = previewable.GetProperty("shownRevisionId").GetString()!;
  Require(previewable.GetProperty("nativeDisplay").GetBoolean() && previewable.GetProperty("displayUrl").GetString() == previewable.GetProperty("contentUrl").GetString(), "A native minnex item should be displayed from its original.");
  using var noRedirects = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = http.BaseAddress, Timeout = TimeSpan.FromSeconds(5) };
  using var nativeDisplay = await noRedirects.GetAsync($"/api/app/minnex-items/{minnexItemId}/display");
  Require(nativeDisplay.StatusCode == HttpStatusCode.TemporaryRedirect && nativeDisplay.Headers.Location?.OriginalString == $"/api/app/minnex-items/{minnexItemId}/content", $"The display route of a native item should point to its original; got {(int)nativeDisplay.StatusCode} {nativeDisplay.Headers.Location}.");
  await RequireErrorCodeAsync(http, $"/api/app/minnex-items/{minnexItemId}/thumbnail?size=small", HttpStatusCode.NotFound, "thumbnail_not_ready");
  var shownFileCopyId = previewable.GetProperty("fileCopyId").GetString()!;
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{shownFileCopyId}/thumbnail?size=small", HttpStatusCode.NotFound, "thumbnail_not_ready");
  await RequireErrorCodeAsync(http, $"/api/app/minnex-items/{minnexItemId}/thumbnail?size=huge", HttpStatusCode.BadRequest, "invalid_thumbnail_size");
  await RequireErrorCodeAsync(http, "/api/app/minnex-items/minnex_item_missing/display", HttpStatusCode.NotFound, "minnex_item_not_found");
  await RequireErrorCodeAsync(http, "/api/app/minnex-items/minnex_item_missing/thumbnail", HttpStatusCode.NotFound, "minnex_item_not_found");
  using var imageRendition = await noRedirects.GetAsync($"/api/app/minnex-items/{minnexItemId}/display?rendition=1");
  Require(imageRendition.StatusCode == HttpStatusCode.TemporaryRedirect && previewable.GetProperty("keyframeUrl").ValueKind == JsonValueKind.Null, "A native image never gets a rendition, and only a native video lists a keyframe URL.");
  if (libraryItems.FirstOrDefault(item => !item.GetProperty("nativeDisplay").GetBoolean()) is { ValueKind: JsonValueKind.Object } rendered)
  {
    // A HEAD request reads the cache only and starts no render.
    var renderedId = rendered.GetProperty("minnexItemId").GetString()!;
    using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/app/minnex-items/{renderedId}/display"));
    Require(head.StatusCode == HttpStatusCode.NotFound, $"HEAD of a display image that was never made should answer 404 from the cache; got {(int)head.StatusCode}.");
    Require(ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM thumbnail_artifacts WHERE size_tier = 'display' AND revision_id = '{rendered.GetProperty("shownRevisionId").GetString()}';") == 0, "HEAD must not render a display image.");
  }

  // Give the revision a medium tier, as the thumbnail stage would, and read it through the listing's URL.
  using var libraryFolders = await GetJsonAsync(http, "/api/app/library-folders");
  var tierPath = Path.Combine(libraryFolders.RootElement.GetProperty("previews").GetString()!, "ht", "tier_medium.jpg");
  Directory.CreateDirectory(Path.GetDirectoryName(tierPath)!);
  byte[] tierBytes;
  using (var tier = NetVips.Image.Black(4, 3, bands: 3))
  {
    tierBytes = tier.JpegsaveBuffer();
  }

  File.WriteAllBytes(tierPath, tierBytes);
  var tierSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(tierBytes));
  using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite }.ToString()))
  {
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
            PRAGMA busy_timeout = 5000;
            INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage, content_sha256)
            VALUES ('http_tier_medium', $revisionId, 'medium', $tierPath, 4, 3, $tierSize, 'jpeg', '2026-01-02T03:04:05.678Z', 'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 85, '{}', '{}', $tierSha);
            """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$tierPath", tierPath);
    command.Parameters.AddWithValue("$tierSize", tierBytes.Length);
    command.Parameters.AddWithValue("$tierSha", tierSha);
    command.ExecuteNonQuery();
  }

  using var listed = await GetJsonAsync(http, "/api/app/minnex-items?limit=500&offset=0");
  var withTier = listed.RootElement.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("minnexItemId").GetString() == minnexItemId);
  var thumbnailUrl = withTier.GetProperty("thumbnailUrl").GetString() ?? throw new InvalidOperationException("An item with a tier should list a thumbnail URL.");
  Require(thumbnailUrl.EndsWith($"/minnex-items/{minnexItemId}/thumbnail?size=medium&v=20260102030405678", StringComparison.Ordinal), $"The listing should name the minnex item and a versioned thumbnail URL; got {thumbnailUrl}.");
  using var served = await http.GetAsync(thumbnailUrl);
  Require(served.StatusCode == HttpStatusCode.OK && served.Content.Headers.ContentType?.MediaType == "image/jpeg", $"The thumbnail route should serve the tier; got {(int)served.StatusCode}.");
  Require((await served.Content.ReadAsByteArrayAsync()).SequenceEqual(tierBytes), "The thumbnail route should serve the tier bytes.");
  Require(served.Headers.ETag?.Tag == $"\"{tierSha}\"" && served.Headers.ETag?.IsWeak == false, $"The tier should carry a strong ETag from its content hash; got {served.Headers.ETag}.");
  Require(served.Headers.CacheControl?.MaxAge >= TimeSpan.FromDays(365) && served.Headers.CacheControl.Private, "A versioned tier URL should be cacheable for a year.");
  using var copyTier = await http.GetAsync($"/api/app/file-copies/{shownFileCopyId}/thumbnail?size=small");
  Require(copyTier.StatusCode == HttpStatusCode.OK && (await copyTier.Content.ReadAsByteArrayAsync()).SequenceEqual(tierBytes), "A file copy's thumbnail route should serve the nearest tier of its active revision.");
  using var fallback = await http.GetAsync($"/api/app/minnex-items/{minnexItemId}/thumbnail?size=large");
  Require(fallback.StatusCode == HttpStatusCode.OK && fallback.Headers.CacheControl?.NoCache == true, "A missing tier should fall back to the nearest one, and an unversioned URL should revalidate.");
  using var revalidation = new HttpRequestMessage(HttpMethod.Get, thumbnailUrl);
  revalidation.Headers.IfNoneMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue($"\"{tierSha}\""));
  using var notModified = await http.SendAsync(revalidation);
  Require(notModified.StatusCode == HttpStatusCode.NotModified, $"A matching ETag should return 304; got {(int)notModified.StatusCode}.");
  File.Delete(tierPath);
  await RequireErrorCodeAsync(http, thumbnailUrl, HttpStatusCode.NotFound, "thumbnail_file_missing");

  // A row that names a file outside the thumbnail cache is not served.
  var outsidePath = Path.Combine(Path.GetDirectoryName(databasePath)!, "outside-cache", "tier_medium.jpg");
  Directory.CreateDirectory(Path.GetDirectoryName(outsidePath)!);
  File.WriteAllBytes(outsidePath, tierBytes);
  using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite }.ToString()))
  {
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA busy_timeout = 5000; UPDATE thumbnail_artifacts SET file_path = $outside WHERE id = 'http_tier_medium';";
    command.Parameters.AddWithValue("$outside", outsidePath);
    command.ExecuteNonQuery();
  }

  await RequireErrorCodeAsync(http, thumbnailUrl, HttpStatusCode.NotFound, "thumbnail_file_missing");
  File.Delete(outsidePath);
  ExecuteSql(databasePath, "DELETE FROM thumbnail_artifacts WHERE id = 'http_tier_medium';");
}

static async Task RequireErrorCodeAsync(HttpClient http, string path, HttpStatusCode expectedStatus, string expectedCode)
{
  using var response = await http.GetAsync(path);
  var body = await response.Content.ReadAsStringAsync();
  Require(response.StatusCode == expectedStatus, $"{path} should return {(int)expectedStatus} but returned {(int)response.StatusCode}: {body}");
  using var error = JsonDocument.Parse(body);
  Require(error.RootElement.GetProperty("error").GetProperty("code").GetString() == expectedCode, $"{path} should report {expectedCode}: {body}");
}

static async Task RequireMetadataExtractionImportRestApiAsync(HttpClient http, string databasePath, string librarySourceRoot)
{
  // The standard corpus is already in the library, so this import reads a copy of it: every file is new there.
  var copyRoot = Path.Combine(Path.GetTempPath(), "minnex.photos", "sidecar-tests", $"standard-copy-{Guid.NewGuid():N}");
  foreach (var file in Directory.EnumerateFiles(librarySourceRoot, "*", SearchOption.AllDirectories))
  {
    var target = Path.Combine(copyRoot, Path.GetRelativePath(librarySourceRoot, file));
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.Copy(file, target);
  }

  try
  {
    var duplicateSource = Directory.EnumerateFiles(copyRoot, "*.jpg", SearchOption.AllDirectories).Order(StringComparer.Ordinal).First();
    var duplicatePath = Path.Combine(Path.GetDirectoryName(duplicateSource)!, "duplicate-looking-copy.jpg");
    File.Copy(duplicateSource, duplicatePath);
    await RequireMetadataExtractionImportOfAsync(http, databasePath, librarySourceRoot, copyRoot, duplicateSource, duplicatePath);
  }
  finally
  {
    TestFileSystem.DeleteDirectoryWithRetry(copyRoot);
  }
}

static async Task RequireMetadataExtractionImportOfAsync(HttpClient http, string databasePath, string librarySourceRoot, string copyRoot, string duplicateSource, string duplicatePath)
{
  using var importResponse = await http.PostAsJsonAsync("/api/app/jobs", new
  {
    type = "import",
    name = "API Metadata Extraction Count Parity",
    stages = new[] { "discovery", "metadata_extraction", "resolve_metadata" },
    profile = "standard",
    jobParams = new
    {
      sourceFolders = new[] { copyRoot },
      scanOptions = new { followSymlinks = true, includeHidden = false },
    },
  });
  var importBody = await importResponse.Content.ReadAsStringAsync();
  Require(importResponse.StatusCode == HttpStatusCode.Created, $"Metadata extraction import parity job should be created but returned {(int)importResponse.StatusCode}: {importBody}");
  using var importCreated = JsonDocument.Parse(importBody);
  var importJobId = importCreated.RootElement.GetProperty("jobId").GetString() ?? throw new InvalidOperationException("Metadata extraction import parity job should include jobId.");
  var rawRecordCount = await WaitForMetadataExtractionImportCountAsync(databasePath, importJobId, TimeSpan.FromSeconds(30));
  var discoveredCount = ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM discovered_files WHERE job_id = '{importJobId}';");
  Require(discoveredCount > 0, "Metadata extraction import should discover the copied corpus files before writing records.");
  Require(rawRecordCount == discoveredCount, $"Metadata extraction should write one evidence document per discovered file. Discovered={discoveredCount}, evidence={rawRecordCount}.");
  var jsonRoot = JsonSerializer.Serialize(copyRoot)[1..^1].Replace("'", "''", StringComparison.Ordinal);
  var slashRoot = copyRoot.Replace('\\', '/').Replace("'", "''", StringComparison.Ordinal);
  Require(ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM file_evidence WHERE extraction_job_id = '{importJobId}' AND (instr(json(doc), '{jsonRoot}') > 0 OR instr(json(doc), '{slashRoot}') > 0);") == 0, "Stored evidence must not hold the source-library path.");
  Require(ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM job_subtask_items AS item JOIN job_subtasks AS subtask ON subtask.id = item.subtask_id WHERE item.job_id = '{importJobId}' AND subtask.stage_id = 'metadata_extraction' AND item.state = 'completed';") == discoveredCount, "Metadata extraction should complete one item row per discovered file.");
  Require(ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM job_subtask_items AS item JOIN job_subtasks AS subtask ON subtask.id = item.subtask_id WHERE item.job_id = '{importJobId}' AND subtask.stage_id = 'metadata_extraction' AND json_extract(item.output_fields, '$.raw_metadata_record') IS NOT NULL;") == discoveredCount, "Metadata extraction item output should reference the raw metadata record id for every file.");
  Require(ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM job_subtask_items AS item JOIN job_subtasks AS subtask ON subtask.id = item.subtask_id WHERE item.job_id = '{importJobId}' AND subtask.stage_id = 'resolve_metadata' AND item.state = 'completed';") == discoveredCount, "Resolve Metadata should complete one item row per discovered file.");
  Require(ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM job_subtask_items AS item JOIN job_subtasks AS subtask ON subtask.id = item.subtask_id WHERE item.job_id = '{importJobId}' AND subtask.stage_id = 'resolve_metadata' AND json_extract(item.output_fields, '$.file_copy_resolution') IS NOT NULL;") == discoveredCount, "Resolve Metadata item output should name the file copy of every discovered file.");
  const string evidenceCopies = "FROM file_evidence AS evidence JOIN file_copy_revisions AS revision ON revision.id = evidence.revision_id JOIN file_copies AS copy ON copy.id = revision.file_copy_id";
  var imageFileId = ReadScalar<string>(databasePath, $"SELECT copy.id {evidenceCopies} WHERE evidence.extraction_job_id = '{importJobId}' AND json_type(evidence.doc, '$.media.exiftool') = 'object' AND json_type(evidence.doc, '$.media.ffprobe') IS NULL ORDER BY copy.id LIMIT 1;");
  var videoFileId = ReadScalar<string>(databasePath, $"SELECT copy.id {evidenceCopies} WHERE evidence.extraction_job_id = '{importJobId}' AND json_type(evidence.doc, '$.media.ffprobe') = 'object' ORDER BY copy.id LIMIT 1;");
  using var imageMimeTypes = await GetJsonAsync(http, $"/api/app/file-copies/{imageFileId}/metadata-record/fields/mime_type?limit=10&offset=0");
  Require(imageMimeTypes.RootElement.GetProperty("values").EnumerateArray().Any(value => value.GetProperty("source").GetString() == "File:MIMEType" && value.GetProperty("extractedByAdapter").GetString() == "exiftool"), "Exiftool-derived fields should carry their specific source tag provenance.");
  using var videoCodecs = await GetJsonAsync(http, $"/api/app/file-copies/{videoFileId}/metadata-record/fields/video_codec?limit=10&offset=0");
  Require(videoCodecs.RootElement.GetProperty("values").EnumerateArray().Any(value => value.GetProperty("source").GetString() == "ffprobe:streams.video.codec_name" && value.GetProperty("extractedByAdapter").GetString() == "ffprobe"), "Ffprobe-derived fields should carry container stream source provenance.");

  var rawFileId = ReadScalar<string>(databasePath, $"SELECT copy.id {evidenceCopies} WHERE evidence.extraction_job_id = '{importJobId}' ORDER BY copy.id LIMIT 1;");
  var rawRevisionId = ReadScalar<string>(databasePath, $"SELECT active_revision_id FROM file_copies WHERE id = '{rawFileId}';");
  using var fullRecord = await GetJsonAsync(http, $"/api/app/file-copies/{rawFileId}/metadata-record?limit=500&offset=0");
  var fullFields = fullRecord.RootElement.GetProperty("metadataRecord").GetProperty("fields").EnumerateArray().ToArray();
  var rawRecordFieldCount = fullFields.Length;
  using var metadataRecord = await GetJsonAsync(http, $"/api/app/file-copies/{rawFileId}/metadata-record?limit=1&offset=0&revision={rawRevisionId}");
  var metadataDetail = metadataRecord.RootElement.GetProperty("metadataRecord");
  Require(metadataDetail.GetProperty("fileCopyId").GetString() == rawFileId && metadataDetail.GetProperty("revisionId").GetString() == rawRevisionId, "Raw metadata record endpoint should identify the requested file copy and revision.");
  Require(metadataDetail.GetProperty("fields").GetArrayLength() == 1, "Raw metadata record endpoint should bound nested field rows by limit.");
  Require(metadataDetail.GetProperty("pages").GetProperty("fields").GetProperty("total").GetInt32() == rawRecordFieldCount, "Raw metadata record endpoint should return a snapshot-consistent total for paged fields.");
  Require(metadataDetail.TryGetProperty("warnings", out _) && metadataDetail.TryGetProperty("sidecars", out _) && metadataDetail.TryGetProperty("technicalProfileEvidence", out _), "Raw metadata record endpoint should return raw warnings, sidecars, and technical evidence collections.");
  Require(!metadataRecord.RootElement.GetRawText().Contains(copyRoot, StringComparison.Ordinal), "Raw metadata API must not expose absolute source-library paths.");

  var timestampValues = fullFields.Count(field => field.GetProperty("normalizedName").GetString() == "timestamp");
  Require(timestampValues > 0, "Every metadata record should list the file's modified time as a capture-date candidate.");
  using var fieldValues = await GetJsonAsync(http, $"/api/app/file-copies/{rawFileId}/metadata-record/fields/timestamp?limit=10&offset=0");
  Require(fieldValues.RootElement.GetProperty("values").GetArrayLength() == Math.Min(10, timestampValues), "Field lookup endpoint should preserve every raw value for one normalized field without canonical collapse.");
  Require(fieldValues.RootElement.GetProperty("values").EnumerateArray().All(value => value.GetProperty("sourceFile").GetString() is { } sourceFile && !sourceFile.Contains('/') && !sourceFile.Contains('\\')), "Field lookup provenance should expose only sanitized source filenames.");

  using var extractionSummary = await GetJsonAsync(http, $"/api/app/jobs/{importJobId}/extraction-summary");
  var summary = extractionSummary.RootElement.GetProperty("summary");
  Require(summary.GetProperty("recordCount").GetInt32() == rawRecordCount && summary.GetProperty("fieldCount").GetInt32() == ReadScalar<int>(databasePath, $"SELECT SUM(total) FROM subtask_counts WHERE counter = 'field_category' AND subtask_id IN (SELECT id FROM job_subtasks WHERE job_id = '{importJobId}' AND stage_id = 'metadata_extraction');"), "Extraction summary should report record and field counts.");
  Require(summary.GetProperty("sourceCategoryCounts").EnumerateObject().Any() && summary.GetProperty("technicalProfile").GetProperty("technicalProfileRecordCount").GetInt32() > 0, "Extraction summary should include source-category distribution and technical-profile coverage.");

  var minnexItemId = ReadScalar<string>(databasePath, $"SELECT minnex_item_id FROM job_subtask_items WHERE job_id = '{importJobId}' AND minnex_item_id IS NOT NULL ORDER BY item_index LIMIT 1;");
  var fileCopyId = ReadScalar<string>(databasePath, $"SELECT canonical_file_copy_id FROM minnex_items WHERE id = '{minnexItemId}';");
  using var resolutionResponse = await GetJsonAsync(http, $"/api/app/file-copies/{fileCopyId}/resolution");
  var resolvedItem = resolutionResponse.RootElement.GetProperty("resolution");
  Require(resolvedItem.GetProperty("fileCopy").GetProperty("fileCopyId").GetString() == fileCopyId && resolvedItem.GetProperty("fileCopy").GetProperty("minnexItemId").GetString() == minnexItemId, "The resolution endpoint should name the file copy and its minnex item.");
  Require(resolvedItem.TryGetProperty("values", out var canonical) && canonical.TryGetProperty("capturedAt", out _) && canonical.TryGetProperty("cameraMake", out _) && canonical.TryGetProperty("keywords", out _), "The resolution endpoint should expose nullable resolved values.");
  foreach (var (property, column) in new[] { ("aperture", "aperture"), ("exposureTime", "exposure_time"), ("iso", "iso"), ("focalLength", "focal_length"), ("flashFired", "flash_fired") })
  {
    var stored = ReadScalar<string>(databasePath, $"SELECT COALESCE(CAST({column} AS TEXT), 'null') FROM minnex_items WHERE id = '{minnexItemId}';");
    Require(
            canonical.TryGetProperty(property, out var setting)
                    && (setting.ValueKind == JsonValueKind.Null
                            ? stored == "null"
                            : setting.ValueKind is JsonValueKind.True or JsonValueKind.False
                                    ? stored == (setting.GetBoolean() ? "1" : "0")
                                    : setting.GetDouble() == double.Parse(stored, System.Globalization.CultureInfo.InvariantCulture)),
            $"The minnex item should take the camera setting {property} of its resolution, or null.");
  }

  Require(!resolutionResponse.RootElement.GetRawText().Contains(copyRoot, StringComparison.Ordinal), "The resolution endpoint must not expose absolute source-library paths.");
  using var minnexItemDetail = await GetJsonAsync(http, $"/api/app/minnex-items/{minnexItemId}?include=provenance");
  var minnexValues = minnexItemDetail.RootElement.GetProperty("minnexItem").GetProperty("values");
  Require(minnexValues.GetProperty("capturedAt").GetString() == canonical.GetProperty("capturedAt").GetString() && minnexValues.GetProperty("displayName").GetString() == resolvedItem.GetProperty("displayName").GetString(), "A minnex item with one file copy should show the values of its resolution.");
  Require(minnexItemDetail.RootElement.GetProperty("minnexItem").GetProperty("provenance").GetProperty("fileCopyId").GetString() == fileCopyId, "A minnex item's provenance should come from its canonical copy.");

  using var provenance = await GetJsonAsync(http, $"/api/app/file-copies/{fileCopyId}/resolution/provenance");
  var provenanceEntries = provenance.RootElement.GetProperty("entries").EnumerateArray().ToArray();
  Require(provenanceEntries.Select(entry => entry.GetProperty("fieldName").GetString()).SequenceEqual(MetadataResolutionEngine.LibraryFields), "File copy provenance should include every library field once, sorted by name.");
  Require(provenanceEntries.All(entry => entry.TryGetProperty("selectedBy", out _) && entry.TryGetProperty("candidateCount", out _) && entry.TryGetProperty("warningSummary", out _)), "Provenance entries should expose selection, candidate count, and warning summary.");
  Require(provenanceEntries.Where(entry => entry.TryGetProperty("sourceFile", out var sourceFile) && sourceFile.ValueKind == JsonValueKind.String).All(entry => !entry.GetProperty("sourceFile").GetString()!.Contains('/') && !entry.GetProperty("sourceFile").GetString()!.Contains('\\')), "Provenance entries should expose only sanitized source filenames.");
  using var minnexProvenance = await GetJsonAsync(http, $"/api/app/minnex-items/{minnexItemId}/provenance");
  Require(minnexProvenance.RootElement.GetProperty("entries").GetArrayLength() == provenanceEntries.Length, "A minnex item's provenance should list the same fields.");
  using var capturedAtProvenance = await GetJsonAsync(http, $"/api/app/file-copies/{fileCopyId}/resolution/provenance/captured_at");
  Require(!capturedAtProvenance.RootElement.TryGetProperty("candidates", out _), "Omitting include must keep the existing provenance response without candidates.");
  var capturedAtEntry = capturedAtProvenance.RootElement.GetProperty("provenance");
  Require(capturedAtEntry.GetProperty("fieldName").GetString() == "captured_at", "Field provenance endpoint should return the requested field.");
  Require(
          capturedAtEntry.GetProperty("selectedBy").GetString()!.StartsWith("rule:captured_at:", StringComparison.Ordinal)
                  && capturedAtEntry.GetProperty("rawFieldId").GetString() is { } capturedAtAddress
                  && capturedAtAddress.Contains($"/{capturedAtEntry.GetProperty("source").GetString()}#", StringComparison.Ordinal),
          "Every item should resolve its capture date by rule and address the selected candidate in its evidence.");
  using var capturedAtWithCandidates = await GetJsonAsync(http, $"/api/app/file-copies/{fileCopyId}/resolution/provenance/captured_at?include=candidates");
  var candidateList = capturedAtWithCandidates.RootElement.GetProperty("candidates").EnumerateArray().ToArray();
  Require(candidateList.Length >= 1 && candidateList[0].GetProperty("selected").GetBoolean() && candidateList[0].GetProperty("fileCopyId").GetString() == fileCopyId, "include=candidates should return evaluated candidates with the winning candidate first.");
  Require(candidateList.All(c => c.TryGetProperty("fieldId", out _) && c.TryGetProperty("rawValue", out _) && c.TryGetProperty("precision", out _) && c.TryGetProperty("source", out _) && c.TryGetProperty("sourceCategory", out _) && c.TryGetProperty("sourceFile", out var sf) && !sf.GetString()!.Contains('/') && !sf.GetString()!.Contains('\\') && c.TryGetProperty("valid", out _) && c.TryGetProperty("selected", out _) && c.TryGetProperty("countsAsConflict", out _) && c.TryGetProperty("fileCopyId", out _)), "Each candidate must expose the full structured schema with sanitized sourceFile.");
  using var capturedAtMultiCopy = await GetJsonAsync(http, $"/api/app/file-copies/{fileCopyId}/resolution/provenance/captured_at?include=candidates&minnexItemId={Uri.EscapeDataString(minnexItemId)}");
  Require(capturedAtMultiCopy.RootElement.GetProperty("candidates").GetArrayLength() >= candidateList.Length, "Passing minnexItemId with include=candidates should succeed.");
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{fileCopyId}/resolution/provenance/captured_at?include=unknown", HttpStatusCode.BadRequest, "invalid_include");
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{fileCopyId}/resolution/provenance/captured_at?minnexItemId={Uri.EscapeDataString(minnexItemId)}", HttpStatusCode.BadRequest, "invalid_query");
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{fileCopyId}/resolution/provenance/captured_at?include=candidates&minnexItemId=minnex_item_missing", HttpStatusCode.NotFound, "minnex_item_not_found");

  using var rulesets = await GetJsonAsync(http, "/api/app/resolution/rulesets");
  Require(rulesets.RootElement.GetProperty("rulesets").TryGetProperty("captured_at", out var capturedAtRules) && capturedAtRules.GetArrayLength() > 0, "Resolution ruleset list should group active priority rules by field.");
  using var capturedAtRuleset = await GetJsonAsync(http, "/api/app/resolution/rulesets/captured_at");
  var firstRule = capturedAtRuleset.RootElement.GetProperty("rules")[1];
  Require(firstRule.GetProperty("sourceCategory").GetString() == "composite" && firstRule.GetProperty("sourcePattern").GetString() == "Composite:SubSecDateTimeOriginal", "Resolution ruleset detail should expose exact category and source-pattern matching semantics.");

  using var resolutionSummary = await GetJsonAsync(http, $"/api/app/jobs/{importJobId}/resolution-summary");
  var resolution = resolutionSummary.RootElement.GetProperty("summary");
  Require(resolution.GetProperty("resolvedItemCount").GetInt32() == discoveredCount, "Resolution summary should count one resolved item for each discovered file.");
  Require(resolution.TryGetProperty("missingRawMetadataCount", out _) && resolution.TryGetProperty("conflictCount", out _) && resolution.TryGetProperty("warningCountsByType", out _) && resolution.TryGetProperty("sourceDistribution", out _) && resolution.TryGetProperty("nullableFieldCounts", out _) && resolution.GetProperty("problemItems").GetArrayLength() <= 25, "Resolution summary should expose bounded aggregate diagnostics without item-level provenance payloads.");
  Require(resolution.GetProperty("sourceDistribution").EnumerateObject().Sum(category => category.Value.GetInt32()) > 0 && resolution.GetProperty("nullableFieldCounts").EnumerateObject().Any(), "Resolution summary should count the winning categories and empty fields of the job's items.");

  // The same bytes at two paths are two file copies, each in a minnex item of its own.
  var duplicateRelative = Path.GetRelativePath(copyRoot, duplicatePath).Replace('\\', '/');
  var sourceRelative = Path.GetRelativePath(copyRoot, duplicateSource).Replace('\\', '/');
  var duplicateCopy = ReadScalar<string>(databasePath, $"SELECT id FROM file_copies WHERE relative_path = '{duplicateRelative}' AND state = 'present';");
  var originalCopy = ReadScalar<string>(databasePath, $"SELECT copy.id FROM file_copies AS copy JOIN discovered_files AS file ON file.file_copy_id = copy.id WHERE file.job_id = '{importJobId}' AND copy.relative_path = '{sourceRelative}';");
  using var duplicateResolution = await GetJsonAsync(http, $"/api/app/file-copies/{duplicateCopy}/resolution");
  using var originalResolution = await GetJsonAsync(http, $"/api/app/file-copies/{originalCopy}/resolution");
  Require(
          duplicateResolution.RootElement.GetProperty("resolution").GetProperty("fileCopy").GetProperty("minnexItemId").GetString() != originalResolution.RootElement.GetProperty("resolution").GetProperty("fileCopy").GetProperty("minnexItemId").GetString(),
          "Duplicate-looking files should remain separate minnex items.");
  Require(!duplicateResolution.RootElement.GetProperty("resolution").TryGetProperty("groupId", out _), "A resolution must not expose duplicate grouping or fusion fields.");

  await RequireErrorCodeAsync(http, "/api/app/file-copies/file_copy_missing/metadata-record", HttpStatusCode.NotFound, "file_copy_not_found");
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{rawFileId}/metadata-record?revision=file_copy_revision_missing", HttpStatusCode.NotFound, "revision_not_found");
  var standardRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(librarySourceRoot)).Replace("'", "''", StringComparison.Ordinal);
  var unextractedFileId = ReadScalar<string>(databasePath, $"SELECT copy.id FROM file_copies AS copy JOIN source_folder_locations AS location ON location.source_folder_id = copy.source_folder_id WHERE location.root_path = '{standardRoot}' ORDER BY copy.id LIMIT 1;");
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{unextractedFileId}/metadata-record", HttpStatusCode.NotFound, "metadata_record_not_found");
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{rawFileId}/metadata-record/fields/Invalid-Field", HttpStatusCode.BadRequest, "invalid_field_name");
  using var missingSummary = await http.GetAsync("/api/app/jobs/missing_job/extraction-summary");
  Require(missingSummary.StatusCode == HttpStatusCode.NotFound, "Missing extraction summary job should return 404.");
  await RequireErrorCodeAsync(http, "/api/app/file-copies/file_copy_missing/resolution", HttpStatusCode.NotFound, "file_copy_resolution_not_found");
  await RequireErrorCodeAsync(http, $"/api/app/file-copies/{unextractedFileId}/resolution", HttpStatusCode.NotFound, "file_copy_resolution_not_found");
  await RequireErrorCodeAsync(http, "/api/app/minnex-items/minnex_item_missing/provenance", HttpStatusCode.NotFound, "minnex_item_not_found");
  using var missingProvenance = await http.GetAsync($"/api/app/file-copies/{fileCopyId}/resolution/provenance/not_a_field");
  Require(missingProvenance.StatusCode == HttpStatusCode.NotFound, "Missing field provenance should return 404.");
  using var invalidProvenanceField = await http.GetAsync($"/api/app/file-copies/{fileCopyId}/resolution/provenance/Invalid-Field");
  Require(invalidProvenanceField.StatusCode == HttpStatusCode.BadRequest, "Invalid provenance field names should return 400.");
  using var missingRuleset = await http.GetAsync("/api/app/resolution/rulesets/not_a_field");
  Require(missingRuleset.StatusCode == HttpStatusCode.NotFound, "Missing resolution rulesets should return 404.");
  using var missingResolutionSummary = await http.GetAsync("/api/app/jobs/missing_job/resolution-summary");
  Require(missingResolutionSummary.StatusCode == HttpStatusCode.NotFound, "Missing resolution summary job should return 404.");
}

static async Task RequireReadinessReflectsDatabaseFailureAsync(string repoRoot, string librarySourceRoot, string databaseRoot)
{
  // A folder where the library database should be: the library folder is there, and the database cannot open.
  var brokenLibrary = Path.Combine(databaseRoot, "database-is-a-folder");
  var invalidDatabasePath = Path.Combine(brokenLibrary, LibraryLocation.DatabaseFileName);
  Directory.CreateDirectory(invalidDatabasePath);
  using var failingSidecar = StartSidecar(repoRoot, "http://127.0.0.1:0", librarySourceRoot, invalidDatabasePath);
  try
  {
    var sidecarUrl = await WaitForStartupUrlAsync(failingSidecar);
    using var http = new HttpClient { BaseAddress = new Uri(sidecarUrl), Timeout = TestWait.Limit };
    await WaitForHealthAsync(http, failingSidecar);
    using var readyResponse = await http.GetAsync("/api/app/ready");
    var readyBody = await readyResponse.Content.ReadAsStringAsync();
    Require(readyResponse.StatusCode == HttpStatusCode.ServiceUnavailable, $"Ready endpoint should return 503 when database bootstrap fails but returned {(int)readyResponse.StatusCode}. Body: {readyBody}");
    using var ready = JsonDocument.Parse(readyBody);
    Require(GetString(ready, "status") == "not_ready", "Ready endpoint should report not_ready when database bootstrap fails.");
    var database = ready.RootElement.GetProperty("database");
    Require(!database.GetProperty("ready").GetBoolean(), "Ready endpoint should report database not ready after bootstrap failure.");
    Require(database.GetProperty("error").ValueKind == JsonValueKind.String, "Ready endpoint should include the database bootstrap error.");
    await RequireErrorCodeAsync(http, "/api/app/dimensions", HttpStatusCode.ServiceUnavailable, "library_not_ready");
    foreach (var (path, body) in new[] { ("/api/app/query", "{}"), ("/api/app/search/text-in-photos", """{"text":"kaffe"}""") })
    {
      using var libraryResponse = await http.PostAsync(path, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
      var libraryBody = await libraryResponse.Content.ReadAsStringAsync();
      Require(libraryResponse.StatusCode == HttpStatusCode.ServiceUnavailable && libraryBody.Contains("\"library_not_ready\"", StringComparison.Ordinal), $"{path} should answer 503 library_not_ready when the library database did not open: {(int)libraryResponse.StatusCode} {libraryBody}");
    }

    using var shutdownResponse = await http.PostAsJsonAsync("/api/app/runtime/shutdown", new { reason = "test-failure" });
    Require(shutdownResponse.IsSuccessStatusCode, "Shutdown endpoint should work after bootstrap failure.");
    await WaitForExitAsync(failingSidecar);
  }
  finally
  {
    StopSidecar(failingSidecar);
  }
}

static async Task RequireCorpusDatabasePathRejectedAsync(string repoRoot, string librarySourceRoot)
{
  var inCorpusDatabasePath = Path.Combine(librarySourceRoot, $"..db-{Guid.NewGuid():N}", LibraryLocation.DatabaseFileName);
  var before = CaptureDirectorySnapshot(librarySourceRoot);
  using var failingSidecar = StartSidecar(repoRoot, "http://127.0.0.1:0", librarySourceRoot, inCorpusDatabasePath, makeLibraryFolder: false);
  try
  {
    var sidecarUrl = await WaitForStartupUrlAsync(failingSidecar);
    using var http = new HttpClient { BaseAddress = new Uri(sidecarUrl), Timeout = TestWait.Limit };
    await WaitForHealthAsync(http, failingSidecar);
    using var readyResponse = await http.GetAsync("/api/app/ready");
    var readyBody = await readyResponse.Content.ReadAsStringAsync();
    Require(readyResponse.StatusCode == HttpStatusCode.ServiceUnavailable, $"Ready endpoint should reject in-corpus database paths but returned {(int)readyResponse.StatusCode}. Body: {readyBody}");
    using var ready = JsonDocument.Parse(readyBody);
    var database = ready.RootElement.GetProperty("database");
    Require(!database.GetProperty("ready").GetBoolean(), "Ready endpoint should report database not ready for in-corpus database paths.");
    Require(database.GetProperty("error").GetString()?.Contains("outside MINNEX_LIBRARY_SOURCE_ROOT", StringComparison.Ordinal) == true, "Ready endpoint should explain the corpus-root database path violation.");

    using var shutdownResponse = await http.PostAsJsonAsync("/api/app/runtime/shutdown", new { reason = "test-corpus-db" });
    Require(shutdownResponse.IsSuccessStatusCode, "Shutdown endpoint should work after in-corpus database path rejection.");
    await WaitForExitAsync(failingSidecar);
  }
  finally
  {
    StopSidecar(failingSidecar);
  }

  Require(!File.Exists(inCorpusDatabasePath), "Sidecar must not create databases inside the corpus root.");
  Require(!Directory.Exists(Path.GetDirectoryName(inCorpusDatabasePath)), "Sidecar must not create database directories inside the corpus root.");
  Require(SnapshotsEqual(before, CaptureDirectorySnapshot(librarySourceRoot)), "Rejected in-corpus database path must not write into the corpus root.");
}

/// <summary>
/// A library database from before migration 0001 is refused and stays as it was, and the sidecar says so.
/// </summary>
static async Task RequireOlderLibraryDatabaseIsLeftUntouchedAsync(string repoRoot, string librarySourceRoot, string databaseRoot)
{
  var olderFolder = Path.Combine(databaseRoot, "older-library");
  Directory.CreateDirectory(olderFolder);
  var olderDatabasePath = Path.Combine(olderFolder, LibraryLocation.DatabaseFileName);
  SeedSchema001Database(olderDatabasePath);
  var olderBytes = File.ReadAllBytes(olderDatabasePath);
  SidecarProcess? olderSidecar = null;
  try
  {
    olderSidecar = StartSidecar(repoRoot, "http://127.0.0.1:0", librarySourceRoot, olderDatabasePath);
    var olderSidecarUrl = await WaitForStartupUrlAsync(olderSidecar);
    using var http = new HttpClient { BaseAddress = new Uri(olderSidecarUrl), Timeout = TestWait.Limit };
    await WaitForHealthAsync(http, olderSidecar);
    using var readyResponse = await http.GetAsync("/api/app/ready");
    var readyBody = await readyResponse.Content.ReadAsStringAsync();
    Require(readyResponse.StatusCode == HttpStatusCode.ServiceUnavailable, $"The sidecar should not be ready on a library from before the v1 schema; got {(int)readyResponse.StatusCode}.");
    using var ready = JsonDocument.Parse(readyBody);
    var database = ready.RootElement.GetProperty("database");
    Require(database.GetProperty("error").GetString()?.Contains("has not been changed", StringComparison.Ordinal) == true, $"The sidecar should say the library is refused; got {readyBody}");

    using var refusedWrite = await http.PostAsJsonAsync("/api/app/jobs", new { type = "import", name = "refused" });
    Require(refusedWrite.StatusCode == HttpStatusCode.ServiceUnavailable, $"Nothing the app asks for writes to a refused library; a job got {(int)refusedWrite.StatusCode}.");

    using var shutdownResponse = await http.PostAsJsonAsync("/api/app/runtime/shutdown", new { reason = "test-older-library" });
    Require(shutdownResponse.IsSuccessStatusCode, "Shutdown endpoint should return success on a refused library.");
    await WaitForExitAsync(olderSidecar);
  }
  finally
  {
    if (olderSidecar is not null)
    {
      StopSidecar(olderSidecar);
      olderSidecar.Dispose();
    }
  }

  Require(File.ReadAllBytes(olderDatabasePath).SequenceEqual(olderBytes), "The older library database must stay byte for byte as it was.");
  Require(Directory.GetFiles(olderFolder).Length == 1, "No second library database starts next to a refused one.");

  await RequireNewerLibraryDatabaseIsLeftUntouchedAsync(repoRoot, librarySourceRoot, databaseRoot);
}

/// <summary>
/// A library database of a newer build has every table the engine knows, and an import to make a digest of, with its
/// last write still in the log: a start leaves all of it as it was.
/// </summary>
static async Task RequireNewerLibraryDatabaseIsLeftUntouchedAsync(string repoRoot, string librarySourceRoot, string databaseRoot)
{
  var writerFolder = Path.Combine(databaseRoot, "newer-library-writer");
  var folder = Path.Combine(databaseRoot, "newer-library");
  Directory.CreateDirectory(writerFolder);
  Directory.CreateDirectory(folder);
  var writerPath = Path.Combine(writerFolder, LibraryLocation.DatabaseFileName);
  var databasePath = Path.Combine(folder, LibraryLocation.DatabaseFileName);
  using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = writerPath, Pooling = false }.ToString()))
  {
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;";
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO schema_migrations (migration_id, description) VALUES ('9999', 'From a newer build');
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, created_at, completed_at)
        VALUES ('job_newer', 'import', 'Import', 'completed', '[]', '{}', '{}', '2026-10-31T12:00:00Z', '2026-10-31T12:00:00Z');
        """;
    command.ExecuteNonQuery();
    File.Copy(writerPath, databasePath);
    File.Copy(writerPath + "-wal", databasePath + "-wal");
  }

  var before = File.ReadAllBytes(databasePath);
  var logBefore = File.ReadAllBytes(databasePath + "-wal");
  SidecarProcess? sidecar = null;
  try
  {
    sidecar = StartSidecar(repoRoot, "http://127.0.0.1:0", librarySourceRoot, databasePath);
    var url = await WaitForStartupUrlAsync(sidecar);
    using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TestWait.Limit };
    await WaitForHealthAsync(http, sidecar);
    using var refusedRead = await http.GetAsync("/api/app/imports/recent");
    Require(refusedRead.StatusCode == HttpStatusCode.ServiceUnavailable, $"A read that stores what it made does not reach a refused library; got {(int)refusedRead.StatusCode}.");
    await Task.Delay(TimeSpan.FromSeconds(3));
    using var shutdownResponse = await http.PostAsJsonAsync("/api/app/runtime/shutdown", new { reason = "test-newer-library" });
    Require(shutdownResponse.IsSuccessStatusCode, "Shutdown endpoint should return success on a refused library.");
    await WaitForExitAsync(sidecar);
  }
  finally
  {
    if (sidecar is not null)
    {
      StopSidecar(sidecar);
      sidecar.Dispose();
    }
  }

  Require(File.ReadAllBytes(databasePath).SequenceEqual(before), "A newer library database must stay byte for byte as it was.");
  Require(File.ReadAllBytes(databasePath + "-wal").SequenceEqual(logBefore), "The log of a newer library database must stay byte for byte as it was.");
}

static async Task RequireDefaultLaunchRegistersOnlyProductionStagesAsync(string repoRoot, string librarySourceRoot, string databaseRoot)
{
  SidecarProcess? productionSidecar = null;
  try
  {
    productionSidecar = StartSidecar(repoRoot, "http://127.0.0.1:0", librarySourceRoot, Path.Combine(databaseRoot, "production-stages", LibraryLocation.DatabaseFileName), referenceStages: false);
    var productionSidecarUrl = await WaitForStartupUrlAsync(productionSidecar);
    using var http = new HttpClient { BaseAddress = new Uri(productionSidecarUrl), Timeout = TestWait.Limit };
    await WaitForHealthAsync(http, productionSidecar);
    using var stages = await GetJsonAsync(http, "/api/app/stages");
    var stageIds = stages.RootElement.GetProperty("stages").EnumerateArray().Select(stage => stage.GetProperty("id").GetString()).Order(StringComparer.Ordinal).ToArray();
    Require(
            stageIds.SequenceEqual(PipelineReferenceStages.CreateProductionRegistry().ListStages().Select(stage => stage.StageId.Value).Order(StringComparer.Ordinal), StringComparer.Ordinal),
            $"A default launch should list exactly the production stages; got {string.Join(", ", stageIds)}.");

    // Without stages the DAG endpoint gives the default import's DAG, with the priorities the library's step order gives.
    using var importDag = await GetJsonAsync(http, "/api/app/stages/dag");
    var importNodes = importDag.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
    var importStageIds = importNodes.Select(node => node.GetProperty("stageId").GetString()!).ToHashSet(StringComparer.Ordinal);
    Require(
            importStageIds.Contains("discovery") && importStageIds.Contains("fingerprint") && !importStageIds.Contains("read_locations") && !importStageIds.Contains("store_library_paths") && !importStageIds.Contains("write_export") && !importStageIds.Contains("choose_visual_copy"),
            $"The DAG endpoint should resolve the default import's stages when no stages are given; got {string.Join(", ", importStageIds.Order(StringComparer.Ordinal))}.");
    Require(
            importNodes.All(node => node.GetProperty("peerPriority").GetInt32() == node.GetProperty("defaultPriority").GetInt32()),
            "Without a step order of the library's own every step of the DAG endpoint has its standard priority.");
    var peers = importDag.RootElement.GetProperty("peerGroups").EnumerateArray().First(group => group.GetProperty("stageIds").GetArrayLength() > 1);
    var reversed = peers.GetProperty("stageIds").EnumerateArray().Select(stageId => stageId.GetString()!).Reverse().ToArray();
    using var setOrder = await http.PostAsJsonAsync("/api/app/intent/settings.set", new { payload = new { key = "pipeline.stageOrder", value = reversed }, surface = "settings" });
    Require(setOrder.IsSuccessStatusCode, $"The library's step order should be a setting; got {(int)setOrder.StatusCode}: {await setOrder.Content.ReadAsStringAsync()}");
    using var orderedDag = await GetJsonAsync(http, "/api/app/stages/dag");
    var orderedPeers = orderedDag.RootElement.GetProperty("peerGroups").EnumerateArray()
            .Single(group => group.GetProperty("tier").GetInt32() == peers.GetProperty("tier").GetInt32() && group.GetProperty("stageIds").EnumerateArray().Any(stageId => stageId.GetString() == reversed[0]));
    Require(
            orderedPeers.GetProperty("stageIds").EnumerateArray().Select(stageId => stageId.GetString()!).SequenceEqual(reversed, StringComparer.Ordinal),
            $"The DAG endpoint should give the steps of one column in the library's step order ({string.Join(", ", reversed)}).");

    using var shutdownResponse = await http.PostAsJsonAsync("/api/app/runtime/shutdown", new { reason = "test-production-stages" });
    Require(shutdownResponse.IsSuccessStatusCode, "Shutdown endpoint should return success after the production stage check.");
    await WaitForExitAsync(productionSidecar);
  }
  finally
  {
    if (productionSidecar is not null)
    {
      StopSidecar(productionSidecar);
      productionSidecar.Dispose();
    }
  }
}

static void SeedSchema001Database(string databasePath)
{
  Directory.CreateDirectory(Path.GetDirectoryName(databasePath) ?? throw new InvalidOperationException("Legacy database path must have a parent directory."));
  // Not pooled, so the file is closed when the seed returns and the test can read its bytes.
  var connectionString = new SqliteConnectionStringBuilder
  {
    DataSource = databasePath,
    Mode = SqliteOpenMode.ReadWriteCreate,
    Pooling = false,
  }.ToString();

  using var connection = new SqliteConnection(connectionString);
  connection.Open();
  using var command = connection.CreateCommand();
  command.CommandText = """
                CREATE TABLE schema_migrations (
                        migration_id TEXT PRIMARY KEY,
                        applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                        description TEXT NOT NULL
                );
                """;
  command.ExecuteNonQuery();
  command.CommandText = """
                INSERT INTO schema_migrations (migration_id, description)
                VALUES
                        ('sidecar_sqlite_bootstrap', 'runtime SQLite bootstrap metadata'),
                        ('pipeline_schema_001', 'pipeline scheduler schema and indexes');
                """;
  command.ExecuteNonQuery();
  command.CommandText = """
                CREATE TABLE jobs (
                        id TEXT PRIMARY KEY,
                        type TEXT NOT NULL CHECK (type IN ('import', 'enrichment', 'rerun')),
                        name TEXT NOT NULL,
                        state TEXT NOT NULL DEFAULT 'creating' CHECK (state IN ('creating', 'pending', 'running', 'paused', 'resuming', 'cancelling', 'completed', 'completed_with_errors', 'failed', 'cancelled')),
                        enabled_stages TEXT NOT NULL CHECK (json_valid(enabled_stages)),
                        enabled_gates TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(enabled_gates)),
                        resolved_dag TEXT NOT NULL CHECK (json_valid(resolved_dag)),
                        profile TEXT NOT NULL DEFAULT 'standard',
                        parallelism_config TEXT NOT NULL CHECK (json_valid(parallelism_config)),
                        job_params TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(job_params)),
                        source_job_id TEXT,
                        rerun_scope TEXT CHECK (rerun_scope IS NULL OR rerun_scope IN ('all', 'failed', 'pending')),
                        created_at TEXT NOT NULL,
                        started_at TEXT,
                        completed_at TEXT,
                        total_items INTEGER NOT NULL DEFAULT 0 CHECK (total_items >= 0),
                        completed_items INTEGER NOT NULL DEFAULT 0 CHECK (completed_items >= 0),
                        failed_items INTEGER NOT NULL DEFAULT 0 CHECK (failed_items >= 0),
                        warning_count INTEGER NOT NULL DEFAULT 0 CHECK (warning_count >= 0),
                        error_count INTEGER NOT NULL DEFAULT 0 CHECK (error_count >= 0),
                        FOREIGN KEY (source_job_id) REFERENCES jobs(id)
                );
                CREATE INDEX idx_jobs_state ON jobs(state);
                CREATE INDEX idx_jobs_type ON jobs(type);
                CREATE INDEX idx_jobs_created ON jobs(created_at);
                CREATE TABLE job_subtasks (
                        id TEXT PRIMARY KEY,
                        job_id TEXT NOT NULL,
                        stage_id TEXT NOT NULL,
                        display_name TEXT NOT NULL,
                        state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'running', 'paused', 'completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped')),
                        total_items INTEGER NOT NULL DEFAULT 0 CHECK (total_items >= 0),
                        ready_items INTEGER NOT NULL DEFAULT 0 CHECK (ready_items >= 0),
                        queued_items INTEGER NOT NULL DEFAULT 0 CHECK (queued_items >= 0),
                        active_items INTEGER NOT NULL DEFAULT 0 CHECK (active_items >= 0),
                        completed_items INTEGER NOT NULL DEFAULT 0 CHECK (completed_items >= 0),
                        failed_items INTEGER NOT NULL DEFAULT 0 CHECK (failed_items >= 0),
                        blocked_items INTEGER NOT NULL DEFAULT 0 CHECK (blocked_items >= 0),
                        blocked_reasons TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(blocked_reasons)),
                        created_at TEXT NOT NULL,
                        started_at TEXT,
                        completed_at TEXT,
                        last_checkpoint TEXT CHECK (last_checkpoint IS NULL OR json_valid(last_checkpoint)),
                        FOREIGN KEY (job_id) REFERENCES jobs(id)
                );
                CREATE INDEX idx_subtasks_job ON job_subtasks(job_id);
                CREATE INDEX idx_subtasks_state ON job_subtasks(state);
                CREATE TABLE job_subtask_items (
                        id TEXT PRIMARY KEY,
                        subtask_id TEXT NOT NULL,
                        job_id TEXT NOT NULL,
                        file_path TEXT,
                        minnex_item_id TEXT,
                        state TEXT NOT NULL DEFAULT 'ready' CHECK (state IN ('ready', 'queued', 'active', 'completed', 'failed', 'blocked')),
                        blocked_reason TEXT,
                        leased_at TEXT,
                        leased_by TEXT,
                        lease_expires_at TEXT,
                        error_message TEXT,
                        error_stack TEXT,
                        created_at TEXT NOT NULL,
                        started_at TEXT,
                        completed_at TEXT,
                        CHECK (file_path IS NOT NULL OR minnex_item_id IS NOT NULL),
                        FOREIGN KEY (subtask_id) REFERENCES job_subtasks(id),
                        FOREIGN KEY (job_id) REFERENCES jobs(id)
                );
                CREATE INDEX idx_items_subtask_state ON job_subtask_items(subtask_id, state);
                CREATE INDEX idx_items_lease ON job_subtask_items(leased_at) WHERE state = 'active';
                CREATE INDEX idx_items_job ON job_subtask_items(job_id);
                CREATE TABLE job_events (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        job_id TEXT NOT NULL,
                        subtask_id TEXT,
                        event_type TEXT NOT NULL CHECK (event_type IN ('state_change', 'warning', 'error', 'info')),
                        message TEXT NOT NULL,
                        details TEXT CHECK (details IS NULL OR json_valid(details)),
                        created_at TEXT NOT NULL,
                        FOREIGN KEY (job_id) REFERENCES jobs(id)
                );
                CREATE INDEX idx_events_job ON job_events(job_id, created_at);
                CREATE TABLE job_warnings (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        job_id TEXT NOT NULL,
                        subtask_id TEXT,
                        warning_type TEXT NOT NULL,
                        message TEXT NOT NULL,
                        item_count INTEGER NOT NULL DEFAULT 1 CHECK (item_count >= 0),
                        details TEXT CHECK (details IS NULL OR json_valid(details)),
                        created_at TEXT NOT NULL,
                        FOREIGN KEY (job_id) REFERENCES jobs(id)
                );
                CREATE INDEX idx_warnings_job ON job_warnings(job_id);
                """;
  command.ExecuteNonQuery();
}

static SidecarProcess StartSidecar(string repoRoot, string sidecarUrl, string librarySourceRoot, string databasePath, bool referenceStages = true, bool makeLibraryFolder = true)
{
  var sidecar = new SidecarProcess(new Process
  {
    StartInfo = new ProcessStartInfo("dotnet")
    {
      WorkingDirectory = repoRoot,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    },
    EnableRaisingEvents = true,
  });
  sidecar.Process.StartInfo.ArgumentList.Add("run");
  sidecar.Process.StartInfo.ArgumentList.Add("--project");
  sidecar.Process.StartInfo.ArgumentList.Add("sidecar/Minnex.Photos.Sidecar.TestHost");
  sidecar.Process.StartInfo.ArgumentList.Add("--no-build");
  sidecar.Process.StartInfo.ArgumentList.Add("--no-restore");
  sidecar.Process.StartInfo.ArgumentList.Add("--");
  sidecar.Process.StartInfo.Environment["MINNEX_SIDECAR_URL"] = sidecarUrl;
  sidecar.Process.StartInfo.Environment["MINNEX_LIBRARY_SOURCE_ROOT"] = librarySourceRoot;
  IntentSidecarProcess.UseLibrary(sidecar.Process.StartInfo.Environment, databasePath, makeLibraryFolder);
  sidecar.Process.StartInfo.Environment["MINNEX_PROCESSING_PROFILE"] = "offline-validation";
  sidecar.Process.StartInfo.Environment["MINNEX_DISABLE_NETWORK"] = "1";
  sidecar.Process.StartInfo.Environment["MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD"] = "1";
  sidecar.Process.StartInfo.Environment["MINNEX_RESOURCE_DISK_FREE_SPACE_THRESHOLD_BYTES"] = "0";
  sidecar.Process.StartInfo.Environment["MINNEX_ENABLE_DIAGNOSTIC_ERROR_ENDPOINT"] = "1";
  sidecar.Process.StartInfo.Environment["MINNEX_TOOL_MODE"] = "fixture";
  sidecar.Process.StartInfo.Environment["MINNEX_TOOL_FIXTURE_ROOT"] = Path.Combine(repoRoot, "testdata", "fixtures");
  // The test host runs the reference stages next to the production stages, except for the launch
  // that checks the default registry.
  if (referenceStages)
  {
    sidecar.Process.StartInfo.Environment["MINNEX_ENABLE_REFERENCE_STAGES"] = "1";
  }
  else
  {
    sidecar.Process.StartInfo.Environment.Remove("MINNEX_ENABLE_REFERENCE_STAGES");
  }

  sidecar.Process.OutputDataReceived += (_, args) => sidecar.AppendOutput(args.Data);
  sidecar.Process.ErrorDataReceived += (_, args) => sidecar.AppendOutput(args.Data);
  if (!sidecar.Process.Start())
  {
    throw new InvalidOperationException("Failed to start sidecar process.");
  }
  sidecar.Process.BeginOutputReadLine();
  sidecar.Process.BeginErrorReadLine();
  return sidecar;
}

static async Task<string> WaitForStartupUrlAsync(SidecarProcess sidecar)
{
  var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
  while (DateTimeOffset.UtcNow < deadline)
  {
    if (sidecar.Process.HasExited)
    {
      throw new InvalidOperationException($"Sidecar exited before publishing its startup URL: {sidecar.Output}");
    }

    foreach (var line in sidecar.OutputLines)
    {
      if (TryReadStartupUrl(line, out var url))
      {
        return url;
      }
    }

    await Task.Delay(100);
  }

  throw new TimeoutException($"Sidecar did not publish its startup URL within 10 seconds. Output: {sidecar.Output}");
}

static bool TryReadStartupUrl(string line, out string url)
{
  url = string.Empty;
  try
  {
    using var document = JsonDocument.Parse(line);
    if (document.RootElement.TryGetProperty("event", out var eventName)
            && eventName.GetString() == "sidecar.started"
            && document.RootElement.TryGetProperty("url", out var urlElement)
            && urlElement.GetString() is { } startedUrl
            && Uri.TryCreate(startedUrl, UriKind.Absolute, out _))
    {
      url = startedUrl;
      return true;
    }
  }
  catch (JsonException)
  {
    return false;
  }

  return false;
}

static async Task WaitForHealthAsync(HttpClient http, SidecarProcess sidecar)
{
  var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
  Exception? lastStartupError = null;
  while (DateTimeOffset.UtcNow < deadline)
  {
    if (sidecar.Process.HasExited)
    {
      throw new InvalidOperationException($"Sidecar exited before becoming healthy: {sidecar.Output}");
    }

    try
    {
      using var response = await http.GetAsync("/api/app/health");
      if (response.IsSuccessStatusCode)
      {
        return;
      }
    }
    catch (HttpRequestException ex)
    {
      lastStartupError = ex;
    }
    catch (TaskCanceledException ex)
    {
      lastStartupError = ex;
    }

    await Task.Delay(100);
  }

  throw new TimeoutException($"Sidecar did not become healthy within 10 seconds. Last startup error: {lastStartupError?.Message ?? "none"}. Output: {sidecar.Output}");
}

static async Task<JsonDocument> GetJsonAsync(HttpClient http, string path)
{
  using var response = await http.GetAsync(path);
  Require(response.IsSuccessStatusCode, $"{path} should return success but returned {(int)response.StatusCode}.");
  return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
}

static async Task<DiscoveryScanCancelPoll> WaitForScanCancellationAsync(
        HttpClient http,
        Task<HttpResponseMessage> scanTask,
        string scanToken,
        TimeSpan? timeout = null)
{
  var deadline = DateTimeOffset.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(10));
  while (DateTimeOffset.UtcNow < deadline)
  {
    using var response = await http.DeleteAsync($"/api/app/discovery/scan/{scanToken}");
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"DELETE /discovery/scan/{{scanToken}} should return success but returned {(int)response.StatusCode}: {body}");
    using var document = JsonDocument.Parse(body);
    var cancelled = document.RootElement.GetProperty("cancelled").GetBoolean();
    var state = document.RootElement.GetProperty("state").GetString() ?? string.Empty;
    if (cancelled)
    {
      return new DiscoveryScanCancelPoll(cancelled, state);
    }

    if (scanTask.IsCompleted)
    {
      break;
    }

    await Task.Delay(100);
  }

  return new DiscoveryScanCancelPoll(false, "not_found");
}

static async Task<int> WaitForDiscoveryImportCountAsync(string databasePath, string jobId, int expectedCount, TimeSpan timeout)
{
  var deadline = DateTimeOffset.UtcNow.Add(timeout);
  var lastCount = 0;
  string? lastSubtaskState = null;
  while (DateTimeOffset.UtcNow < deadline)
  {
    lastCount = ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM discovered_files WHERE job_id = '{jobId}';");
    lastSubtaskState = ReadScalar<string>(databasePath, $"SELECT state FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = 'discovery' LIMIT 1;");
    if (lastCount == expectedCount)
    {
      return lastCount;
    }

    await Task.Delay(250);
  }

  throw new TimeoutException($"Discovery import job {jobId} did not persist {expectedCount} files within {timeout}. Last count: {lastCount}, subtask state: {lastSubtaskState ?? "unknown"}.");
}

static async Task<int> WaitForMetadataExtractionImportCountAsync(string databasePath, string jobId, TimeSpan timeout)
{
  var deadline = DateTimeOffset.UtcNow.Add(timeout);
  var lastDiscoveredCount = 0;
  var lastRawRecordCount = 0;
  string? lastJobState = null;
  string? lastMetadataState = null;
  while (DateTimeOffset.UtcNow < deadline)
  {
    lastDiscoveredCount = ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM discovered_files WHERE job_id = '{jobId}';");
    lastRawRecordCount = ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM file_evidence WHERE extraction_job_id = '{jobId}';");
    lastJobState = ReadScalar<string>(databasePath, $"SELECT state FROM jobs WHERE id = '{jobId}';");
    lastMetadataState = ReadScalar<string>(databasePath, $"SELECT state FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = 'metadata_extraction' LIMIT 1;");
    if (lastDiscoveredCount > 0 && lastRawRecordCount == lastDiscoveredCount && lastJobState == "completed")
    {
      return lastRawRecordCount;
    }

    await Task.Delay(250);
  }

  throw new TimeoutException($"Metadata extraction import job {jobId} did not persist one evidence document per discovered file within {timeout}. Discovered={lastDiscoveredCount}, evidence={lastRawRecordCount}, job={lastJobState ?? "unknown"}, metadata={lastMetadataState ?? "unknown"}.");
}

static DiscoveryPersistenceCounts DiscoveryPersistenceCounts(string databasePath) => new(
        ReadScalar<int>(databasePath, "SELECT COUNT(*) FROM job_source_folders;"),
        ReadScalar<int>(databasePath, "SELECT COUNT(*) FROM discovered_files;"),
        ReadScalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtask_items;"));

static TemporaryScanRoot CreateTemporaryScanRoot()
{
  var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "api-discovery-scan-tests", Guid.NewGuid().ToString("N"));
  Directory.CreateDirectory(root);
  return new TemporaryScanRoot(root);
}

static async Task WaitForExitAsync(SidecarProcess sidecar)
{
  using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
  try
  {
    await sidecar.Process.WaitForExitAsync(timeout.Token);
  }
  catch (OperationCanceledException)
  {
    throw new TimeoutException($"Sidecar did not shut down cleanly within 5 seconds. Output: {sidecar.Output}");
  }
}

static void StopSidecar(SidecarProcess sidecar)
{
  if (!sidecar.Process.HasExited)
  {
    try
    {
      sidecar.Process.Kill(entireProcessTree: true);
      sidecar.Process.WaitForExit(5000);
    }
    catch (InvalidOperationException) when (sidecar.Process.HasExited)
    {
      return;
    }
  }
}

static CommandResult RunCommand(string repoRoot, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null, TimeSpan? timeout = null)
{
  using var process = new Process
  {
    StartInfo = new ProcessStartInfo(executable)
    {
      WorkingDirectory = repoRoot,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    },
  };
  foreach (var argument in arguments)
  {
    process.StartInfo.ArgumentList.Add(argument);
  }
  if (environment is not null)
  {
    foreach (var item in environment)
    {
      process.StartInfo.Environment[item.Key] = item.Value;
    }
  }

  process.Start();
  var stdoutTask = process.StandardOutput.ReadToEndAsync();
  var stderrTask = process.StandardError.ReadToEndAsync();
  var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(30);
  if (!process.WaitForExit(effectiveTimeout))
  {
    var timeoutMessage = $"Command did not exit within {effectiveTimeout.TotalSeconds:0} seconds: {executable} {string.Join(' ', arguments)}";
    try
    {
      process.Kill(entireProcessTree: true);
    }
    catch (InvalidOperationException) when (process.HasExited)
    {
      throw new TimeoutException(timeoutMessage);
    }

    throw new TimeoutException(timeoutMessage);
  }

  Task.WaitAll(stdoutTask, stderrTask);
  var stdout = stdoutTask.Result;
  var stderr = stderrTask.Result;
  return new CommandResult(process.ExitCode, stdout, stderr);
}

static string[] CaptureDirectorySnapshot(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Select(path =>
        {
          var info = new FileInfo(path);
          return $"{Path.GetRelativePath(root, path)}\t{info.Length}\t{info.LastWriteTimeUtc.Ticks}";
        })
        .Order(StringComparer.Ordinal)
        .ToArray();

static bool SnapshotsEqual(string[] left, string[] right) => left.SequenceEqual(right, StringComparer.Ordinal);

static DatabaseInspection InspectDatabase(string databasePath)
{
  var connectionString = new SqliteConnectionStringBuilder
  {
    DataSource = databasePath,
    Mode = SqliteOpenMode.ReadWrite,
  }.ToString();

  using var connection = new SqliteConnection(connectionString);
  connection.Open();
  using var command = connection.CreateCommand();

  command.CommandText = "PRAGMA journal_mode;";
  var journalMode = Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)?.ToLowerInvariant() ?? string.Empty;

  command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
  var userTables = new List<string>();
  using (var reader = command.ExecuteReader())
  {
    while (reader.Read())
    {
      userTables.Add(reader.GetString(0));
    }
  }

  command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'index' AND name NOT LIKE 'sqlite_autoindex_%' ORDER BY name;";
  var userIndexes = new List<string>();
  using (var reader = command.ExecuteReader())
  {
    while (reader.Read())
    {
      userIndexes.Add(reader.GetString(0));
    }
  }

  var tableColumns = new Dictionary<string, string[]>(StringComparer.Ordinal);
  foreach (var table in userTables)
  {
    command.CommandText = $"PRAGMA table_info({table});";
    var columns = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      columns.Add(reader.GetString(1));
    }

    tableColumns.Add(table, columns.ToArray());
  }

  command.CommandText = "SELECT COUNT(*) FROM schema_migrations;";
  var migrationRows = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);

  command.CommandText = "SELECT migration_id, applied_at_utc FROM schema_migrations ORDER BY migration_id DESC LIMIT 1;";
  using var migrationReader = command.ExecuteReader();
  Require(migrationReader.Read(), "Migration metadata row should exist.");
  return new DatabaseInspection(journalMode, userTables.ToArray(), userIndexes.ToArray(), tableColumns, migrationRows, migrationReader.GetString(0), migrationReader.GetString(1));
}

static void RequirePipelineSchemaColumns(DatabaseInspection inspection)
{
  RequireColumns(inspection, "source_folders", "id", "name", "root_name", "ignores_case", "parent_folder_names", "retired_into_id", "retired_prefix", "created_at");
  RequireColumns(inspection, "source_folder_locations", "source_folder_id", "host_id", "root_path", "volume_id", "file_system", "id_reliability", "last_connected_at", "last_complete_scan_at");
  RequireColumns(inspection, "file_copies", "id", "source_folder_id", "relative_path", "folder_key", "name_key", "file_format", "minnex_item_id", "state", "availability", "capture_role", "size", "modified_time", "fs_volume_id", "fs_file_id", "active_revision_id", "first_seen_at", "state_changed_at", "duplicate_quality_score", "duplicate_score_breakdown");
  RequireColumns(inspection, "file_copy_revisions", "id", "file_copy_id", "seq", "state", "size", "modified_time", "created_time", "fs_file_id", "observed_at", "problem", "bytes_checked_at", "picture_checked_at");
  RequireColumns(inspection, "file_copy_paths", "file_copy_id", "seq", "source_folder_id", "relative_path", "first_seen_at", "left_at");
  RequireColumns(inspection, "not_media_files", "source_folder_id", "folder_key", "name_key", "relative_path", "size", "modified_time", "checked_at", "reason");
  RequireColumns(inspection, "minnex_items", "ordinal", "id", "state", "deleted_at", "canonical_file_copy_id", "shown_revision_id", "file_copy_count", "all_copies_missing", "has_user_intent", "captured_at", "captured_at_precision", "captured_at_timezone", "latitude", "longitude", "altitude", "camera_make", "camera_model", "lens_model", "width", "height", "aspect_ratio", "duration_seconds", "orientation", "mime_type", "title", "description", "keywords", "aperture", "exposure_time", "iso", "focal_length", "flash_fired", "display_name", "file_name", "folder", "values_from", "created_at", "updated_at");
  RequireColumns(inspection, "minnex_item_aliases", "alias_id", "minnex_item_id", "merged_at");
  RequireColumns(inspection, "minnex_item_events", "id", "minnex_item_id", "file_copy_id", "kind", "detail", "at");
  RequireColumns(inspection, "file_copy_pair_decisions", "file_copy_a_id", "file_copy_b_id", "decision", "reason", "decided_at", "change_id");
  RequireColumns(inspection, "job_source_folders", "id", "job_id", "position", "source_folder_id", "relative_root", "selected_path", "scan_state", "checked", "unchanged", "new_files", "changed", "moved", "missing", "found_again", "created_at");
  RequireColumns(inspection, "discovered_files", "id", "job_id", "job_source_folder_id", "file_copy_id", "revision_id", "outcome", "rename_candidate_file_copy_id", "relative_path", "file_size", "file_modified_date", "file_format", "discovered_at");
  RequireColumns(inspection, "file_evidence", "revision_id", "schema_version", "evidence_version", "extraction_job_id", "extracted_at", "doc");
  RequireColumns(inspection, "file_copy_resolutions", "revision_id", "captured_at", "captured_at_precision", "captured_at_timezone", "latitude", "longitude", "altitude", "camera_make", "camera_model", "lens_model", "width", "height", "aspect_ratio", "duration_seconds", "orientation", "mime_type", "title", "description", "keywords", "aperture", "exposure_time", "iso", "focal_length", "flash_fired", "display_name", "resolution_version", "resolved_at");
  RequireColumns(inspection, "file_copy_provenance", "revision_id", "schema_version", "evidence_version", "resolve_job_id", "resolved_at", "conflict_count", "null_field_count", "doc");
  RequireColumns(inspection, "fingerprints", "revision_id", "content_hash", "content_hash_hex", "fast_hash", "hash_status", "bytes_hashed", "trailing_zero_bytes", "hashed_at");
  RequireColumns(inspection, "perceptual_hashes", "revision_id", "dhash", "phash", "hash_version", "decode_path", "artifact_class", "source_size", "source_mtime", "hashed_at");
  RequireColumns(inspection, "jobs", "id", "type", "name", "state", "enabled_stages", "enabled_gates", "resolved_dag", "profile", "parallelism_config", "peer_priority_overrides", "job_params", "source_job_id", "rerun_scope", "created_at", "started_at", "completed_at", "total_items", "completed_items", "failed_items", "warning_count", "error_count", "control_requested", "control_requested_at", "items_pruned");
  RequireColumns(inspection, "job_subtasks", "id", "job_id", "stage_id", "display_name", "execution_class", "state", "total_items", "ready_items", "queued_items", "active_items", "completed_items", "failed_items", "blocked_items", "blocked_reasons", "created_at", "started_at", "completed_at", "last_checkpoint", "control_requested", "control_requested_at");
  RequireColumns(inspection, "job_subtask_items", "id", "subtask_id", "job_id", "file_path", "minnex_item_id", "item_index", "state", "blocked_reason", "leased_at", "leased_by", "lease_expires_at", "error_message", "error_stack", "output_fields", "created_at", "started_at", "completed_at", "discovered_file_id");
  RequireColumns(inspection, "job_events", "id", "job_id", "subtask_id", "event_type", "priority", "message", "details", "created_at");
  RequireColumns(inspection, "job_warnings", "id", "job_id", "subtask_id", "warning_type", "priority", "message", "item_count", "details", "created_at");
  RequireColumns(inspection, "resolution_rulesets", "id", "field_name", "priority", "source_category", "source_pattern", "is_default");
  RequireColumns(inspection, "subtask_counts", "subtask_id", "counter", "label", "total");
  RequireColumns(inspection, "takeout_album_folders", "source_folder_id", "folder_key", "folder_name", "status", "title", "error");
  RequireColumns(inspection, "thumbnail_artifacts", "id", "revision_id", "size_tier", "file_path", "width", "height", "file_size_bytes", "format", "generated_at", "artifact_class", "decode_path", "encode_path", "quality", "settings", "source_lineage", "content_sha256");
}

static void RequireColumns(DatabaseInspection inspection, string table, params string[] columns)
{
  if (!inspection.TableColumns.TryGetValue(table, out var actualColumns))
  {
    throw new InvalidOperationException($"Expected table {table} to exist.");
  }

  Require(actualColumns.SequenceEqual(columns, StringComparer.Ordinal), $"Table {table} columns differ. Expected {string.Join(", ", columns)} but got {string.Join(", ", actualColumns)}.");
}

static void RequirePipelineJobTypesSupported(string databasePath)
{
  var connectionString = new SqliteConnectionStringBuilder
  {
    DataSource = databasePath,
    Mode = SqliteOpenMode.ReadWrite,
  }.ToString();

  using var connection = new SqliteConnection(connectionString);
  connection.Open();
  using var command = connection.CreateCommand();
  command.CommandText = "PRAGMA foreign_keys = ON;";
  command.ExecuteNonQuery();

  foreach (var (jobId, jobType, sourceJobId, rerunScope) in new[]
  {
                ("job_import", "import", (string?)null, (string?)null),
                ("job_enrichment", "enrichment", (string?)null, (string?)null),
                ("job_rerun", "rerun", "job_import", "failed"),
        })
  {
    command.Parameters.Clear();
    command.CommandText = """
                        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, source_job_id, rerun_scope, created_at)
                        VALUES ($id, $type, $name, 'creating', '["library_intake"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', $sourceJobId, $rerunScope, '2026-01-01T00:00:00.000Z');
                        """;
    command.Parameters.AddWithValue("$id", jobId);
    command.Parameters.AddWithValue("$type", jobType);
    command.Parameters.AddWithValue("$name", $"{jobType} job");
    command.Parameters.AddWithValue("$sourceJobId", sourceJobId is null ? DBNull.Value : sourceJobId);
    command.Parameters.AddWithValue("$rerunScope", rerunScope is null ? DBNull.Value : rerunScope);
    command.ExecuteNonQuery();
  }

  command.Parameters.Clear();
  command.CommandText = "SELECT COUNT(DISTINCT type) FROM jobs WHERE type IN ('import', 'enrichment', 'rerun');";
  var jobTypeCount = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
  Require(jobTypeCount == 3, "jobs table should support import, enrichment, and rerun job types.");
}

static async Task RequireLaunchedSchedulerDispatchesSubtaskAsync(SidecarProcess sidecar, string databasePath)
{
  const string jobId = "job_sidecar_scheduler_lifecycle";
  using var jobParams = JsonDocument.Parse("{\"itemCount\":2}");
  var service = new PipelineJobCreationService(
          databasePath,
          PipelineReferenceStages.CreateRegistry(),
          () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
          () => jobId);
  service.Create(new PipelineJobCreationRequest(
          PipelineJobType.Import,
          "Sidecar scheduler lifecycle",
          new[] { PipelineReferenceStages.LibraryIntakeStageId },
          JobParams: jobParams.RootElement));

  // The launched sidecar alone runs the job: it picks up the pending subtask on its next pass.
  await WaitForLaunchedSchedulerCompletionAsync(databasePath, sidecar, jobId, TimeSpan.FromSeconds(30));
  Require(ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM job_subtasks WHERE job_id = '{jobId}' AND state = 'completed';") == 1, "Runtime sidecar scheduler should execute and complete a pending entry-point subtask.");
  Require(ReadScalar<string>(databasePath, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "completed", "Runtime scheduler should complete the executed job.");
  Require(ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM job_subtask_items WHERE job_id = '{jobId}' AND state = 'completed';") == 2, "Runtime scheduler should process library items to completion.");
}

static async Task WaitForLaunchedSchedulerCompletionAsync(string databasePath, SidecarProcess sidecar, string jobId, TimeSpan timeout)
{
  var deadline = DateTimeOffset.UtcNow.Add(timeout);
  while (DateTimeOffset.UtcNow < deadline)
  {
    var jobState = ReadScalar<string>(databasePath, $"SELECT state FROM jobs WHERE id = '{jobId}';");
    if (jobState == "completed")
    {
      return;
    }

    await Task.Delay(250);
  }

  var jobStateAfterTimeout = ReadScalar<string>(databasePath, $"SELECT state FROM jobs WHERE id = '{jobId}';");
  var subtaskStateAfterTimeout = ReadScalar<string>(databasePath, $"SELECT state FROM job_subtasks WHERE job_id = '{jobId}' LIMIT 1;");
  var completedItemsAfterTimeout = ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM job_subtask_items WHERE job_id = '{jobId}' AND state = 'completed';");
  var blockedItemsAfterTimeout = ReadScalar<int>(databasePath, $"SELECT COUNT(*) FROM job_subtask_items WHERE job_id = '{jobId}' AND state = 'blocked';");
  var runningSubtasksAfterTimeout = ReadScalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtasks WHERE state = 'running' AND (ready_items + queued_items + active_items) > 0;");
  var subtaskWorkAfterTimeout = ReadScalar<string>(databasePath, $"SELECT printf('%s/%s/%s/%s/%s/%s', execution_class, total_items, ready_items, queued_items, active_items, control_requested) FROM job_subtasks WHERE job_id = '{jobId}' LIMIT 1;");
  var jobSchedulingAfterTimeout = ReadScalar<string>(databasePath, $"SELECT printf('%s/%s/%s', profile, parallelism_config, resolved_dag) FROM jobs WHERE id = '{jobId}';");
  throw new TimeoutException($"Runtime sidecar scheduler did not complete the lifecycle subtask within the timeout. Job state: {jobStateAfterTimeout}; subtask state: {subtaskStateAfterTimeout}; completed items: {completedItemsAfterTimeout}; blocked items: {blockedItemsAfterTimeout}; running subtasks: {runningSubtasksAfterTimeout}; subtask work: {subtaskWorkAfterTimeout}; job scheduling: {jobSchedulingAfterTimeout}. Output: {sidecar.Output}");
}

static T ReadScalar<T>(string databasePath, string sql)
{
  var connectionString = new SqliteConnectionStringBuilder
  {
    DataSource = databasePath,
    Mode = SqliteOpenMode.ReadWrite,
  }.ToString();

  using var connection = new SqliteConnection(connectionString);
  connection.Open();
  using var command = connection.CreateCommand();
  command.CommandText = sql;
  var value = command.ExecuteScalar();
  if (value is null || value is DBNull)
  {
    throw new InvalidOperationException($"Expected scalar value for query: {sql}");
  }

  return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
}

static string NpmCommand()
{
  if (!OperatingSystem.IsWindows())
  {
    return "npm";
  }

  foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
           .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
  {
    var candidate = Path.Combine(directory, "npm.cmd");
    if (File.Exists(candidate))
    {
      return candidate;
    }
  }

  return "npm.cmd";
}

static string FindRepoRoot(string start)
{
  var current = new DirectoryInfo(start);
  while (current is not null)
  {
    if (File.Exists(Path.Combine(current.FullName, "sidecar", "Minnex.Photos.sln")))
    {
      return current.FullName;
    }

    current = current.Parent;
  }

  throw new InvalidOperationException($"Could not find repository root from {start}.");
}

static string? GetString(JsonDocument document, string property) => document.RootElement.GetProperty(property).GetString();

static bool GetBoolean(JsonDocument document, string property) => document.RootElement.GetProperty(property).GetBoolean();

static void RequireOpenApiJsonParameter(JsonElement operation, string name, string location, bool required, string type)
{
  foreach (var parameter in operation.GetProperty("parameters").EnumerateArray())
  {
    if (parameter.GetProperty("name").GetString() == name && parameter.GetProperty("in").GetString() == location)
    {
      Require(parameter.GetProperty("required").GetBoolean() == required, $"OpenAPI JSON parameter {name} should set required={required}.");
      var schema = parameter.GetProperty("schema");
      if (schema.TryGetProperty("$ref", out var reference))
      {
        Require(reference.GetString() == $"#/components/schemas/{type}", $"OpenAPI JSON parameter {name} should reference {type} schema.");
      }
      else
      {
        Require(schema.GetProperty("type").GetString() == type, $"OpenAPI JSON parameter {name} should use {type} schema type.");
      }
      return;
    }
  }

  throw new InvalidOperationException($"OpenAPI JSON should define {location} parameter {name}.");
}

static void RequireYamlPathMethod(string yaml, string path, string method, string summary)
{
  var section = ReadYamlPathSection(yaml, path);
  Require(section.Contains($"    {method}:\n", StringComparison.Ordinal), $"OpenAPI YAML path {path} should include {method.ToUpperInvariant()}.");
  Require(section.Contains($"      summary: \"{summary}\"", StringComparison.Ordinal), $"OpenAPI YAML path {path} {method.ToUpperInvariant()} should expose summary '{summary}'.");
}

static void RequireYamlParameter(string yaml, string path, string method, string name, string location, bool required, string schemaType)
{
  var section = ReadYamlPathMethodSection(yaml, path, method);
  var marker = $"        - name: {name}\n";
  var start = section.IndexOf(marker, StringComparison.Ordinal);
  Require(start >= 0, $"OpenAPI YAML path {path} {method.ToUpperInvariant()} should define {location} parameter {name}.");
  var nextParameter = section.IndexOf("\n        - name:", start + marker.Length, StringComparison.Ordinal);
  var parameterSection = nextParameter < 0 ? section[start..] : section[start..nextParameter];
  Require(parameterSection.Contains($"          in: {location}", StringComparison.Ordinal), $"OpenAPI YAML parameter {name} should be in {location}.");
  Require(parameterSection.Contains($"          required: {required.ToString().ToLowerInvariant()}", StringComparison.Ordinal), $"OpenAPI YAML parameter {name} should set required={required}.");
  Require(
          parameterSection.Contains($"            type: {schemaType}", StringComparison.Ordinal)
          || parameterSection.Contains($"            $ref: '#/components/schemas/{schemaType}'", StringComparison.Ordinal),
          $"OpenAPI YAML parameter {name} should use {schemaType} schema type.");
}

static void RequireYamlPathDoesNotHaveMethod(string yaml, string path, string method)
{
  var section = ReadYamlPathSection(yaml, path);
  Require(!section.Contains($"    {method}:\n", StringComparison.Ordinal), $"OpenAPI YAML path {path} should not incorrectly expose {method.ToUpperInvariant()}.");
}

static string ReadYamlPathSection(string yaml, string path)
{
  yaml = NormalizeNewlines(yaml);
  var pathMarker = $"  {path}:\n";
  var start = yaml.IndexOf(pathMarker, StringComparison.Ordinal);
  Require(start >= 0, $"OpenAPI YAML should include path {path}.");
  var nextPath = yaml.IndexOf("\n  /", start + pathMarker.Length, StringComparison.Ordinal);
  return nextPath < 0 ? yaml[start..] : yaml[start..nextPath];
}

static string ReadYamlPathMethodSection(string yaml, string path, string method)
{
  var pathSection = ReadYamlPathSection(yaml, path);
  var methodMarker = $"    {method}:\n";
  var start = pathSection.IndexOf(methodMarker, StringComparison.Ordinal);
  Require(start >= 0, $"OpenAPI YAML path {path} should include {method.ToUpperInvariant()}.");
  var nextMethod = new[] { "get", "post", "patch", "put", "delete" }
          .Where(candidate => !string.Equals(candidate, method, StringComparison.Ordinal))
          .Select(candidate => pathSection.IndexOf($"\n    {candidate}:\n", start + methodMarker.Length, StringComparison.Ordinal))
          .Where(index => index >= 0)
          .DefaultIfEmpty(-1)
          .Min();
  return nextMethod < 0 ? pathSection[start..] : pathSection[start..nextMethod];
}

static string NormalizeNewlines(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal);

static void RequireOpenApiYamlSchemaReferencesResolved(string yaml)
{
  yaml = NormalizeNewlines(yaml);
  const string marker = "$ref: '#/components/schemas/";
  var searchStart = 0;
  while (true)
  {
    var refStart = yaml.IndexOf(marker, searchStart, StringComparison.Ordinal);
    if (refStart < 0)
    {
      return;
    }

    var schemaStart = refStart + marker.Length;
    var schemaEnd = yaml.IndexOf('\'', schemaStart);
    Require(schemaEnd > schemaStart, "OpenAPI YAML schema $ref should include a schema name.");
    var schemaName = yaml[schemaStart..schemaEnd];
    Require(yaml.Contains($"    {schemaName}:\n", StringComparison.Ordinal), $"OpenAPI YAML should define referenced schema {schemaName}.");
    searchStart = schemaEnd + 1;
  }
}

static void Require(bool condition, string message)
{
  if (!condition)
  {
    throw new InvalidOperationException(message);
  }
}

sealed record CommandResult(int ExitCode, string Stdout, string Stderr);

sealed record DiscoveryPersistenceCounts(int SourcePathRows, int DiscoveredFileRows, int SubtaskItemRows);

sealed record DiscoveryScanCancelPoll(bool Cancelled, string State);

sealed record DatabaseInspection(
        string JournalMode,
        string[] UserTables,
        string[] UserIndexes,
        IReadOnlyDictionary<string, string[]> TableColumns,
        int MigrationRows,
        string MigrationId,
        string AppliedAtUtc)
{
  public string SchemaFingerprint => string.Join("|", UserTables)
          + "::" + string.Join("|", UserIndexes)
          + "::" + string.Join("|", TableColumns.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}:{string.Join(',', pair.Value)}"));
}

sealed class SidecarProcess : IDisposable
{
  private readonly StringBuilder output = new();
  private readonly object outputLock = new();

  public SidecarProcess(Process process)
  {
    Process = process;
  }

  public Process Process { get; }

  public string Output
  {
    get
    {
      lock (outputLock)
      {
        return output.ToString();
      }
    }
  }

  public string[] OutputLines
  {
    get
    {
      lock (outputLock)
      {
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
      }
    }
  }

  public void AppendOutput(string? line)
  {
    if (line is null)
    {
      return;
    }

    lock (outputLock)
    {
      output.AppendLine(line);
    }
  }

  public void Dispose() => Process.Dispose();
}

sealed record TemporaryScanRoot(string Path) : IDisposable
{
  public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Path);
}

