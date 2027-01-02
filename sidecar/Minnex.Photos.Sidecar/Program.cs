using System.Diagnostics;
using Minnex.User.Client;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Studio;
using static Minnex.Photos.Sidecar.SidecarApi;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;

// Must run before any HttpClient, SslStream, or WebApplication builder is created.
EngineHost.ConfigureMacOsTls(OperatingSystem.IsMacOS());

const string ServiceName = "Minnex.Photos.Sidecar";
const string RuntimeMode = "desktop-runtime";
const string ApiPrefix = "/api/app";
var readMethods = new[] { HttpMethods.Get, HttpMethods.Head };
var startedAt = DateTimeOffset.UtcNow;
// The production parts, unless a test host set its own before it started the engine.
var composition = SidecarComposition.Current;
// With a command the program is minnex-photos, a client of the running engine.
if (PhotosCli.IsCommand(args))
{
  Console.InputEncoding = new UTF8Encoding(false);
  Console.OutputEncoding = new UTF8Encoding(false);
  return await PhotosCli.RunAsync(args, composition.CredentialStore ?? CredentialStores.ForThisMachine(), Console.In, Console.Out, Console.Error);
}

// The OS gives a free port (surfaces contract); MINNEX_SIDECAR_URL names another address for a developer or a home server.
var bindingUrl = Environment.GetEnvironmentVariable("MINNEX_SIDECAR_URL") ?? EngineLaunch.DefaultUrl;
var externalBindingEnabled = Environment.GetEnvironmentVariable("MINNEX_ALLOW_EXTERNAL_BINDING") == "1";
if (!TryParseBindingUrl(bindingUrl, externalBindingEnabled, out var bindingUri))
{
  Console.Error.WriteLine(externalBindingEnabled
          ? $"Sidecar runtime requires an HTTP binding URL without user-info, path, query, or fragment; got '{bindingUrl}'."
          : $"Sidecar runtime only supports localhost HTTP binding unless MINNEX_ALLOW_EXTERNAL_BINDING=1; got '{bindingUrl}'.");
  return 2;
}

if (args.Contains("--runtime-contract", StringComparer.Ordinal))
{
  Console.WriteLine(JsonSerializer.Serialize(ReadRuntimeContract(bindingUri, composition, args), new JsonSerializerOptions { WriteIndented = true }));
  return 0;
}

// The library folder holds what cannot be made again: ~/Minnex/Photos by the storage contract, unless --data,
// MINNEX_PHOTOS_HOME, MINNEX_HOME or the folder the user chose names another. Never the system temp folder.
EmitStartupStep("library-folder", "Checking library folder...");
var libraryLocation = LibraryLocation.Resolve(DataOptionOf(args));
foreach (var notice in libraryLocation.Notices)
{
  Console.Error.WriteLine(notice);
}

if (libraryLocation.Folders is not { } libraryFolders)
{
  Console.Error.WriteLine(libraryLocation.Problem);
  return 2;
}

// A library folder in the source folders is refused before anything is made there, and one that cannot be made is
// reported: the engine then answers that the library is not ready, and why. A library folder that the user chose and
// that is missing stops the engine, so that an empty one never splits the library.
// The app root unless told: the app's files beside the program, or in the checkout the program was built in.
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINNEX_APP_ROOT")) && AppHosting.FindAppRoot() is { } foundAppRoot)
{
  Environment.SetEnvironmentVariable("MINNEX_APP_ROOT", foundAppRoot);
}

var libraryProblem = LibraryInsideSourceError(libraryFolders.Data, ResolveLibrarySourceRoot());
if (libraryProblem is null)
{
  try
  {
    LibraryLocation.Prepare(libraryFolders);
  }
  catch (Tjalve.Minnex.Storage.DataFolderException ex)
  {
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine("MINNEX_DATA_FOLDER " + JsonSerializer.Serialize(new { code = ex.Code, folder = ex.Folder }));
    return 2;
  }
  catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
  {
    libraryProblem = $"The library folder '{libraryFolders.Data}' could not be made: {ex.Message}";
  }
}

// One engine per library folder on this computer.
Tjalve.Minnex.Storage.AppLock libraryLock;
try
{
  libraryLock = Tjalve.Minnex.Storage.MinnexStorage.AcquireAppLock(LibraryLocation.AppId, libraryFolders.Data, libraryFolders.Paths.State);
}
catch (Tjalve.Minnex.Storage.AppLockedException ex)
{
  // A second start of the app, such as the window after an assistant started the engine, uses the engine that runs.
  if (EngineLaunch.ReadyLineOfRunningEngine(libraryFolders) is { } readyLine)
  {
    Console.WriteLine(readyLine);
    return 0;
  }

  Console.Error.WriteLine(ex.Message);
  return 3;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
  Console.Error.WriteLine($"The engine could not take the lock of the library folder in {libraryFolders.Paths.State}: {ex.Message}");
  return 2;
}

using var libraryLockHeld = libraryLock;

using var nodeLink = new NodeLink();
// An error nobody catches ends the engine: say what it was before it goes.
AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.Error.WriteLine($"The engine stopped on an unhandled error: {e.ExceptionObject}");
var builder = EngineHost.CreateBuilder(args);
// ASP.NET logs each request's address with its query, which can hold the access key.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
// A library served on one address of this computer also listens on loopback, where other programs find it.
// Local loopback launches also open an ephemeral pinned TLS HTTP/2 listener for the desktop UI so SSE streams,
// concurrent thumbnails, and API calls multiplex cleanly without HTTP/1.1 per-origin socket contention.
using var loopbackTls = IsLoopbackHost(bindingUri.Host) && string.Equals(bindingUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
    ? LoopbackTlsCertificate.Create()
    : null;
if (loopbackTls is not null)
{
  builder.WebHost.ConfigureKestrel(kestrel =>
  {
    if (string.Equals(bindingUri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
    {
      kestrel.ListenLocalhost(bindingUri.Port, listenOptions => listenOptions.Protocols = HttpProtocols.Http1);
    }
    else
    {
      var bindIp = IPAddress.TryParse(bindingUri.Host.Trim('[', ']'), out var parsedIp) ? parsedIp : IPAddress.Loopback;
      kestrel.Listen(bindIp, bindingUri.Port, listenOptions => listenOptions.Protocols = HttpProtocols.Http1);
    }

    kestrel.Listen(IPAddress.Loopback, 0, listenOptions =>
    {
      listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
      listenOptions.UseHttps(loopbackTls.Certificate);
    });
  });
}
else
{
  builder.WebHost.UseUrls(IsLoopbackHost(bindingUri.Host) || bindingUri.Host is "0.0.0.0" or "[::]"
      ? new[] { bindingUri.ToString() }
      : new[] { bindingUri.ToString(), $"http://127.0.0.1:{bindingUri.Port}" });
}
var referenceStagesEnabled = composition.ReferenceStages;
builder.Services.AddSingleton<IStageRegistry>(_ => referenceStagesEnabled
        ? PipelineReferenceStages.CreateRegistry()
        : PipelineReferenceStages.CreateProductionRegistry());
builder.Services.AddSingleton<IPipelineHardwareFactsProvider, DefaultPipelineHardwareFactsProvider>();
builder.Services.AddSingleton(serviceProvider => new PipelineParallelismProfileResolver(serviceProvider.GetRequiredService<IPipelineHardwareFactsProvider>()));
var diagnosticsErrorEndpointEnabled = Environment.GetEnvironmentVariable("MINNEX_ENABLE_DIAGNOSTIC_ERROR_ENDPOINT") == "1";
EmitStartupStep("database", "Opening library database...");
var databaseBootstrap = DatabaseBootstrap.Run(
    libraryFolders.DatabasePath,
    libraryProblem,
    EmitStartupStep,
    migrationPaths: Tjalve.Minnex.Storage.MigrationPaths.From(libraryFolders.Paths),
    currentAppVersion: EngineLaunch.Version);
if (!databaseBootstrap.Ready)
{
  Console.Error.WriteLine($"Sidecar runtime database bootstrap failed: {databaseBootstrap.ErrorMessage}");
}

// The previews in the cache folder (or the library folder, when this computer keeps them there), the facets view in
// the cache folder, both moved there once from where an earlier engine kept them; the folders the scans leave out;
// and the warnings about folders that a sync client copies.
var libraryHome = LibraryHome.Start(libraryFolders, databaseBootstrap.Ready ? databaseBootstrap.DatabasePath : null);
foreach (var move in libraryHome.Moves)
{
  Console.WriteLine(JsonSerializer.Serialize(new { @event = "library.files", message = move }));
}

// Where the library is, in the engine's output, for whoever started it.
Console.WriteLine(JsonSerializer.Serialize(new
{
  @event = "library.location",
  folder = libraryHome.Folders.Data,
  source = Tjalve.Minnex.Storage.MinnexStorage.ContractName(libraryHome.Folders.Source),
  cache = libraryHome.Folders.LibraryCache,
  previews = Path.Combine(libraryHome.FilesFolder, ThumbnailCacheRoot.FolderName),
}));

_ = libraryHome.CheckLocationsAsync();
if (databaseBootstrap.Ready)
{
  // Persons made from names in files that an undone import took out, and that nothing else holds, are taken back
  // before people learning reads the library; a check that fails leaves them for the next start.
  try
  {
    var takenBack = ImportUndo.TakeBackOrphanedPersons(databaseBootstrap.DatabasePath);
    if (takenBack > 0)
    {
      Console.WriteLine($"Persons named only in files of undone imports, taken back: {takenBack}.");
    }
  }
  catch (Exception ex)
  {
    Console.Error.WriteLine($"The persons of undone imports could not be checked: {ex.Message}");
  }
}

EmitStartupStep("engine", "Starting background engine...");

var metadataToolAdapterFactory = composition.MetadataTools ?? ProductionMetadataTools();

var (laneBudget, laneBudgetError) = ResolvePipelineLaneBudget();
if (laneBudgetError is not null)
{
  Console.Error.WriteLine(laneBudgetError);
  return 2;
}

// Local models run in one runtime per process with one lane per device: the model stages share
// the graphics adapter's queue, and search queries embed their text on the CPU lane.
ModelRuntime modelRuntime;
try
{
  modelRuntime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment());
}
catch (ArgumentException ex)
{
  Console.Error.WriteLine(ex.Message);
  return 2;
}

builder.Services.AddSingleton(modelRuntime);

var activeLibraryId = "lib_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(libraryFolders.Data)))).ToLowerInvariant()[..16];

FirstRunSetupService? firstRunSetupRef = null;
var nodeFolders = Minnex.Node.Client.MinnexFolders.For("node");
var networkDevices = new NetworkDevicesService(
    libraryFolders.Paths.State,
    composition.NetworkDevicesBackend ?? new SystemNetworkDevicesBackend(
        installedModels: () => modelRuntime.Registry.List().Where(m => m.State == Minnex.Node.Runtime.ModelInstallState.Ready).Select(m => m.DisplayName).ToArray(),
        connectNode: composition.UseNode ? async ct => (await nodeLink.ConnectAsync(ct).ConfigureAwait(false))?.Endpoint : null,
        enabledVisionPacks: async ct =>
        {
          // Read-only: lists packs from the Node that runs now and never starts Node (no sync-over-async).
          string[]? nodePackIds = null;
          if (composition.UseNode)
          {
            var listed = await nodeLink.ListPacksAsync(ct).ConfigureAwait(false);
            nodePackIds = listed.Packs?.Where(p => p.Folder is not null).Select(p => p.Id).ToArray();
          }

          return NodeRemoteControl.ResolveEnabledVisionPacks(
              firstRunSetupRef?.ReadState(),
              modelRuntime.Registry,
              databaseBootstrap.Ready ? databaseBootstrap.DatabasePath : null,
              nodePackIds);
        },
        nodeStateDirectory: nodeFolders.State,
        appsDirectory: nodeFolders.Apps,
        servicesDirectory: nodeFolders.Services,
        probeNode: composition.UseNode ? nodeLink.ProbeEndpointAsync : null),
    activeLibraryId: activeLibraryId);

var computePool = composition.ComputePool ?? (composition.UseNode ? new NodeComputePool(nodeLink, executionPolicy: networkDevices) : null);

var resourceGovernorDefaults = PipelineResourceGovernorOptions.FromEnvironment(Environment.GetEnvironmentVariable);
var pipelineResourceGovernor = new PipelineResourceGovernor(
        resourceGovernorDefaults with
        {
          DiskConstrainedStageIds = new HashSet<StageId>
          {
            PipelineReferenceStages.FingerprintStageId,
            PipelineReferenceStages.GenerateThumbnailsStageId,
          },
          DiskMonitorPath = resourceGovernorDefaults.DiskMonitorPath
                  ?? ThumbnailCacheRoot.Resolve(databaseBootstrap.DatabasePath),
        },
        aiExecutionPolicy: networkDevices,
        hasActiveRemotePool: () => computePool?.IsRemotePoolActive() == true);

// Every transient tool process (magick, ffmpeg, ffprobe, exiftool) holds one slot of
// the governor's shared tool gate while it runs.
Func<CancellationToken, IDisposable> acquireToolSlot = pipelineResourceGovernor.AcquireExternalToolSlot;

// Remove the decode workspaces that an earlier sidecar left in the system temporary directory
// when it was killed. The margin keeps the live workspaces of another running sidecar, which
// exist for one decode only.
var processStartUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime();
var staleFileMargin = TimeSpan.FromMinutes(15);
var staleWorkspaceCutoffUtc = processStartUtc - staleFileMargin;
_ = Task.Run(() => ProductionMediaDecodeAdapter.DeleteStaleWorkspaces(Path.GetTempPath(), staleWorkspaceCutoffUtc));

// Remove the staged tier files that a render of an earlier sidecar left in the thumbnail cache when
// it was killed. The same margin keeps the files of a render that another running sidecar began
// shortly before this one started. A sidecar that restarts right after a crash keeps the crashed
// render's files at first, so a second sweep, once the margin has passed, removes every staged
// file written before this start.
_ = Task.Run(async () =>
{
  var cacheRoot = ThumbnailCacheRoot.Resolve(databaseBootstrap.DatabasePath);
  ThumbnailStagedFiles.DeleteStale(cacheRoot, staleWorkspaceCutoffUtc);
  await Task.Delay(staleFileMargin);
  ThumbnailStagedFiles.DeleteStale(cacheRoot, processStartUtc);
});
// The image readings: their stages, filter dimensions, detail part and intent evidence. Changes
// are published to the engine's change sink once the application has one.
IServiceProvider? applicationServices = null;
// The derivations the engine asks for itself (a copy sweep's new shown revision, new file-name time
// evidence, changed camera rules, tag vectors ready after items were read), each with its reason and
// kept in the library until its job ended; the derivation dispatcher runs them.
var engineDerivations = new EngineDerivationRequests(databaseBootstrap.DatabasePath);
// Previews whose files are gone (an emptied cache folder, a library back from a backup) are made again.
var missingPreviews = new MissingPreviews(databaseBootstrap.DatabasePath, engineDerivations);
var mapPoints = new MapPointIndex(databaseBootstrap.DatabasePath);
IServiceProvider? libraryServices = null;
var placeChanges = new PlaceChangeSink(mapPoints, () => libraryServices?.GetService<ILibraryChangeSink>() ?? applicationServices?.GetService<ILibraryChangeSink>());
var aiFastPath = AiFastPath.Create(databaseBootstrap.DatabasePath, modelRuntime, () => placeChanges, new CopiesAiItemSignals(() => DetectFacesStageExecutor.IsInstalled(modelRuntime)), derivations: engineDerivations, computePool: computePool, aiPolicy: networkDevices);
builder.Services.AddSingleton(aiFastPath);
builder.Services.AddSingleton<IFacetSource>(aiFastPath.FacetSource);
builder.Services.AddSingleton<IMinnexItemDetailPart>(aiFastPath.DetailPart);
// What Apple Photos says about the photos of an osxphotos export: the person's keywords, its own filters and detail part.
builder.Services.AddSingleton<IFacetSource, ApplePhotosFacetSource>();
builder.Services.AddSingleton<IMinnexItemDetailPart>(new ApplePhotosDetailPart(aiFastPath.Vocabularies));
// The Incoming view: arrivals follow the sensitivity assessments; the import digest takes the AI
// readings, places and faces of the job's items.
builder.Services.AddSingleton<IArrivalAssessments, SensitivityArrivalAssessments>();
builder.Services.AddSingleton<IImportDigestPart>(new AiImportDigestPart(aiFastPath.Vocabularies));
builder.Services.AddSingleton<IImportDigestPart, PlacesImportDigestPart>();
builder.Services.AddSingleton<IImportDigestPart>(serviceProvider => new FacesImportDigestPart(serviceProvider.GetService<IArrivalAssessments>()));
builder.Services.AddSingleton<IImportDigestPart, WeatherImportDigestPart>();

// The renders a viewer waits on (display renditions, the editor's previews and versions) share one set of slots.
var interactiveRenders = new InteractiveRenderGate();
// The edited versions of photos: crop, rotate and exposure in libvips, kept in the library folder; the originals are only read.
var derivatives = new DerivativeStore(databaseBootstrap.DatabasePath, new DerivativeEditor(databaseBootstrap.DatabasePath, MediaDecodeComposition.CreateProduction(), interactiveRenders));
builder.Services.AddSingleton(derivatives);
// The jobs Photos runs on Minnex Studio live in the library; a result that waits for the user's word is a file of the derivatives folder.
var studioJobStore = new Minnex.Photos.Sidecar.Studio.StudioJobStore(databaseBootstrap.DatabasePath);
// The files of versions removed a day ago, or that no row names, go at the start and every few hours after it.
_ = Task.Run(async () =>
{
  using var _ = PipelineSqlite.BeginBackgroundScope();
  using var every = new PeriodicTimer(TimeSpan.FromHours(6));
  do
  {
    try
    {
      derivatives.Sweep();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
    {
      Console.Error.WriteLine($"The derivatives could not be swept: {ex.Message}");
    }
  }
  while (await every.WaitForNextTickAsync());
});

// One intent service for the intent routes and the minnex item service, which carries intent
// through the merges it makes; the intent service moves file copies through the identity records.
var (intentService, minnexItemService) = LibraryIdentityIntent.Create(
        databaseBootstrap.DatabasePath,
        LibraryHost.Id,
        renderer: derivatives,
        studio: studioJobStore,
        evidence: new CombinedIntentEvidence(new IIntentEvidence[] { new PlaceIntentEvidence(), new PeopleIntentEvidence(), aiFastPath.Evidence, new CopiesIntentEvidence() }));
// Face learning for the whole library, in memory: the face sweeps keep it current and the people
// queries read it; it follows the intent change feed so answers are learned at once, and creates
// the persons that names in files call for through the intent service.
var peopleService = new PeopleService(databaseBootstrap.DatabasePath) { Intent = intentService };
var copyCaptures = new EvidenceFileCopyCaptureSource();
// The pick scores, sharpness and faces that stack covers, look-alike evidence and the compare view read.
var itemReadings = new StoredItemReadings(aiFastPath.Statistics);
builder.Services.AddSingleton<IItemReadings>(itemReadings);

// One geodata service for the geodata routes and the place stages, and one map index that the
// place stages keep current. Stages publish their changes through the library's change sink and
// read the other features' place evidence from the services registered once the app is built.
// The detailed map of the areas around photos that no map pack draws at street level is downloaded by the engine, after
// the user's yes, into the state folder of this computer; the geodata reads it with the packs.
var networkEnabled = Environment.GetEnvironmentVariable("MINNEX_DISABLE_NETWORK") != "1";
var packManager = composition.PackManager ?? new NodePackManager(nodeLink, composition.UseNode, libraryHome);
DetailedMaps? detailedMaps = null;
SetupStatus? setupStatusRef = null;
var geodata = new GeodataService(GeodataOptions.Of(() => !composition.UseNode ? new GeodataFolders() : nodeLink.InstalledPacks() is { } packs ? GeodataFolders.OfPacks(packs) : null) with
{
  DetailFolder = () => detailedMaps?.Folder,
});
var countryGazetteers = new CountryGazetteerSync(
    databaseBootstrap.DatabasePath,
    geodata,
    packManager,
    networkEnabled: networkEnabled,
    readHomeCountry: () => CountryGazetteers.ReadHomeCountry(databaseBootstrap.DatabasePath),
    onPacksInstalled: async cancellationToken =>
    {
      // Refresh geodata so newly installed country gazetteers load immediately and re-name matching photos.
      setupStatusRef?.Forget();
      geodata.Refresh();
      await geodata.Namer.WaitAsync(cancellationToken).ConfigureAwait(false);
      PlacesNamedAgain.Request(databaseBootstrap.DatabasePath, geodata, engineDerivations);
      _ = Task.Run(async () =>
      {
        try
        {
          (await geodata.Addresses.ConfigureAwait(false))?.PrepareSearch();
          (await geodata.PlaceNames.ConfigureAwait(false))?.PrepareSearch();
        }
        catch (Exception ex)
        {
          Console.Error.WriteLine($"Geodata search warm-up after gazetteer install failed: {ex.Message}");
        }
      });
    });
detailedMaps = new DetailedMaps(
    libraryFolders.DetailedMaps,
    databaseBootstrap.DatabasePath,
    geodata,
    networkEnabled ? new HttpClient { Timeout = TimeSpan.FromMinutes(5) } : null,
    downloaded: async _ =>
    {
      // The new version is read at once, and the photos in its new areas are named again from it.
      geodata.RefreshDetail();
      await geodata.Namer.ConfigureAwait(false);
      PlacesNamedAgain.Request(databaseBootstrap.DatabasePath, geodata, engineDerivations);
    },
    gazetteers: countryGazetteers);
// The home subdivision of the calendars: the county of the nearest Norwegian address, else the admin-1 region.
// A request to name places again makes no job for the photos an earlier job has named from the geodata of now.
engineDerivations.StillNeeded = (derivation, reason, minnexItemIds) =>
    PlacesNamedAgain.StillNeeded(databaseBootstrap.DatabasePath, geodata, derivation, reason, minnexItemIds);
var calendarRegions = Minnex.Photos.Sidecar.Stories.CalendarRegions.FromGeodata(geodata);
Func<IPlaceInferenceSources?> placeSources = () => libraryServices?.GetService<IPlaceInferenceSources>();
builder.Services.AddSingleton(geodata);
builder.Services.AddSingleton(mapPoints);
builder.Services.AddSingleton<IFacetSource, PlaceFacetSource>();
builder.Services.AddSingleton<IFacetSource, HomeFacetSource>();
builder.Services.AddSingleton<IMinnexItemDetailPart, PlaceDetailPart>();
builder.Services.AddSingleton<IPlaceInferenceSources, LibraryPlaceSources>();
// The tool that writes the merged metadata into each file an export copies: one exiftool process of its own, stopped
// after the scheduler when the engine stops.
var exportToolLauncher = new DefaultExternalProcessLauncher();
var exportTagWriter = new ExiftoolWriteAdapter(exportToolLauncher, new MetadataToolLocator(exportToolLauncher), MetadataExtractionToolOptions.FromEnvironment(Environment.GetEnvironmentVariable));
// One writer for the write stage and for the export preview, which compares a file already in the target folder with
// the file the stage would write.
var exportFileWriter = new ExportMetadataWriter(databaseBootstrap.DatabasePath, exportTagWriter, MediaFormatCatalog.CreateDefault(), placeSources, aiFastPath.Vocabularies);
// The library view that every library query reads. The feed is the engine's one change sink: stages,
// sweeps and user intent publish the minnex items whose values changed after their commit.
var libraryEvents = new LibraryEvents();
var libraryFeed = new LibraryFeed(databaseBootstrap.DatabasePath, libraryEvents);
var stageExecutors = new List<IPipelineStageExecutor>
{
        new DiscoveryStageExecutor(databaseBootstrap.DatabasePath, derivations: engineDerivations) { LibraryChanges = libraryFeed },
        new MetadataExtractionStageExecutor(
                databaseBootstrap.DatabasePath,
                toolAdapterFactory: metadataToolAdapterFactory,
                acquireToolSlot: acquireToolSlot),
        new ResolveMetadataStageExecutor(databaseBootstrap.DatabasePath) { LibraryChanges = libraryFeed, Derivations = engineDerivations },
        new FingerprintStageExecutor(databaseBootstrap.DatabasePath),
        new JoinExactCopiesStageExecutor(databaseBootstrap.DatabasePath, libraryFeed),
        new GenerateThumbnailsStageExecutor(
                databaseBootstrap.DatabasePath,
                cacheRoot: null,
                mediaDecoder: MediaDecodeComposition.CreateProduction(acquireToolSlot),
                minnexItemService: minnexItemService) { LibraryChanges = libraryFeed },
        new JoinNearDuplicatesStageExecutor(databaseBootstrap.DatabasePath, minnexItemService, copyCaptures, libraryFeed),
        new ClassifyCaptureStageExecutor(databaseBootstrap.DatabasePath),
        new CameraFramingSweepExecutor(),
        new AnalyzeColorStageExecutor(databaseBootstrap.DatabasePath),
        new NamePlacesStageExecutor(databaseBootstrap.DatabasePath, geodata, placeSources, () => placeChanges),
        new PlaceInTimeStageExecutor(databaseBootstrap.DatabasePath, placeSources, () => placeChanges) { Derivations = engineDerivations },
        new DetectFacesStageExecutor(databaseBootstrap.DatabasePath, modelRuntime) { Sensitivity = aiFastPath.Sensitivity, Changes = aiFastPath.Changes, ComputePool = computePool, AiPolicy = networkDevices },
        new ReadFacesStageExecutor(databaseBootstrap.DatabasePath, modelRuntime) { ItemReadings = itemReadings, LibraryChanges = libraryFeed, ComputePool = computePool, AiPolicy = networkDevices },
        new MatchFacesStageExecutor(databaseBootstrap.DatabasePath, peopleService),
        new LearnPeopleStageExecutor(peopleService),
        new DetectPetsStageExecutor(databaseBootstrap.DatabasePath, modelRuntime) { ComputePool = computePool, AiPolicy = networkDevices },
        new StoreCopyDescriptorsStageExecutor(databaseBootstrap.DatabasePath, new RuntimeCopyDescriptorEncoder(modelRuntime)) { LibraryChanges = libraryFeed, ComputePool = computePool, AiPolicy = networkDevices },
        new FindSimilarStageExecutor(databaseBootstrap.DatabasePath, new ImageEmbeddingsTable(modelRuntime.Options.ImageModelId), libraryFeed),
        new DetectDuplicatesStageExecutor(databaseBootstrap.DatabasePath, minnexItemService, copyCaptures, libraryFeed, derivations: engineDerivations),
        new FuseMetadataStageExecutor(databaseBootstrap.DatabasePath, minnexItemService, copyCaptures, libraryFeed, derivations: engineDerivations, timeZones: () => geodata.TimeZones),
        new ChooseVisualCopyStageExecutor(databaseBootstrap.DatabasePath, minnexItemService, libraryFeed, derivations: engineDerivations),
        new DetectStacksStageExecutor(databaseBootstrap.DatabasePath, itemReadings, libraryFeed),
        new FindStackLevelsStageExecutor(databaseBootstrap.DatabasePath, itemReadings, libraryFeed),
        new StoreLibraryPathsStageExecutor(databaseBootstrap.DatabasePath),
        new WriteExportStageExecutor(databaseBootstrap.DatabasePath, exportFileWriter, derivatives),
};
var storyFacts = new Minnex.Photos.Sidecar.Stories.LibraryStoryFacts();
// Minnex Health is an app the user runs; the engine reads its workouts when it does.
var healthLink = composition.UseNode ? new Minnex.Photos.Sidecar.Stories.HealthLink() : null;
// Minnex Contacts is an app the user runs; the names, birthdays and cards it gives are suggested while it does.
using var contactsLink = composition.UseNode ? new ContactsLink() : null;
// Minnex Studio is an app the user runs; its photo tools are offered while it does, and Photos never starts it.
using var studioLink = composition.UseNode ? new Minnex.Photos.Sidecar.Studio.StudioLink() : null;
var studioStatus = studioLink is null ? null : new Minnex.Photos.Sidecar.Studio.StudioStatus(studioLink);
var studioJobs = studioLink is null ? null : new Minnex.Photos.Sidecar.Studio.StudioJobs(studioJobStore, studioLink, studioStatus!, derivatives, intentService);
// The time and place stories. Weather goes through one client for the whole process and sends
// nothing unless the user turned weather on; with the network disabled it has no client at all.
var weatherClient = Environment.GetEnvironmentVariable("MINNEX_DISABLE_NETWORK") == "1"
        ? null
        : new Minnex.Photos.Sidecar.Stories.WeatherClient(new HttpClient { Timeout = TimeSpan.FromSeconds(60) });
// Photos whose weather lookup did not reach the service are looked up again once it takes requests.
using var weatherRetry = weatherClient is null ? null : new Minnex.Photos.Sidecar.Stories.WeatherRetry(databaseBootstrap.DatabasePath, weatherClient, engineDerivations);
// What the food work remembers of failed readings while the engine runs, shared by its step and the work that asks for steps.
var mealRetries = new MealRetries();
stageExecutors.Add(new RecognizeMealStageExecutor(databaseBootstrap.DatabasePath, composition.MealReader ?? new NodeMealReader(nodeLink, aiPolicy: networkDevices), aiFastPath.Vocabularies, retries: mealRetries, aiPolicy: networkDevices));
// The weather the service gave is kept in the state folder of this computer, apart from the library: a library made
// again, or another library, looks up only the cell days it lacks.
stageExecutors.AddRange(Minnex.Photos.Sidecar.Stories.StoryStages.Executors(
        weatherClient,
        new Minnex.Photos.Sidecar.Stories.WeatherCellDayStore(libraryFolders.WeatherDays),
        facts: storyFacts,
        timeZones: () => geodata.TimeZones,
        regions: calendarRegions,
        derivations: engineDerivations,
        health: healthLink));
stageExecutors.AddRange(aiFastPath.StageExecutors);
if (referenceStagesEnabled)
{
  // Test host only: its composition runs the reference stages next to the production stages.
  // The app registers only the production stages.
  stageExecutors.AddRange(new IPipelineStageExecutor[]
  {
          new ReferenceIntakeStageExecutor(),
          new ReferenceMetadataStageExecutor(),
          new ReferenceSimilarityStageExecutor(),
          new ReferencePostProcessStageExecutor(),
          new ReferenceArchiveStageExecutor(),
  });
}

var stageExecutorRegistry = new StageExecutorRegistry(stageExecutors);
var stageAvailabilityProvider = new PipelineStageAvailabilityProvider(metadataToolAdapterFactory, stageExecutorRegistry);
builder.Services.AddSingleton<IStageAvailabilityProvider>(stageAvailabilityProvider);
builder.Services.AddSingleton<IStageExecutorRegistry>(stageExecutorRegistry);
builder.Services.AddSingleton(serviceProvider => new PipelineJobCreationService(
        databaseBootstrap.DatabasePath,
        serviceProvider.GetRequiredService<IStageRegistry>(),
        parallelismProfileResolver: serviceProvider.GetRequiredService<PipelineParallelismProfileResolver>(),
        stageAvailabilityProvider: stageAvailabilityProvider));
builder.Services.AddSingleton(_ => new PipelineJobStateService(databaseBootstrap.DatabasePath));
builder.Services.AddSingleton(_ => new PipelineRestQueryService(databaseBootstrap.DatabasePath));
builder.Services.AddSingleton(_ => new ResolutionQueryService(databaseBootstrap.DatabasePath));
builder.Services.AddSingleton(_ => new DiscoveryScanPreviewService());
builder.Services.AddSingleton(_ => new ImportDiscoveryRepository(databaseBootstrap.DatabasePath));
var thumbnailServingCache = new ThumbnailServingCache();
minnexItemService.ItemStateChanged += thumbnailServingCache.EvictItem;
libraryFeed.Published += change =>
{
  if (change.WholeLibrary)
  {
    thumbnailServingCache.Clear();
    return;
  }

  foreach (var itemId in change.MinnexItemIds)
  {
    thumbnailServingCache.EvictItem(itemId);
  }
};
builder.Services.AddSingleton(thumbnailServingCache);
builder.Services.AddSingleton(_ => new LibraryIdentityQueries(databaseBootstrap.DatabasePath));
builder.Services.AddSingleton(minnexItemService);
builder.Services.AddSingleton(intentService);
builder.Services.AddSingleton<IFacetSource, CaptureFacetSource>();
builder.Services.AddSingleton<IFacetSource, ColorFacetSource>();
builder.Services.AddSingleton<IMinnexItemDetailPart, CaptureDetailPart>();
builder.Services.AddSingleton<IMinnexItemDetailPart, MealDetailPart>();
builder.Services.AddSingleton<IMinnexItemDetailPart, ColorDetailPart>();
builder.Services.AddSingleton<ITidyEvidence>(new CopiesTidyEvidence(itemReadings));
builder.Services.AddSingleton<IFacetSource>(serviceProvider => new TidyFacetSource(serviceProvider.GetService<ITidyEvidence>()));
builder.Services.AddSingleton(libraryEvents);
builder.Services.AddSingleton(libraryFeed);
builder.Services.AddSingleton<ILibraryChangeSink>(libraryFeed);
builder.Services.AddSingleton<IFacetSource, DateFacetSource>();
builder.Services.AddSingleton<IFacetSource, FolderFacetSource>();
builder.Services.AddSingleton<IFacetSource, ItemFolderFacetSource>();
builder.Services.AddSingleton<IFacetSource, LeftOutFacetSource>();
builder.Services.AddSingleton<IFacetSource, AppleHiddenFacetSource>();
builder.Services.AddSingleton<IFacetSource, ImportFacetSource>();
builder.Services.AddSingleton<IFacetSource, ExportFacetSource>();
builder.Services.AddSingleton<IFacetSource, FavoriteFacetSource>();
// The timeline chapters tell the library's change stream when a newer timeline index answers.
var shownTrips = new Minnex.Photos.Sidecar.Stories.ShownTrips(databaseBootstrap.DatabasePath, storyFacts)
{
  Told = () => libraryEvents.Emit(LibraryEventNames.Changed, Minnex.Photos.Sidecar.Stories.TimelineChapters.ReloadedChange()),
  Retitled = items => libraryFeed.Publish(new LibraryChange(items, LibraryChangeCause.Sweep, [Minnex.Photos.Sidecar.Stories.StoryFacets.TripDimension, Minnex.Photos.Sidecar.Stories.StoryFacets.EventDimension])),
};
libraryFeed.ItemsRefreshed += (_, _) => shownTrips.Follow();
libraryFeed.ItemsRefreshed += (_, _) => detailedMaps.StartIfAutomatic();
builder.Services.AddSingleton(new Minnex.Photos.Sidecar.Stories.TimelineChapters(databaseBootstrap.DatabasePath, storyFacts, calendarRegions, shownTrips)
{
  Reloaded = () => libraryEvents.Emit(LibraryEventNames.Changed, Minnex.Photos.Sidecar.Stories.TimelineChapters.ReloadedChange()),
});
// The time and place stories: trips, workouts, special days, weather, sun and season, and their detail parts.
foreach (var storyFacetSource in Minnex.Photos.Sidecar.Stories.StoryFacets.Sources(shownTrips, storyFacts, calendarRegions))
{
  builder.Services.AddSingleton(storyFacetSource);
}

foreach (var storyDetailPart in Minnex.Photos.Sidecar.Stories.StoryDetailParts.Of(shownTrips))
{
  builder.Services.AddSingleton(storyDetailPart);
}
builder.Services.AddSingleton<ISearchTextEncoder>(new SiglipSearchTextEncoder(modelRuntime));
builder.Services.AddSingleton<IImageEmbeddingSource, StoredImageEmbeddings>();
builder.Services.AddSingleton<ILibraryRowSource, ColorRowSource>();
builder.Services.AddSingleton<ILibraryRowSource, SensitivityRowSource>();
builder.Services.AddSingleton<ILibraryTilePart, FacesTilePart>();
builder.Services.AddSingleton<ILibraryTilePart, PlaceTilePart>();
builder.Services.AddSingleton(new LibraryPickColumn(databaseBootstrap.DatabasePath, libraryFeed));
builder.Services.AddSingleton<IColorMatcher>(new PaletteColorMatcher(databaseBootstrap.DatabasePath, libraryFeed));
builder.Services.AddSingleton(services => new LibrarySearches(
        databaseBootstrap.DatabasePath,
        libraryFeed,
        services.GetService<ISearchTextEncoder>(),
        services.GetService<IImageEmbeddingSource>(),
        services.GetService<IColorMatcher>()));
builder.Services.AddSingleton(_ => new CopyDescriptorIndex(databaseBootstrap.DatabasePath, libraryFeed));
// The photos of the background works, kept for the Library opened on a work and for the work's details.
var workPhotos = new EngineWorkPhotos(databaseBootstrap.DatabasePath);
builder.Services.AddSingleton(services => new LibraryQueries(
        databaseBootstrap.DatabasePath,
        libraryFeed,
        services.GetRequiredService<LibrarySearches>(),
        services.GetServices<IRepresentativeSource>(),
        services.GetServices<ILibraryTilePart>(),
        mapPoints,
        workPhotos,
        services.GetRequiredService<CopyDescriptorIndex>(),
        services.GetRequiredService<ThumbnailServingCache>()));
builder.Services.AddSingleton(services => new ExportJobs(
        databaseBootstrap.DatabasePath,
        services.GetRequiredService<LibraryQueries>(),
        services.GetRequiredService<PipelineJobCreationService>(),
        services.GetRequiredService<PipelineSchedulerService>(),
        exportFileWriter,
        services.GetRequiredService<LibraryIdentityQueries>(),
        derivatives));
builder.Services.AddSingleton<ILibraryResultSource>(services => new LibraryViewResults(services.GetRequiredService<LibraryQueries>()));
builder.Services.AddSingleton(services => new LibrarySummaries(
        databaseBootstrap.DatabasePath,
        services.GetRequiredService<LibraryQueries>(),
        services.GetRequiredService<Minnex.Photos.Sidecar.Stories.TimelineChapters>()));
builder.Services.AddSingleton(peopleService);
builder.Services.AddSingleton(_ => new PeopleQueries(databaseBootstrap.DatabasePath, peopleService));
builder.Services.AddSingleton<IFacetSource, PersonFacetSource>();
builder.Services.AddSingleton<IFacetSource, FaceAgeFacetSource>();
builder.Services.AddSingleton<IFacetSource, PetFacetSource>();
builder.Services.AddSingleton(_ => new PetQueries(databaseBootstrap.DatabasePath));
builder.Services.AddSingleton<IMinnexItemDetailPart>(serviceProvider => new FacesDetailPart(serviceProvider.GetRequiredService<PeopleQueries>()));
builder.Services.AddSingleton(services => new CopiesQueries(databaseBootstrap.DatabasePath, services.GetService<IItemReadings>()));
builder.Services.AddSingleton<IFacetSource, DetailsFacetSource>();
builder.Services.AddSingleton<IRepresentativeSource, CopiesRepresentativeSource>();
builder.Services.AddSingleton<IMinnexItemDetailPart, FileCopiesDetailPart>();
builder.Services.AddSingleton<IMinnexItemDetailPart, SimilarDetailPart>();
builder.Services.AddSingleton<IMinnexItemDetailPart, ValuesDetailPart>();
builder.Services.AddSingleton<IMinnexItemDetailPart, StackDetailPart>();

// Display renditions are made on first view. A render holds an interactive slot for its whole
// decode instead of the import tool gate, so the viewer never waits behind import lanes.
builder.Services.AddSingleton(_ => new DisplayRenditionService(
        databaseBootstrap.DatabasePath,
        cacheRoot: null,
        MediaDecodeComposition.CreateProduction(),
        interactiveRenders));
builder.Services.AddSingleton(serviceProvider => new PipelineRerunService(
        databaseBootstrap.DatabasePath,
        serviceProvider.GetRequiredService<IStageRegistry>(),
        parallelismProfileResolver: serviceProvider.GetRequiredService<PipelineParallelismProfileResolver>(),
        stageAvailabilityProvider: stageAvailabilityProvider));
builder.Services.AddSingleton(serviceProvider => new PipelineSchedulerService(
        databaseBootstrap.DatabasePath,
        PipelineSchedulerOptions.CreateDefault() with { LaneBudget = laneBudget, ConvergenceTriggerThresholds = AiFastPath.ConvergenceThresholds.Concat(CopyStageSupport.ConvergenceThresholds).ToDictionary(pair => pair.Key, pair => pair.Value) },
        executorRegistry: serviceProvider.GetRequiredService<IStageExecutorRegistry>(),
        resourceGovernor: pipelineResourceGovernor,
        onGoneItemsForgotten: peopleService.ForgetRemoved,
        parallelismProfileResolver: serviceProvider.GetRequiredService<PipelineParallelismProfileResolver>()));
var app = builder.Build();
libraryServices = app.Services;
applicationServices = app.Services;
var effectiveBindingUri = bindingUri;

var currentAcceptLanguage = new AsyncLocal<string?>();
app.Use(async (context, next) =>
{
  currentAcceptLanguage.Value = context.Request.Headers.AcceptLanguage.ToString();
  try
  {
    using var interactive = PipelineSqlite.BeginInteractiveRequest();
    await next();
  }
  finally
  {
    currentAcceptLanguage.Value = null;
  }
});

app.Use(async (context, next) =>
{
  var traceId = ResolveTraceId(context);
  var spanId = ResolveSpanId(context);
  context.Items["traceId"] = traceId;
  context.Items["spanId"] = spanId;
  context.Response.OnStarting(() =>
  {
    context.Response.Headers["x-trace-id"] = traceId;
    context.Response.Headers["x-span-id"] = spanId;
    return Task.CompletedTask;
  });

  await next();
});

app.Use(SidecarRequestErrors.Middleware(app.Lifetime.ApplicationStopping, WriteExceptionAsync, Console.Error.WriteLine));

// The token of this launch goes to disk before the listener opens (surfaces contract). A test engine keeps it to itself.
var engineLaunch = composition.RequestGuard ? EngineLaunch.Start(libraryFolders) : EngineLaunch.Unpublished();
var capabilityRoutes = engineLaunch.RouteClient();
var photoCapabilities = new PhotoCapabilities(capabilityRoutes);

// Another computer gets in only with the access key, and only when network serving is on (AM20 Part 2).
AccessKey? accessKey = null;
AccessKeySource? accessKeySource = null;
if (externalBindingEnabled)
{
  var credentials = composition.CredentialStore ?? CredentialStores.ForThisMachine();
  try
  {
    accessKey = AccessKey.LoadOrCreate(credentials, libraryFolders.Data);
    // A key that `access-key renew` replaces stops working within seconds.
    accessKeySource = new AccessKeySource(credentials, libraryFolders.Data, accessKey);
  }
  catch (CredentialStoreException ex)
  {
    // Without a key no other computer gets in.
    Console.Error.WriteLine($"Other devices cannot open the library: the access key could not be kept in the {credentials.Name}. {ex.Message}");
  }
}

app.UseGatewayPathBase();
app.UseRouting();
Func<AccessKey>? currentAccessKey = accessKeySource is { } keySource ? () => keySource.Current : null;
app.UseAccessKey(currentAccessKey);
if (composition.RequestGuard)
{
  app.UseRequestGuard(
      engineLaunch,
      () => externalBindingEnabled || networkDevices.AllowNetworkAccess,
      networkDevices.ValidateDeviceToken,
      allowEdits: () => networkDevices.AllowEdits,
      activeLibraryId: () => activeLibraryId,
      resolveLivePolicy: (isGateway, ct) => networkDevices.ResolveLiveSharePolicyAsync(isGateway, ct));
}

// The app itself, from the same origin as the API (AM20 Part 1).
var appRoot = Environment.GetEnvironmentVariable("MINNEX_APP_ROOT");
if (!string.IsNullOrWhiteSpace(appRoot) && Directory.Exists(appRoot))
{
  app.UseApp(appRoot);
}

app.Use(async (context, next) =>
{
  var allowedMethods = AllowedMethodsForPath(context.Request.Path, diagnosticsErrorEndpointEnabled);
  if (!string.IsNullOrEmpty(allowedMethods) && !IsMethodAllowed(allowedMethods, context.Request.Method))
  {
    await WriteMethodNotAllowedAsync(context, allowedMethods);
    return;
  }

  // A library that was refused stays as it was: nothing the app asks for reaches it, and reads can store what they made.
  if (!databaseBootstrap.Ready
      && context.Request.Path.StartsWithSegments("/api/app")
      && !context.Request.Path.StartsWithSegments("/api/app/health")
      && !context.Request.Path.StartsWithSegments("/api/app/ready")
      && !context.Request.Path.StartsWithSegments("/api/app/runtime")
      && !context.Request.Path.StartsWithSegments("/api/app/apps")
      && !context.Request.Path.Equals("/api/app/surfaces-openapi.json", StringComparison.OrdinalIgnoreCase))
  {
    await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "library_not_ready", $"The library database is not ready: {databaseBootstrap.ErrorMessage}");
    return;
  }

  await next();
});

app.UseStatusCodePages(async statusContext =>
{
  var context = statusContext.HttpContext;
  if (context.Response.HasStarted)
  {
    return;
  }

  var statusCode = context.Response.StatusCode;
  if (statusCode == StatusCodes.Status405MethodNotAllowed && IsKnownEndpointPath(context.Request.Path, diagnosticsErrorEndpointEnabled))
  {
    var allowedMethods = AllowedMethodsForPath(context.Request.Path, diagnosticsErrorEndpointEnabled);
    await WriteMethodNotAllowedAsync(context, allowedMethods);
    return;
  }

  await WriteErrorAsync(context, statusCode, ErrorCodeForStatus(statusCode), ErrorMessageForStatus(statusCode));
});

if (diagnosticsErrorEndpointEnabled)
{
  app.MapMethods("/api/app/diagnostics/error", readMethods, (HttpContext _) => throw new InvalidOperationException("diagnostic endpoint failure"));
}

app.MapEngineSurfaces(engineLaunch, photoCapabilities, databaseBootstrap.Ready ? databaseBootstrap.DatabasePath : null);
app.MapMeals(databaseBootstrap.DatabasePath, capabilityRoutes, engineLaunch);

app.MapMethods("/api/app/health", readMethods, (HttpContext context) => Results.Json(new
{
  service = ServiceName,
  mode = RuntimeMode,
  status = "healthy",
  healthy = true,
  processId = Environment.ProcessId,
  uptimeSeconds = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 3),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapMethods("/api/app/ready", readMethods, (HttpContext context, IStageRegistry stageRegistry, PipelineSchedulerService scheduler) => Results.Json(new
{
  service = ServiceName,
  mode = RuntimeMode,
  status = databaseBootstrap.Ready ? "ready" : "not_ready",
  ready = databaseBootstrap.Ready,
  schedulerConfigured = databaseBootstrap.Ready,
  schedulerRunning = databaseBootstrap.Ready && scheduler.IsRunning,
  stageRegistryConfigured = true,
  stageCount = stageRegistry.ListStages().Count,
  database = new
  {
    path = databaseBootstrap.DatabasePath,
    folder = Path.GetDirectoryName(databaseBootstrap.DatabasePath),
    ready = databaseBootstrap.Ready,
    journalMode = databaseBootstrap.JournalMode,
    migrationId = databaseBootstrap.MigrationId,
    migrationRows = databaseBootstrap.MigrationRows,
    error = databaseBootstrap.ErrorMessage,
  },
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}, statusCode: databaseBootstrap.Ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable));

// Where the library, its cache and its previews are, and the warnings about folders a sync client copies.
app.MapMethods("/api/app/library-folders", readMethods, (HttpContext context) => Results.Json(
    libraryHome.Describe(databaseBootstrap.Ready ? databaseBootstrap.DatabasePath : null)));

app.MapMethods("/api/app/library-source", readMethods, (HttpContext context) =>
{
  var librarySourceRoot = ResolveLibrarySourceRoot();
  return Results.Json(new
  {
    service = ServiceName,
    mode = RuntimeMode,
    librarySourceRoot,
    processingProfile = composition.ProcessingProfile,
    networkDisabled = Environment.GetEnvironmentVariable("MINNEX_DISABLE_NETWORK") == "1",
    offlineProfile = composition.ProcessingProfile == "offline-validation",
    librarySourceRootExists = librarySourceRoot is not null && Directory.Exists(librarySourceRoot),
    writesLibrarySourceRoot = false,
    binding = new
    {
      url = FormatSidecarUrl(effectiveBindingUri),
      host = effectiveBindingUri.Host,
      localhostOnly = IsLoopbackHost(effectiveBindingUri.Host),
      externalBindingEnabled,
    },
    database = new
    {
      path = databaseBootstrap.DatabasePath,
      ready = databaseBootstrap.Ready,
      journalMode = databaseBootstrap.JournalMode,
      migrationId = databaseBootstrap.MigrationId,
      migrationRows = databaseBootstrap.MigrationRows,
    },
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapLibraryIdentityEndpoints(() => ThumbnailCacheRoot.Resolve(databaseBootstrap.DatabasePath), databaseBootstrap.Ready ? missingPreviews.RequestItem : null);
app.MapLibraryQueryEndpoints();
app.MapCopiesEndpoints(() => ThumbnailCacheRoot.Resolve(databaseBootstrap.DatabasePath));

// The DAG of the given stages and gates, or of an import that does everything (every stage this computer can run,
// with the stages that ask services on the internet) when no stages are given, with the priorities the library's
// step order gives a new job; defaultPriority is a step's standard priority.
app.MapMethods("/api/app/stages/dag", readMethods, (HttpContext context, IStageRegistry stageRegistry, IStageAvailabilityProvider availability) =>
{
  var everything = AddPhotosEndpoints.Everything(stageRegistry, availability, online: true);
  var enabledParameter = context.Request.Query["enabled"].ToString();
  var gatesParameter = context.Request.Query["gates"];
  var enabledStageIds = string.IsNullOrWhiteSpace(enabledParameter) ? everything.Stages : ParseStageIds(enabledParameter, stageRegistry);
  var enabledGates = string.IsNullOrWhiteSpace(enabledParameter) && gatesParameter.Count == 0 ? everything.Gates : ParseFieldNames(gatesParameter.ToString());
  var priorities = LibraryStepOrder.Priorities(LibraryStepOrder.Read(databaseBootstrap.DatabasePath), stageRegistry);
  var dag = new PipelineDagResolver(stageRegistry).Resolve(new PipelineDagResolutionRequest(
      enabledStageIds,
      enabledGates,
      enabledStageIds.Where(priorities.ContainsKey).ToDictionary(stageId => stageId, stageId => priorities[stageId])));
  return Results.Json(new
  {
    nodes = dag.Nodes.Select(node => new
    {
      stageId = node.StageId.Value,
      node.DisplayName,
      category = CategoryWire(node.Category),
      executionClass = ExecutionClassWire(node.ExecutionClass),
      node.Tier,
      peerPriority = node.Priority,
      defaultPriority = stageRegistry.GetStage(node.StageId).DefaultPriority,
    }),
    edges = dag.Edges.Select(edge => new
    {
      from = edge.FromStageId.Value,
      to = edge.ToStageId.Value,
      field = edge.FieldName.Value,
      type = DependencyTypeWire(edge.DependencyType),
    }),
    tiers = dag.Tiers.Select(tier => new { tier.Index, stageIds = tier.StageIds.Select(stageId => stageId.Value) }),
    peerGroups = dag.PeerGroups.Select(group => new
    {
      group.Tier,
      readinessFields = group.ReadinessFields.Select(field => field.Value),
      stageIds = group.StageIds.Select(stageId => stageId.Value),
    }),
    enabledGates = enabledGates.Select(field => field.Value),
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapMethods("/api/app/stages", readMethods, (HttpContext context, IStageRegistry stageRegistry, IStageAvailabilityProvider availabilityProvider) => Results.Json(new
{
  stages = stageRegistry.ListStages().Select(stage => ToStageResponse(stage, availabilityProvider.GetAvailability(stage.StageId))),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapMethods("/api/app/stages/{stageId}", readMethods, (HttpContext context, IStageRegistry stageRegistry, IStageAvailabilityProvider availabilityProvider, string stageId) => Results.Json(new
{
  stage = ToStageResponse(stageRegistry.GetStage(new StageId(stageId)), availabilityProvider.GetAvailability(new StageId(stageId))),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapMethods("/api/app/config/profiles", readMethods, (HttpContext context, PipelineParallelismProfileResolver resolver) => Results.Json(new
{
  profiles = ProfileNames().Select(resolver.ResolveProfile).Select(ToProfileResponse),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapMethods("/api/app/config/profiles/{name}", readMethods, (HttpContext context, PipelineParallelismProfileResolver resolver, string name) =>
{
  var normalizedName = ProfileNames().FirstOrDefault(profileName => string.Equals(profileName, name, StringComparison.OrdinalIgnoreCase));
  if (normalizedName is null)
  {
    return ErrorResult(context, StatusCodes.Status404NotFound, "profile_not_found", $"Parallelism profile '{name}' was not found.");
  }

  return Results.Json(new
  {
    profile = ToProfileResponse(resolver.ResolveProfile(normalizedName)),
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

// Whether the weather service takes requests now, and if not, until when and for which of its limits.
app.MapMethods("/api/app/weather/status", readMethods, () => Results.Json(new
{
  online = weatherClient is not null,
  resting = weatherClient?.Resting ?? false,
  restEndsAt = weatherClient?.RestEndsUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
  restFor = weatherClient?.Resting == true ? weatherClient.RestFor : null,
}));

app.MapMethods("/api/app/config/hardware", readMethods, (HttpContext context, IPipelineHardwareFactsProvider hardwareFactsProvider, ModelRuntime models) => Results.Json(new
{
  hardware = ToHardwareResponse(hardwareFactsProvider.Detect()),
  models = ToModelRuntimeResponse(models.Status(), models.Registry.Root),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapMethods("/api/app/openapi.json", readMethods, (HttpContext context, IStageRegistry stageRegistry) => Results.Json(BuildOpenApiDocument(stageRegistry, context)));
app.MapMethods("/api/app/openapi.yaml", readMethods, (HttpContext context, IStageRegistry stageRegistry) => Results.Text(BuildOpenApiYaml(stageRegistry, context), "application/yaml"));

app.MapPost("/api/app/discovery/scan", async (HttpContext context, DiscoveryScanPreviewService scanService, DiscoveryScanApiRequest request) =>
{
  var result = await scanService.ScanAsync(ToDiscoveryScanRequest(request), ReadTraceId(context), ReadSpanId(context), context.RequestAborted);
  return Results.Json(ToDiscoveryScanResponse(result, context));
});

app.MapDelete("/api/app/discovery/scan/{scanToken}", (HttpContext context, DiscoveryScanPreviewService scanService, string scanToken) =>
{
  var result = scanService.Cancel(scanToken);
  return Results.Json(ToDiscoveryScanCancelResponse(result, context));
});

app.MapPost("/api/app/jobs", (HttpContext context, PipelineJobCreationService creationService, PipelineSchedulerService schedulerService, IntentService intent, ILoggerFactory loggers, PipelineJobApiCreateRequest request) =>
{
  var creation = ToJobCreationRequest(request);
  Minnex.Photos.Sidecar.Stories.ImportStoryJobs.TurnOnWeather(creation, intent);
  var created = creationService.Create(creation);
  schedulerService.Wake();
  _ = Minnex.Photos.Sidecar.Stories.ImportStoryJobs.Start(creation, created.JobId, creationService, schedulerService, loggers.CreateLogger("Minnex.Photos.Sidecar.Import"));
  return Results.Json(ToCreatedJobResponse(created, context), statusCode: StatusCodes.Status201Created);
});

app.MapMethods("/api/app/jobs", readMethods, (HttpContext context, PipelineRestQueryService queryService, PipelineSchedulerService schedulerService) =>
{
  var jobs = queryService.ListJobs(new PipelineJobListQuery(
          ParseCsvQuery(context, "state"),
          NormalizeOptionalQueryValue(context, "type")?.ToLowerInvariant(),
          NormalizeOptionalQueryValue(context, "search"),
          ParseIntQuery(context, "limit", 50),
          ParseIntQuery(context, "offset", 0)));
  return Results.Json(new
  {
    jobs = jobs.Jobs.Select(job => ToJobListRowResponse(job, schedulerService.ActiveSlowdown(job.JobId))),
    page = new { jobs.Limit, jobs.Offset, jobs.Total },
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

// Why the subtasks of a job that have not ended wait: the scheduler's reasons, and the picture index's while it is filled.
IReadOnlyDictionary<string, string> JobWaitReasons(PipelineJobStateSnapshot job, PipelineSchedulerService schedulerService) => DhashSegmentStore.WaitReasons(
    databaseBootstrap.DatabasePath,
    job.Subtasks
        .Where(subtask => subtask.DerivedTerminalState is null && subtask.PersistedState is SubtaskState.Pending or SubtaskState.Running)
        .Select(subtask => (subtask.SubtaskId, subtask.StageId.Value)),
    schedulerService.WaitReasons());

app.MapMethods("/api/app/jobs/{jobId}", readMethods, (HttpContext context, PipelineJobStateService stateService, PipelineSchedulerService schedulerService, string jobId) =>
{
  var job = stateService.GetJobState(jobId);
  return Results.Json(new
  {
    job = ToJobSnapshotResponse(job, JobWaitReasons(job, schedulerService), schedulerService.ActiveSlowdown(job.JobId)),
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapMethods("/api/app/jobs/{jobId}/extraction-summary", readMethods, (HttpContext context, PipelineRestQueryService queryService, string jobId) => Results.Json(new
{
  summary = ToExtractionSummaryResponse(queryService.GetExtractionSummary(jobId)),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapMethods("/api/app/resolution/rulesets", readMethods, (HttpContext context, ResolutionQueryService queryService) => Results.Json(new
{
  rulesets = queryService.ListRulesets().ToDictionary(pair => pair.Key, pair => pair.Value.Select(ToResolutionRuleResponse), StringComparer.Ordinal),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapMethods("/api/app/resolution/rulesets/{fieldName}", readMethods, (HttpContext context, ResolutionQueryService queryService, string fieldName) => Results.Json(new
{
  fieldName,
  rules = queryService.GetRuleset(fieldName).Select(ToResolutionRuleResponse),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapMethods("/api/app/jobs/{jobId}/resolution-summary", readMethods, (HttpContext context, ResolutionQueryService queryService, string jobId) => Results.Json(new
{
  summary = ToResolutionJobSummaryResponse(queryService.GetJobSummary(jobId)),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapPost("/api/app/jobs/pause-all", (HttpContext context, PipelineSchedulerService schedulerService) =>
{
  var result = schedulerService.PauseAllJobs();
  return Results.Json(new
  {
    pausedJobIds = result.PausedJobIds,
    count = result.Count,
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapPost("/api/app/jobs/resume-all", (HttpContext context, PipelineSchedulerService schedulerService) =>
{
  var result = schedulerService.ResumeAllJobs();
  return Results.Json(new
  {
    resumedJobIds = result.ResumedJobIds,
    count = result.Count,
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapPatch("/api/app/jobs/{jobId}/pause", (HttpContext context, PipelineSchedulerService schedulerService, string jobId) => Results.Json(ToControlResponse(schedulerService.PauseJob(jobId), context)));
app.MapPatch("/api/app/jobs/{jobId}/resume", (HttpContext context, PipelineSchedulerService schedulerService, string jobId) => Results.Json(ToControlResponse(schedulerService.ResumeJob(jobId), context)));
app.MapPatch("/api/app/jobs/{jobId}/cancel", (HttpContext context, PipelineSchedulerService schedulerService, string jobId) => Results.Json(ToControlResponse(schedulerService.CancelJob(jobId), context)));

app.MapPost("/api/app/jobs/{jobId}/rerun", (HttpContext context, PipelineRerunService rerunService, PipelineSchedulerService schedulerService, string jobId, PipelineRerunApiRequest? request) =>
{
  var created = rerunService.CreateRerun(new PipelineRerunCreationRequest(
      jobId,
      ParseRerunScope(request?.Scope ?? "failed"),
      request?.Name,
      ParseOptionalStageId(request?.Stage)));
  schedulerService.Wake();
  return Results.Json(ToCreatedJobResponse(created, context), statusCode: StatusCodes.Status201Created);
});

app.MapMethods("/api/app/jobs/{jobId}/log", readMethods, (HttpContext context, PipelineJobStateService stateService, string jobId) =>
{
  _ = stateService.GetJobState(jobId);
  var limit = ParseIntQuery(context, "limit", 100);
  var afterEventId = ParseNullableLongQuery(context, "afterEventId");
  return Results.Json(new
  {
    jobId,
    events = stateService.ListJobEvents(jobId, limit, afterEventId).Select(ToEventResponse),
    warnings = stateService.ListJobWarnings(jobId, limit, ParseNullableLongQuery(context, "afterWarningId")).Select(ToWarningResponse),
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapMethods("/api/app/jobs/{jobId}/subtasks", readMethods, (HttpContext context, PipelineJobStateService stateService, PipelineSchedulerService schedulerService, string jobId) =>
{
  var job = stateService.GetJobState(jobId);
  var waitReasons = JobWaitReasons(job, schedulerService);
  return Results.Json(new
  {
    jobId,
    subtasks = job.Subtasks.Select(subtask => ToSubtaskResponse(subtask, waitReasons)),
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapMethods("/api/app/jobs/{jobId}/subtasks/{subtaskId}", readMethods, (HttpContext context, PipelineJobStateService stateService, PipelineSchedulerService schedulerService, string jobId, string subtaskId) =>
{
  var job = stateService.GetJobState(jobId);
  var subtask = job.Subtasks.FirstOrDefault(candidate => string.Equals(candidate.SubtaskId, subtaskId, StringComparison.Ordinal));
  return subtask is null
          ? ErrorResult(context, StatusCodes.Status404NotFound, "subtask_not_found", $"Subtask '{subtaskId}' was not found for job '{jobId}'.")
          : Results.Json(new
          {
            subtask = ToSubtaskResponse(subtask, JobWaitReasons(job, schedulerService)),
            traceId = ReadTraceId(context),
            spanId = ReadSpanId(context),
          });
});

app.MapPatch("/api/app/jobs/{jobId}/subtasks/{subtaskId}/pause", (HttpContext context, PipelineSchedulerService schedulerService, string jobId, string subtaskId) => Results.Json(ToControlResponse(schedulerService.PauseSubtask(jobId, subtaskId), context)));
app.MapPatch("/api/app/jobs/{jobId}/subtasks/{subtaskId}/resume", (HttpContext context, PipelineSchedulerService schedulerService, string jobId, string subtaskId) => Results.Json(ToControlResponse(schedulerService.ResumeSubtask(jobId, subtaskId), context)));
app.MapPatch("/api/app/jobs/{jobId}/subtasks/{subtaskId}/cancel", (HttpContext context, PipelineSchedulerService schedulerService, string jobId, string subtaskId) => Results.Json(ToControlResponse(schedulerService.CancelSubtask(jobId, subtaskId), context)));

app.MapMethods("/api/app/jobs/{jobId}/subtasks/{subtaskId}/items", readMethods, (HttpContext context, PipelineRestQueryService queryService, string jobId, string subtaskId) =>
{
  var items = queryService.ListItems(jobId, subtaskId, new PipelineItemListQuery(
          ParseCsvQuery(context, "state"),
          NormalizeOptionalQueryValue(context, "blockedReason"),
          ParseIntQuery(context, "limit", 50),
          ParseIntQuery(context, "offset", 0)));
  return Results.Json(new
  {
    jobId,
    subtaskId,
    items = items.Items.Select(ToItemResponse),
    page = new { items.Limit, items.Offset, items.Total },
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapMethods("/api/app/jobs/{jobId}/subtasks/{subtaskId}/items/{itemId}", readMethods, (HttpContext context, PipelineRestQueryService queryService, string jobId, string subtaskId, string itemId) => Results.Json(new
{
  item = ToItemResponse(queryService.GetItem(jobId, subtaskId, itemId)),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
}));

app.MapPost("/api/app/runtime/shutdown", (HttpContext context, IHostApplicationLifetime lifetime, PipelineSchedulerService schedulerService) =>
{
  if (databaseBootstrap.Ready)
  {
    try
    {
      schedulerService.PauseAllForShutdown();
    }
    catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
    {
      Console.Error.WriteLine($"Pause before shutdown skipped: {ex.Message}");
    }
  }

  context.Response.OnCompleted(() =>
  {
    lifetime.StopApplication();
    return Task.CompletedTask;
  });

  return Results.Json(new
  {
    service = ServiceName,
    mode = RuntimeMode,
    shuttingDown = true,
    traceId = ReadTraceId(context),
    spanId = ReadSpanId(context),
  });
});

app.MapGeodataEndpoints(geodata, databaseBootstrap.DatabasePath);
app.MapDetailedMapsEndpoints(detailedMaps);
app.Lifetime.ApplicationStopping.Register(detailedMaps.Dispose);
app.Lifetime.ApplicationStopping.Register(countryGazetteers.Dispose);
var setupStatus = new SetupStatus(
    composition.UseNode ? nodeLink.ListPacksAsync : _ => Task.FromResult(NodePacks.Unreachable(NodePacks.Off)),
    composition.UseNode ? nodeLink.StartAsync : _ => Task.CompletedTask,
    geodata,
    modelRuntime.Registry,
    databaseBootstrap.DatabasePath,
    () => LibraryPhotos.InView(libraryFeed.View));
setupStatusRef = setupStatus;
app.MapSetupEndpoints(setupStatus);
// The photos the sensitivity check left are checked without a user action when sensitivity detection is enabled.
var uncheckedPhotos = new UncheckedPhotos(
    databaseBootstrap.DatabasePath,
    engineDerivations,
    () => SetupNeeds.ModelFiles(modelRuntime.Registry, Minnex.Node.Runtime.ModelCatalog.SensitivityDetectorId).State == SetupNeeds.Ready);
var firstRunSetup = new FirstRunSetupService(
    libraryHome,
    packManager,
    () => LibraryPhotos.InView(libraryFeed.View),
    setupStatus,
    onFaceAgeModelChanged: () => ReadFacesStageExecutor.RequestStaleIfVersionChanged(
        databaseBootstrap.DatabasePath,
        modelRuntime.Options.ImageModelId,
        engineDerivations,
        modelRuntime.Registry),
    isPackRereading: packId =>
    {
      if (!string.Equals(packId, Minnex.Node.Runtime.ModelCatalog.FaceAgeVisionId, StringComparison.Ordinal))
      {
        return false;
      }

      var expected = ReadFacesStageExecutor.ExpectedAttributesModel(modelRuntime.Options.ImageModelId, packId);
      using var connection = PipelineSqlite.OpenRead(databaseBootstrap.DatabasePath);
      return ReadFacesStageExecutor.HasStaleAttributeItems(connection, expected);
    },
    onSensitivityModelChanged: () =>
    {
      uncheckedPhotos.ResetAsked();
      uncheckedPhotos.Ask();
    },
    resolveUserCountry: acceptLang => CountryGazetteers.ResolveUserCountryCode(
        CountryGazetteers.ReadExplicitHomeCountry(databaseBootstrap.DatabasePath),
        acceptLang ?? currentAcceptLanguage.Value));
firstRunSetupRef = firstRunSetup;
app.MapFirstRunSetupEndpoints(firstRunSetup);
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => firstRunSetup.ReconcileSelectedFeaturePacksAsync(app.Lifetime.ApplicationStopping)));
var inferenceEngines = composition.InferenceEngines ?? new NodeInferenceEngineManager(nodeLink, composition.UseNode);
app.MapInferenceEngineEndpoints(inferenceEngines);
app.MapNetworkDevicesEndpoints(networkDevices);
app.MapInstalledAppsEndpoints(
    appsDirProvider: () => libraryHome.Folders.Paths.Apps,
    computerNameProvider: () => networkDevices.ComputerName);
app.MapAboutEndpoints(new AboutCatalog(
    modelRegistry: modelRuntime.Registry,
    dataFolderProvider: () => libraryHome.Folders.Data,
    appsDirProvider: () => libraryHome.Folders.Paths.Apps,
    stateDirProvider: () => libraryHome.Folders.Paths.State,
    migrationRecoveryProvider: () => databaseBootstrap.MigrationRecovery));
app.MapPlaceEndpoints(databaseBootstrap.DatabasePath, mapPoints);
geodata.StartLoading();
mapPoints.StartLoading();
app.Lifetime.ApplicationStopped.Register(geodata.Dispose);
IntentEndpoints.Map(app, databaseBootstrap.DatabasePath);
var derivationDispatcher = app.MapIntentDerivations(databaseBootstrap.DatabasePath, intentService, stageAvailabilityProvider, engineDerivations, stageExecutors.OfType<Minnex.Photos.Sidecar.Stories.SummarizeDaysStageExecutor>().FirstOrDefault());
app.MapWork(new EngineWork(databaseBootstrap.DatabasePath, workPhotos), engineDerivations);
app.MapImportProgressEndpoints(databaseBootstrap.DatabasePath, databaseBootstrap.Ready);
app.MapTidyEndpoints(databaseBootstrap.DatabasePath);
using var folderWatching = new FolderWatching(databaseBootstrap.DatabasePath, root => AddPhotosEndpoints.ScanWatched(app.Services, root));
app.MapFolderEndpoints(databaseBootstrap.DatabasePath, libraryFeed, folderWatching);
Minnex.Photos.Sidecar.Stories.StoryEndpoints.MapStoryEndpoints(app, new Minnex.Photos.Sidecar.Stories.StoryQueries(databaseBootstrap.DatabasePath, calendarRegions, shownTrips));
app.MapPeopleEndpoints(databaseBootstrap.DatabasePath);
app.MapPetEndpoints();
app.MapDerivativeEndpoints();
if (studioStatus is not null && studioJobs is not null)
{
  app.MapStudioEndpoints(studioStatus, studioJobs);
}

app.MapContactsEndpoints(databaseBootstrap.DatabasePath, contactsLink);
app.MapLibraryStorageEndpoints(
    libraryHome,
    () => databaseBootstrap.Ready,
    databaseBootstrap.DatabasePath,
    missingPreviews,
    hasRunningJobs: () =>
    {
      try
      {
        using var connection = PipelineSqlite.OpenRead(databaseBootstrap.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM jobs WHERE state IN ('queued', 'running'));";
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
      }
      catch (SqliteException)
      {
        return false;
      }
    },
    beforeReset: async _ =>
    {
      derivationDispatcher.PauseForReset();
      await app.Services.GetRequiredService<PipelineSchedulerService>().StopAsync();
      await libraryFeed.PauseForResetAsync();
      await folderWatching.ResetAsync();
      mapPoints.Reset();
      app.Services.GetRequiredService<LibrarySearches>().Reset();
      app.Services.GetRequiredService<DisplayRenditionService>().ClearRememberedFailures();
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    },
    afterReset: _ =>
    {
      try
      {
        libraryFeed.ResumeAfterReset();
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Library feed could not resume after reset: {ex.Message}");
      }

      try
      {
        app.Services.GetRequiredService<PipelineSchedulerService>().Start();
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Pipeline scheduler could not resume after reset: {ex.Message}");
      }

      try
      {
        derivationDispatcher.ResumeAfterReset();
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Derivation dispatcher could not resume after reset: {ex.Message}");
      }

      return Task.CompletedTask;
    });
peopleService.ChangeSink = app.Services.GetService<ILibraryChangeSink>();

app.MapHostFolders();
app.MapNativeFolderPicker();
app.MapAddPhotos(databaseBootstrap.DatabasePath);
app.MapExportEndpoints();
app.MapImportUndo(databaseBootstrap.DatabasePath, engineDerivations);
Minnex.Photos.Sidecar.Stories.ImportTracks.MapImportTracks(app, databaseBootstrap.DatabasePath);
app.MapImportProblems(databaseBootstrap.DatabasePath);
// Only the API answers unknown paths itself; other paths are the app's (UseApp) or plain 404s.
app.MapFallback("/api/{**path}", async context =>
{
  await WriteErrorAsync(context, StatusCodes.Status404NotFound, "not_found", "Endpoint not found.");
});

var scheduler = app.Services.GetRequiredService<PipelineSchedulerService>();
networkDevices.Changed += () =>
{
  (computePool as NodeComputePool)?.InvalidateStatusCache();
  scheduler.Wake();
};
UserFacts? userFacts = null;
Minnex.Photos.Sidecar.Stories.HealthWorkoutImports? healthWorkouts = null;
Task? startupPruneTask = null;
try
{
  if (databaseBootstrap.Ready)
  {
    libraryFeed.Start(app.Services.GetServices<IFacetSource>().ToArray(), app.Services.GetServices<ILibraryRowSource>().ToArray());
  }
  else
  {
    libraryFeed.Unavailable($"The library database is not ready: {databaseBootstrap.ErrorMessage}");
  }

  await app.StartAsync();
  if (databaseBootstrap.Ready)
  {
    // Historical work-queue pruning runs asynchronously after Kestrel listens so startup never blocks on old jobs.
    startupPruneTask = Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      JobSubtaskItemPruning.RunStartupCleanup(databaseBootstrap.DatabasePath, app.Lifetime.ApplicationStopping);
    });
    // The text side of the image readings goes to the model lanes before the first image batch.
    _ = aiFastPath.PrepareReadingsAsync(app.Lifetime.ApplicationStopping);
    scheduler.JobReachedEnd += jobId => _ = Task.Run(async () =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      try
      {
        await uncheckedPhotos.AskAfterAsync(jobId, app.Lifetime.ApplicationStopping);
      }
      catch (OperationCanceledException)
      {
      }
      catch (Exception ex) when (ex is SqliteException or IOException)
      {
        Console.Error.WriteLine($"The photos left unchecked could not be asked for after a job ended: {ex.Message}");
      }
    });
    scheduler.Start();
    // Items that a lost graphics device failed, and photos that waited for the model runtime, are tried again: at the
    // start, and while the engine runs each time the model runtime can run again.
    _ = Task.Run(async () =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      void Retry()
      {
        try
        {
          DeviceLossRetry.Run(databaseBootstrap.DatabasePath, app.Services.GetRequiredService<PipelineRerunService>(), Console.WriteLine);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
          Console.WriteLine($"Could not look for items that a lost graphics device failed: {ex.Message}");
        }
      }

      Retry();
      using var every = new PeriodicTimer(DeviceLossRetry.Interval);
      try
      {
        while (await every.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
        {
          if (modelRuntime.UnavailableReason is null && modelRuntime.Status().GpuLost is null)
          {
            Retry();
          }
        }
      }
      catch (OperationCanceledException)
      {
      }
    });
    derivationDispatcher.Start();
    folderWatching.Start();
    if (composition.UseNode)
    {
      userFacts = new UserFacts(
          databaseBootstrap.DatabasePath,
          () => new FactsSync(
              () => PipelineSqlite.OpenReadWrite(databaseBootstrap.DatabasePath),
              UserFacts.CreateSyncOptions(EngineLaunch.Version, line => Console.WriteLine($"Minnex User: {line}"))),
          cancellationToken => UserApi.EnsureUserAsync(cancellationToken: cancellationToken),
          intentService.Execute);
      userFacts.Start();
      healthWorkouts = new Minnex.Photos.Sidecar.Stories.HealthWorkoutImports(
          databaseBootstrap.DatabasePath,
          healthLink!,
          app.Services.GetRequiredService<PipelineJobCreationService>(),
          scheduler);
      healthWorkouts.Start();
    }
    // Photos whose tags name a cat or a dog and that have no current detection get their animals found, at the start
    // and whenever species are written for photos. Whether the animal models are installed is checked at each run.
    void RequestPets() => PetDetectionRules.RequestMissing(databaseBootstrap.DatabasePath, engineDerivations, DetectPetsStageExecutor.IsInstalled(modelRuntime));
    var petWatch = PetDetectionRules.Watch(databaseBootstrap.DatabasePath, RequestPets);
    app.Lifetime.ApplicationStopping.Register(petWatch.Dispose);
    if (studioJobs is not null)
    {
      // Jobs that were running when the engine stopped are followed again; a result that waited a day goes, and one whose
      // photo was hidden or blurred since goes within minutes (a read of the few jobs that hold one).
      studioJobs.Resume();
      _ = Task.Run(async () =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        using var every = new PeriodicTimer(TimeSpan.FromMinutes(10));
        try
        {
          while (await every.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
          {
            try
            {
              studioJobs.ExpireHeld();
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
              Console.Error.WriteLine($"The held results of Minnex Studio could not be looked over now: {ex.Message}");
            }
          }
        }
        catch (OperationCanceledException)
        {
        }
      });
    }
    // Items that an older version of the camera rules derived are derived again in the background. Each check runs
    // on its own, so one that fails leaves the others to run; what it left undone is asked for again at the next start.
    _ = Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      void Check(string what, Action check)
      {
        try
        {
          check();
        }
        catch (Exception ex)
        {
          Console.Error.WriteLine($"The {what} check could not bring the library up to date: {ex.Message}");
        }
      }

      // The previews of a library made before are stored relative to its folder, so the library can be moved.
      Check("library paths", () => LibraryPathRules.RequestStale(databaseBootstrap.DatabasePath, engineDerivations));
      Check("previews", () =>
      {
        var gone = missingPreviews.RequestMissing();
        if (gone > 0)
        {
          Console.WriteLine(JsonSerializer.Serialize(new { @event = "library.files", message = $"The previews of {gone} photos are gone from {libraryHome.FilesFolder}; they are made again." }));
        }
      });
      Check("camera rules", () => CameraQuirkVersions.RequestStaleIfVersionChanged(databaseBootstrap.DatabasePath, engineDerivations));
      Check("image reading rules", () => ReadImageStageExecutor.RequestStaleIfVersionChanged(databaseBootstrap.DatabasePath, engineDerivations));
      Check("face attribute rules", () => ReadFacesStageExecutor.RequestStaleIfVersionChanged(databaseBootstrap.DatabasePath, modelRuntime.Options.ImageModelId, engineDerivations, modelRuntime.Registry));
      Check("story rules", () => Minnex.Photos.Sidecar.Stories.StoryRules.RequestStale(databaseBootstrap.DatabasePath, engineDerivations));
      Check("merged photos", () => FusionStore.RequestStale(databaseBootstrap.DatabasePath, engineDerivations));
      // Rows a write brought back for photos merged away or taken out, before the engine writer kept them out, go once.
      Check("gone photos", () => GoneMinnexItemRows.Clean(databaseBootstrap.DatabasePath, engineDerivations, people: peopleService));
      Check("stack rules", () => StackLevelRules.RequestStale(databaseBootstrap.DatabasePath, engineDerivations));
      Check("pick score rules", () => PickScoreDerivation.RequestStale(databaseBootstrap.DatabasePath, engineDerivations));
      // Faces found on several files of a photo fold into the faces of the file it shows, batch by batch.
      Check("face copy rules", () => FaceCopyRules.Run(databaseBootstrap.DatabasePath, intentService, engineDerivations));
      // Nested auto-detected animal boxes (e.g. a pet's head inside its full body) fold into the enclosing animal box.
      Check("pet suppression rules", () => PetSuppressionRules.Run(databaseBootstrap.DatabasePath, intentService, engineDerivations));
      // Copies refused by rules that changed are found again, and photos whose time older rules chose take it again.
      Check("copy rules", () => CopyRules.RequestStale(databaseBootstrap.DatabasePath, engineDerivations));
      // Photos merged by older rules for the file they show are merged again to show their richer file.
      Check("shown file rules", () => ShownFileRules.RequestStale(databaseBootstrap.DatabasePath, engineDerivations));
      Check("pet detections", RequestPets);
      Check("sensitivity settings", () =>
      {
        using var connection = PipelineSqlite.OpenReadWrite(databaseBootstrap.DatabasePath);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var applied = aiFastPath.Sensitivity.ApplySettings(command);
        transaction.Commit();
        if (applied.Any)
        {
          aiFastPath.Changes.Publish(applied, LibraryChangeCause.Sweep);
        }
      });
      Check("unchecked photos", () => uncheckedPhotos.Ask());
    });
    // The photos read before their tags' species were kept get them from their stored tags, batch by batch.
    _ = Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      try
      {
        ItemSpeciesFill.Run(databaseBootstrap.DatabasePath, aiFastPath.Vocabularies, Console.WriteLine, app.Lifetime.ApplicationStopping);
        PetDetectionRules.Changed(databaseBootstrap.DatabasePath);
      }
      catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or InvalidDataException)
      {
        Console.Error.WriteLine($"Pets: the animals in the stored tags of photos read before could not be looked through yet; the next start goes on: {ex.Message}");
      }
    });
    // The dHashes a library held before they were indexed join the index, so new files find the photos they copy; a
    // fill that fails is tried again until it is done, while the copy steps that wait for it say so.
    _ = Task.Run(async () =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      await DhashSegmentStore.FillUntilFilledAsync(
          databaseBootstrap.DatabasePath,
          failure => Console.Error.WriteLine($"The picture index could not be filled yet; it is tried again: {failure.Message}"),
          app.Lifetime.ApplicationStopping).ConfigureAwait(false);
    });
    // Once the names load, places named from other geodata or by other naming rules are named again.
    _ = geodata.Namer.ContinueWith(
        loaded =>
        {
          if (!loaded.IsCompletedSuccessfully || !geodata.KnowsItsData)
          {
            return;
          }

          PlacesNamedAgain.Request(databaseBootstrap.DatabasePath, geodata, engineDerivations);
          // New areas are downloaded without asking when the user chose so.
          detailedMaps.StartIfAutomatic();
        },
        TaskScheduler.Default);
    // Once the time zones have loaded, items fused without them are read in the zone of their place.
    _ = geodata.TimeZones.ContinueWith(
        loaded =>
        {
          if (!loaded.IsCompletedSuccessfully || loaded.Result is null)
          {
            return;
          }

          try
          {
            using var connection = PipelineSqlite.OpenRead(databaseBootstrap.DatabasePath);
            CaptureTimeZones.RequestUnzoned(connection, engineDerivations);
          }
          catch (SqliteException ex)
          {
            Console.Error.WriteLine($"The time-zone check could not read the library: {ex.Message}");
          }
        },
        TaskScheduler.Default);
    _ = libraryFeed.Ready.ContinueWith(_ => app.Services.GetRequiredService<LibrarySearches>().WarmUpAsync(CancellationToken.None), TaskScheduler.Default);
  }

  effectiveBindingUri = ResolveStartedUrl(app, bindingUri);
  var ownAddress = new Uri($"http://127.0.0.1:{effectiveBindingUri.Port}");
  var tlsAddress = loopbackTls is not null && ResolveStartedTlsUrl(app) is { } startedTlsUri
      ? new Uri($"https://127.0.0.1:{startedTlsUri.Port}")
      : null;
  capabilityRoutes.BaseAddress = ownAddress;
  engineLaunch.Listening(ownAddress, tlsAddress, loopbackTls?.CertSha256);
  _ = libraryHome.SweepOrphanedCachesAsync(app.Lifetime.ApplicationStopping);
  if (composition.UseNode)
  {
    _ = nodeLink.ConnectAsync(app.Lifetime.ApplicationStopping);
    if (modelRuntime.Status().BatchDevice.Kind != ModelDeviceKind.Cpu)
    {
      _ = new GpuLease(new NodeGpuLeases(nodeLink), () => modelRuntime.Status().Lanes.Any(lane => lane.PendingBackground > 0 || lane.RunningBackground is not null), modelRuntime.HoldLive, Console.WriteLine).RunAsync(app.Lifetime.ApplicationStopping);
    }
  }

  if (databaseBootstrap.Ready)
  {
    _ = Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      PipelineSqlite.Optimize(databaseBootstrap.DatabasePath);
    });
    _ = new MealBackfill(databaseBootstrap.DatabasePath, engineDerivations, Console.WriteLine, mealRetries, aiPolicy: networkDevices).RunAsync(app.Lifetime.ApplicationStopping);
  }

  if (args.Contains(EngineLaunch.StopWhenIdleOption, StringComparer.Ordinal))
  {
    _ = engineLaunch.StopWhenIdleAsync(() => EngineWorks(databaseBootstrap.DatabasePath), app.Lifetime.StopApplication, app.Lifetime.ApplicationStopping);
  }
  Console.WriteLine(JsonSerializer.Serialize(new
  {
    @event = "sidecar.started",
    service = ServiceName,
    mode = RuntimeMode,
    url = FormatSidecarUrl(effectiveBindingUri),
  }));
  if (accessKey is not null)
  {
    // The key itself stays out of the output, which logs keep: it is in the OS credential store.
    Console.WriteLine($"Other devices open http://{System.Net.Dns.GetHostName()}:{effectiveBindingUri.Port}/?{AccessKey.QueryName}= followed by the access key, which `{AccessKeyCommand.CommandName}` shows on this computer.");
  }

  await app.WaitForShutdownAsync();
}
finally
{
  engineLaunch.Stopped();
  await derivationDispatcher.StopAsync();
  if (userFacts is not null)
  {
    await userFacts.DisposeAsync();
  }

  if (healthWorkouts is not null)
  {
    await healthWorkouts.DisposeAsync();
  }

  if (studioJobs is not null)
  {
    await studioJobs.DisposeAsync();
  }

  await scheduler.StopAsync();
  if (startupPruneTask is not null)
  {
    await startupPruneTask;
  }
  // After the scheduler: its last stage items may still ask Minnex Health and write the tags of an exported file.
  healthLink?.Dispose();
  exportTagWriter.Dispose();
  // After the scheduler: the last changes of the stages go into the view before it is saved.
  await libraryFeed.StopAsync();
  peopleService.Dispose();
  modelRuntime.Dispose();
  // Last: every other user of the library database has ended, so the write-ahead file can be started over.
  if (databaseBootstrap.Ready)
  {
    PipelineSqlite.Optimize(databaseBootstrap.DatabasePath);
    PipelineSqlite.CheckpointAtStop(databaseBootstrap.DatabasePath);
  }
}

return 0;

static void EmitStartupStep(string phase, string label)
{
  Console.WriteLine("MINNEX_STARTUP_STEP " + JsonSerializer.Serialize(new { phase, label }));
}

static (int LaneBudget, string? Error) ResolvePipelineLaneBudget()
{
  var value = Environment.GetEnvironmentVariable("MINNEX_PIPELINE_LANE_BUDGET");
  var defaultBudget = PipelineLaneBudget.DefaultPermits;
  if (string.IsNullOrWhiteSpace(value))
  {
    return (defaultBudget, null);
  }

  return int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var budget) && budget > 0
          ? (budget, null)
          : (defaultBudget, $"MINNEX_PIPELINE_LANE_BUDGET must be a positive integer; got '{value}'.");
}

static Func<ExternalToolSlotSource, MetadataToolAdapterSet> ProductionMetadataTools()
{
  var extractionToolOptions = MetadataExtractionToolOptions.FromEnvironment(Environment.GetEnvironmentVariable);
  return slotSource =>
  {
    var launcher = new DefaultExternalProcessLauncher();
    var locator = new MetadataToolLocator(launcher);
    return new MetadataToolAdapterSet(
            new ExiftoolStayOpenAdapter(launcher, locator, extractionToolOptions),
            new FfprobeAdapter(launcher, locator, extractionToolOptions, slotSource));
  };
}

static object ReadRuntimeContract(Uri bindingUri, SidecarComposition composition, string[] arguments) => new
{
  service = ServiceName,
  mode = RuntimeMode,
  allowedMethods = new[] { "health", "ready", "librarySource", "runtime.shutdown" },
  processingProfile = composition.ProcessingProfile,
  networkDisabled = Environment.GetEnvironmentVariable("MINNEX_DISABLE_NETWORK") == "1",
  librarySourceRoot = ResolveLibrarySourceRoot(),
  libraryFolder = LibraryLocation.Resolve(DataOptionOf(arguments)).Folders?.Data,
  sidecarUrl = FormatSidecarUrl(bindingUri),
};

static Task WriteExceptionAsync(HttpContext context, Exception exception) => exception switch
{
  StageRegistryException ex => WriteErrorAsync(context, StatusForPipelineCode(ex.Code), ex.Rule, ex.Message, new
  {
    stageId = ex.StageId?.Value,
    fieldName = ex.FieldName?.Value,
    relatedStageIds = ex.RelatedStageIds.Select(stageId => stageId.Value),
  }),
  PipelineDagResolutionException ex => WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Rule, ex.Message, new
  {
    stageId = ex.StageId?.Value,
    fieldName = ex.FieldName?.Value,
    cyclePath = ex.CyclePath.Select(stageId => stageId.Value),
  }),
  PipelineJobCreationException ex => WriteErrorAsync(context, StatusForPipelineCode(ex.Code), ex.Rule, ex.Message, new
  {
    stageId = ex.StageId?.Value,
    fieldName = ex.FieldName?.Value,
  }),
  PipelineSchedulerException ex => WriteErrorAsync(context, StatusForPipelineCode(ex.Code), ex.Rule, ex.Message),
  ArgumentException ex => WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_request", ex.Message),
  _ => WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "internal_error", "Internal sidecar runtime error."),
};

static int StatusForPipelineCode(PipelineErrorCode code) => code switch
{
  PipelineErrorCode.NotFound => StatusCodes.Status404NotFound,
  PipelineErrorCode.Conflict => StatusCodes.Status409Conflict,
  PipelineErrorCode.InvalidStateTransition => StatusCodes.Status409Conflict,
  _ => StatusCodes.Status400BadRequest,
};

static async Task WriteErrorAsync(HttpContext context, int statusCode, string code, string message, object? details = null)
{
  context.Response.StatusCode = statusCode;
  await context.Response.WriteAsJsonAsync(ErrorBody(context, code, message, details));
}

static Task WriteMethodNotAllowedAsync(HttpContext context, string allowedMethods)
{
  context.Response.Headers["Allow"] = allowedMethods;
  return WriteErrorAsync(context, StatusCodes.Status405MethodNotAllowed, "method_not_allowed", "Method not allowed.");
}

static string ErrorCodeForStatus(int statusCode) => statusCode switch
{
  StatusCodes.Status404NotFound => "not_found",
  StatusCodes.Status405MethodNotAllowed => "method_not_allowed",
  _ => "http_error",
};

static string ErrorMessageForStatus(int statusCode) => statusCode switch
{
  StatusCodes.Status404NotFound => "Endpoint not found.",
  StatusCodes.Status405MethodNotAllowed => "Method not allowed.",
  _ => "HTTP error.",
};

static bool IsKnownEndpointPath(PathString path, bool diagnosticsErrorEndpointEnabled) => !string.IsNullOrEmpty(AllowedMethodsForPath(path, diagnosticsErrorEndpointEnabled));

static string AllowedMethodsForPath(PathString path, bool diagnosticsErrorEndpointEnabled)
{
  if (string.Equals(path.Value, "/api/app/runtime/shutdown", StringComparison.Ordinal))
  {
    return "POST";
  }

  if (AllowedMethodsForDiscoveryScanPath(path) is { Length: > 0 } scanAllowedMethods)
  {
    return scanAllowedMethods;
  }

  if (AllowedMethodsForJobPath(path) is { Length: > 0 } jobAllowedMethods)
  {
    return jobAllowedMethods;
  }

  if (IsReadEndpointPath(path)
          || (diagnosticsErrorEndpointEnabled && string.Equals(path.Value, "/api/app/diagnostics/error", StringComparison.Ordinal)))
  {
    return "GET, HEAD";
  }

  return string.Empty;
}

static bool IsReadEndpointPath(PathString path) => string.Equals(path.Value, "/api/app/health", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/app/ready", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/app/library-source", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/app/resolution/rulesets", StringComparison.Ordinal)
        || IsPrefixedResource(path, "/api/app/resolution/rulesets/")
        || string.Equals(path.Value, "/api/app/stages", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/app/stages/dag", StringComparison.Ordinal)
        || IsPrefixedResource(path, "/api/app/stages/")
        || string.Equals(path.Value, "/api/app/config/profiles", StringComparison.Ordinal)
        || IsPrefixedResource(path, "/api/app/config/profiles/")
        || string.Equals(path.Value, "/api/app/config/hardware", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/app/openapi.json", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/app/openapi.yaml", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/app/surfaces-openapi.json", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/docs", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/docs/scalar.js", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/docs/init.js", StringComparison.Ordinal)
        || string.Equals(path.Value, "/api/docs/standalone.js.map", StringComparison.Ordinal);

static bool IsPrefixedResource(PathString path, string prefix) => path.Value is { } value
        && value.StartsWith(prefix, StringComparison.Ordinal)
        && value.Length > prefix.Length
        && !value[prefix.Length..].Contains('/', StringComparison.Ordinal);

static string AllowedMethodsForDiscoveryScanPath(PathString path)
{
  var value = path.Value;
  if (string.Equals(value, "/api/app/discovery/scan", StringComparison.Ordinal))
  {
    return "POST";
  }

  if (value is null || !value.StartsWith("/api/app/discovery/scan/", StringComparison.Ordinal))
  {
    return string.Empty;
  }

  var scanToken = value["/api/app/discovery/scan/".Length..];
  return scanToken.Length > 0 && !scanToken.Contains('/', StringComparison.Ordinal) ? "DELETE" : string.Empty;
}

static string AllowedMethodsForJobPath(PathString path)
{
  var value = path.Value;
  if (string.Equals(value, "/api/app/jobs", StringComparison.Ordinal))
  {
    return "GET, HEAD, POST";
  }

  if (value is null || !value.StartsWith("/api/app/jobs/", StringComparison.Ordinal))
  {
    return string.Empty;
  }

  var parts = value["/api/app/jobs/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
  return parts switch
  {
    { Length: 1 } when parts[0] == "pause-all" => "POST",
    { Length: 1 } when parts[0] == "resume-all" => "POST",
    { Length: 1 } => "GET, HEAD",
    { Length: 2 } when parts[1] is "pause" or "resume" or "cancel" => "PATCH",
    { Length: 2 } when parts[1] is "rerun" => "POST",
    { Length: 2 } when parts[1] is "log" or "subtasks" or "source-folders" or "extraction-summary" or "resolution-summary" or "tallies" or "arrivals" => "GET, HEAD",
    { Length: 3 } when parts[1] == "subtasks" => "GET, HEAD",
    { Length: 4 } when parts[1] == "subtasks" && parts[3] is "pause" or "resume" or "cancel" => "PATCH",
    { Length: 4 } when parts[1] == "subtasks" && parts[3] == "items" => "GET, HEAD",
    { Length: 5 } when parts[1] == "subtasks" && parts[3] == "items" => "GET, HEAD",
    _ => string.Empty,
  };
}

static bool IsMethodAllowed(string allowedMethods, string method) => allowedMethods
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Contains(method, StringComparer.OrdinalIgnoreCase);

static Uri ResolveStartedUrl(WebApplication app, Uri configuredUri)
{
  var server = app.Services.GetRequiredService<IServer>();
  var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
  var startedUri = addresses?
      .Select(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri : null)
      .FirstOrDefault(uri => uri is not null && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));
  return startedUri ?? configuredUri;
}

static Uri? ResolveStartedTlsUrl(WebApplication app)
{
  var server = app.Services.GetRequiredService<IServer>();
  var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
  return addresses?
      .Select(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri : null)
      .FirstOrDefault(uri => uri is not null && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Whether a job runs or waits to run.</summary>
static bool EngineWorks(string databasePath)
{
  try
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM jobs WHERE state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled'));";
    return (long)command.ExecuteScalar()! != 0;
  }
  catch (SqliteException)
  {
    return true;
  }
}

/// <summary>The folder after the engine's --data option, or null when it has none.</summary>
static string? DataOptionOf(string[] arguments)
{
  var at = Array.IndexOf(arguments, LibraryLocation.DataOption);
  return at >= 0 && at + 1 < arguments.Length ? arguments[at + 1] : null;
}

static string? ResolveLibrarySourceRoot()
{
  var root = Environment.GetEnvironmentVariable("MINNEX_LIBRARY_SOURCE_ROOT");
  return string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root);
}


/// <summary>Why the photo library folder may not be used: it is in the source folders. Null when it is outside them.</summary>
static string? LibraryInsideSourceError(string libraryFolder, string? librarySourceRoot)
{
  if (string.IsNullOrWhiteSpace(librarySourceRoot))
  {
    return null;
  }

  var relativePath = Path.GetRelativePath(librarySourceRoot, libraryFolder);
  return relativePath == "."
          || (!Path.IsPathFullyQualified(relativePath)
                  && !relativePath.Equals("..", StringComparison.Ordinal)
                  && !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                  && !relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
      ? "The library folder (MINNEX_PHOTOS_HOME) must be outside MINNEX_LIBRARY_SOURCE_ROOT so validation runs never write into source library folders."
      : null;
}

static bool TryParseBindingUrl(string value, bool allowExternalBinding, out Uri uri)
{
  if (Uri.TryCreate(value, UriKind.Absolute, out uri!)
          && uri.Scheme == Uri.UriSchemeHttp
          && (allowExternalBinding || IsLoopbackHost(uri.Host))
          && string.IsNullOrEmpty(uri.UserInfo)
          && string.IsNullOrEmpty(uri.Query)
          && string.IsNullOrEmpty(uri.Fragment)
          && string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
  {
    return true;
  }

  uri = new Uri("http://127.0.0.1:44741");
  return false;
}

static bool IsLoopbackHost(string host)
{
  if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
  {
    return true;
  }

  return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
}

static IReadOnlyList<string> ProfileNames() => new[] { "safe", "standard", "full", "max" };

static StageId[] ParseStageIds(string value, IStageRegistry stageRegistry)
{
  if (string.IsNullOrWhiteSpace(value))
  {
    return stageRegistry.ListStages().Select(stage => stage.StageId).ToArray();
  }

  return value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
          .Select(stageId => new StageId(stageId))
          .ToArray();
}

static FieldName[] ParseFieldNames(string value)
{
  if (string.IsNullOrWhiteSpace(value))
  {
    return Array.Empty<FieldName>();
  }

  return value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
          .Select(field => new FieldName(field))
          .ToArray();
}

static object ToStageResponse(StageContract stage, StageAvailabilityStatus availability) => new
{
  id = stage.StageId.Value,
  stage.DisplayName,
  stage.Description,
  category = CategoryWire(stage.Category),
  executionClass = ExecutionClassWire(stage.ExecutionClass),
  contract = new
  {
    requires = stage.Requires.Select(field => field.Value),
    produces = stage.Produces.Select(field => field.Value),
    optional = stage.Optional.Select(field => field.Value),
    optionalGates = stage.OptionalGates.Select(field => field.Value),
  },
  scopePolicy = stage.ScopePolicy is null ? null : ScopePolicyWire(stage.ScopePolicy.Value),
  stage.EstimatedCostPerItem,
  stage.Retryable,
  stage.Idempotent,
  stage.DefaultPriority,
  availability = new
  {
    available = availability.Available,
    reason = availability.Reason,
  },
};

static object ToProfileResponse(PipelineParallelismProfileDefinition profile) => new
{
  profile.Name,
  profile.SubtaskSlots,
  profile.StreamingItemWorkers,
  profile.ConvergenceBudget,
  itemWorkersByExecutionClass = profile.ItemWorkersByExecutionClass.ToDictionary(pair => ExecutionClassWire(pair.Key), pair => pair.Value, StringComparer.Ordinal),
  hardware = ToHardwareResponse(profile.HardwareFacts),
};

static object ToHardwareResponse(PipelineHardwareFacts hardware) => new
{
  hardware.CpuCores,
  hardware.AvailableMemoryBytes,
  diskKind = DiskKindWire(hardware.DiskKind),
  hardware.HasGpu,
};

// The device that runs batch model work, what each execution provider does on this machine, and
// the model files that run on the CPU instead of the graphics adapter, with the reason.
static object ToModelRuntimeResponse(ModelRuntimeStatus status, string modelsRoot) => new
{
  batchDevice = new { kind = status.BatchDevice.Key, name = status.BatchDevice.Name },
  note = status.DeviceNote,
  executionProviders = status.Providers.Select(provider => new { name = provider.Name, state = provider.State, reason = provider.Reason }),
  cpuFallbacks = status.CpuFallbacks
      .OrderBy(entry => entry.Key, StringComparer.Ordinal)
      .Select(entry => new { model = Path.GetRelativePath(modelsRoot, entry.Key).Replace('\\', '/'), reason = entry.Value }),
  lanes = status.Lanes.Select(lane => new
  {
    device = lane.Device,
    pendingBackground = lane.PendingBackground,
    pendingInteractive = lane.PendingInteractive,
    runningBackground = lane.RunningBackground,
    completedRuns = lane.CompletedRuns,
    loadedModels = lane.LoadedSessions.Select(path => Path.GetRelativePath(modelsRoot, path).Replace('\\', '/')),
    runs = (lane.Runs ?? Array.Empty<ModelRunTotals>()).Select(run => new
    {
      model = Path.GetRelativePath(modelsRoot, run.ModelPath).Replace('\\', '/'),
      count = run.Runs,
      queuedMs = run.QueuedMilliseconds,
      gateWaitMs = run.GateWaitMilliseconds,
      runMs = run.RunMilliseconds,
    }),
  }),
};

static DiscoveryScanRequest ToDiscoveryScanRequest(DiscoveryScanApiRequest request)
{
  ArgumentNullException.ThrowIfNull(request);
  return new DiscoveryScanRequest(
          request.SourceFolders ?? Array.Empty<string>(),
          request.ScanToken,
          new DiscoveryWalkOptions(
                  request.ScanOptions?.FollowSymlinks ?? true,
                  request.ScanOptions?.IncludeHidden ?? false));
}

static object ToDiscoveryScanResponse(DiscoveryScanResult result, HttpContext context) => new
{
  result.ScanToken,
  result.State,
  folders = result.Folders.Select(folder => new
  {
    folder.SelectedPath,
    folder.NormalizedPath,
    folder.State,
    folder.MediaCount,
    folder.WarningCount,
    warnings = folder.Warnings.Select(warning => new
    {
      warning.WarningType,
      warning.Path,
      warning.Message,
    }),
    error = folder.Error is null ? null : new
    {
      folder.Error.Code,
      folder.Error.Message,
    },
  }),
  events = result.Events.Select(evt => new
  {
    evt.Event,
    payload = new
    {
      evt.Payload.ScanToken,
      evt.Payload.SelectedPath,
      evt.Payload.NormalizedPath,
      evt.Payload.State,
      evt.Payload.MediaCount,
      evt.Payload.WarningCount,
      evt.Payload.ErrorCode,
      evt.Payload.Message,
    },
    evt.TraceId,
    evt.SpanId,
  }),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
};

static object ToDiscoveryScanCancelResponse(DiscoveryScanCancelResult result, HttpContext context) => new
{
  result.ScanToken,
  result.Cancelled,
  result.State,
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
};

static PipelineJobCreationRequest ToJobCreationRequest(PipelineJobApiCreateRequest request)
{
  ArgumentNullException.ThrowIfNull(request);
  var jobParams = request.JobParams ?? request.JobParamsSnake;
  return new PipelineJobCreationRequest(
          ParseJobType(request.Type),
          request.Name ?? string.Empty,
          ParseStageIdList(request.Stages),
          ParseFieldNameList(request.Gates),
          string.IsNullOrWhiteSpace(request.Profile) ? "standard" : request.Profile,
          ToParallelismConfig(request.Overrides),
          CloneJsonElement(jobParams),
          request.SeedItems,
          request.SourceJobId,
          string.IsNullOrWhiteSpace(request.Scope) ? null : ParseRerunScope(request.Scope),
          ToPeerPriorityOverrides(request.PeerPriorityOverrides),
          ParseOptionalStageId(request.Stage));
}

static StageId? ParseOptionalStageId(string? value)
{
  if (value is null)
  {
    return null;
  }

  try
  {
    return new StageId(value);
  }
  catch (ArgumentException ex)
  {
    throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "invalid_rerun_stage", ex.Message);
  }
}

static PipelineJobType ParseJobType(string? value) => value switch
{
  "import" => PipelineJobType.Import,
  "enrichment" => PipelineJobType.Enrichment,
  "rerun" => PipelineJobType.Rerun,
  _ => throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "invalid_job_type", "Job type must be import, enrichment, or rerun."),
};

static RerunScope ParseRerunScope(string value) => value switch
{
  "all" => RerunScope.All,
  "failed" => RerunScope.Failed,
  "pending" => RerunScope.Pending,
  _ => throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "invalid_rerun_scope", "Rerun scope must be all, failed, or pending."),
};

static StageId[] ParseStageIdList(IReadOnlyList<string>? values)
{
  if (values is null || values.Count == 0)
  {
    throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "no_enabled_stages", "At least one stage must be enabled.");
  }

  return values.Select(value => new StageId(value)).ToArray();
}

static FieldName[] ParseFieldNameList(IReadOnlyList<string>? values) => values is null
        ? Array.Empty<FieldName>()
        : values.Select(value => new FieldName(value)).ToArray();

static PipelineParallelismConfig? ToParallelismConfig(PipelineParallelismApiConfig? config)
{
  if (config is null)
  {
    return null;
  }

  return new PipelineParallelismConfig(
          config.SubtaskSlots,
          config.StageOverrides?.ToDictionary(
                  pair => new StageId(pair.Key),
                  pair => new PipelineStageParallelismOverride(pair.Value.ItemWorkers)),
          config.ConvergenceBudget);
}

static IReadOnlyDictionary<StageId, int>? ToPeerPriorityOverrides(IReadOnlyDictionary<string, int>? overrides) => overrides is null
        ? null
        : overrides.ToDictionary(pair => new StageId(pair.Key), pair => pair.Value);

static JsonElement? CloneJsonElement(JsonElement? element) => element is null || element.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        ? null
        : element.Value.Clone();

static object ToCreatedJobResponse(CreatedPipelineJob created, HttpContext context) => new
{
  created.JobId,
  type = JobTypeWire(created.Type),
  created.Name,
  state = PipelineStateSerialization.SerializeJobState(created.State),
  dag = ToDagResponse(created.Dag),
  subtasks = created.Subtasks.Select(ToCreatedSubtaskResponse),
  createdAt = PipelineStateSerialization.FormatUtc(created.CreatedAt),
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
};

static object ToCreatedSubtaskResponse(CreatedPipelineSubtask subtask) => new
{
  subtask.SubtaskId,
  stageId = subtask.StageId.Value,
  subtask.DisplayName,
  executionClass = ExecutionClassWire(subtask.ExecutionClass),
  state = PipelineStateSerialization.SerializeSubtaskState(subtask.State),
};

static object? ToSlowdownResponse(PipelineJobSlowdown? slowed) => slowed is null
    ? null
    : new
    {
      kind = slowed.Kind,
      text = slowed.Text,
      since = slowed.Since,
    };

static object ToJobListRowResponse(PipelineJobListRow job, PipelineJobSlowdown? slowed) => new
{
  job.JobId,
  job.Type,
  job.Name,
  job.State,
  profile = job.Profile,
  speed = job.Profile is null ? null : AddPhotosEndpoints.SpeedOf(job.Profile),
  slowed = ToSlowdownResponse(slowed),
  counts = new
  {
    totalItems = job.TotalItems,
    completedItems = job.CompletedItems,
    failedItems = job.FailedItems,
    warningCount = job.WarningCount,
    errorCount = job.ErrorCount,
  },
  job.CreatedAt,
  job.StartedAt,
  job.CompletedAt,
  // The work a background job belongs to, whose reasons GET /api/app/work tells (EngineWork); null for an import.
  work = job.WorkId is null ? null : new { workId = job.WorkId },
  // The folder an export job writes to, whose progress GET /api/app/exports/{jobId} tells (ExportJobs); null for other jobs.
  export = job.ExportTargetFolder is null ? null : new { targetFolder = job.ExportTargetFolder },
};

static object ToJobSnapshotResponse(PipelineJobStateSnapshot job, IReadOnlyDictionary<string, string> waitReasons, PipelineJobSlowdown? slowed) => new
{
  job.JobId,
  type = JobTypeWire(job.JobType),
  job.Name,
  state = PipelineStateSerialization.SerializeJobState(job.DerivedState),
  persistedState = PipelineStateSerialization.SerializeJobState(job.PersistedState),
  counts = ToJobCountsResponse(job.Counts),
  enabledStages = ParseJsonArray(job.EnabledStagesJson),
  enabledGates = ParseJsonArray(job.EnabledGatesJson),
  resolvedDag = ParseJsonObject(job.ResolvedDagJson),
  job.Profile,
  speed = AddPhotosEndpoints.SpeedOf(job.Profile),
  slowed = ToSlowdownResponse(slowed),
  parallelismConfig = ParseJsonObject(job.ParallelismConfigJson),
  peerPriorityOverrides = ParseNullableJsonObject(job.PeerPriorityOverridesJson),
  jobParams = ParseJsonObject(job.JobParamsJson),
  // The folder an export job, or a rerun of one, writes to (ExportReports); null for other jobs.
  export = ExportOfJobParams(job.JobParamsJson),
  job.SourceJobId,
  job.RerunScope,
  job.CreatedAt,
  job.StartedAt,
  job.CompletedAt,
  subtasks = job.Subtasks.Select(subtask => ToSubtaskResponse(subtask, waitReasons)),
};

static object? ExportOfJobParams(string jobParamsJson)
{
  using var parameters = JsonDocument.Parse(jobParamsJson);
  return parameters.RootElement.ValueKind == JsonValueKind.Object
      && parameters.RootElement.TryGetProperty("export", out var export) && export.ValueKind == JsonValueKind.Object
      && export.TryGetProperty("targetFolder", out var folder) && folder.ValueKind == JsonValueKind.String
          ? new { targetFolder = folder.GetString() }
          : null;
}

static object ToJobCountsResponse(PipelineJobStateCounts counts) => new
{
  counts.TotalItems,
  counts.CompletedItems,
  counts.FailedItems,
  counts.WarningCount,
  counts.ErrorCount,
};

// waiting: why the subtask waits (PipelineWaitReason: turn, permit, threshold, upstream or picture_index), null while it works or has ended.
static object ToSubtaskResponse(PipelineSubtaskStateSnapshot subtask, IReadOnlyDictionary<string, string> waitReasons) => new
{
  subtask.SubtaskId,
  subtask.JobId,
  stageId = subtask.StageId.Value,
  subtask.DisplayName,
  executionClass = ExecutionClassWire(subtask.ExecutionClass),
  state = PipelineStateSerialization.SerializeSubtaskState(subtask.DerivedTerminalState ?? subtask.PersistedState),
  persistedState = PipelineStateSerialization.SerializeSubtaskState(subtask.PersistedState),
  derivedTerminalState = subtask.DerivedTerminalState is null ? null : PipelineStateSerialization.SerializeSubtaskState(subtask.DerivedTerminalState.Value),
  counts = new
  {
    total = subtask.Counts.TotalItems,
    ready = subtask.Counts.ReadyItems,
    queued = subtask.Counts.QueuedItems,
    active = subtask.Counts.ActiveItems,
    completed = subtask.Counts.CompletedItems,
    failed = subtask.Counts.FailedItems,
    blocked = subtask.Counts.BlockedItems,
  },
  blockedReasons = ParseJsonObject(subtask.BlockedReasonsJson),
  waiting = waitReasons.GetValueOrDefault(subtask.SubtaskId),
  lastCheckpoint = ParseNullableJsonObject(subtask.LastCheckpointJson),
  subtask.CreatedAt,
  subtask.StartedAt,
  subtask.CompletedAt,
};

static object ToItemResponse(PipelineItemRow item) => new
{
  item.ItemId,
  item.JobId,
  item.SubtaskId,
  item.FilePath,
  item.MinnexItemId,
  item.ItemIndex,
  item.State,
  item.BlockedReason,
  item.ErrorMessage,
  item.ErrorStack,
  outputFields = ParseNullableJsonObject(item.OutputFieldsJson),
  item.CreatedAt,
  item.StartedAt,
  item.CompletedAt,
};

static object ToExtractionSummaryResponse(RawMetadataExtractionSummary summary) => new
{
  summary.JobId,
  summary.RecordCount,
  summary.FieldCount,
  sourceCategoryCounts = summary.SourceCategoryCounts,
  summary.WarningCount,
  summary.FailedItemCount,
  summary.BlockedItemCount,
  technicalProfile = new
  {
    summary.TechnicalProfileRecordCount,
    summary.TechnicalEvidenceCount,
  },
  sidecars = new
  {
    summary.SidecarCount,
    typeCounts = summary.SidecarTypeCounts,
  },
};

static object ToResolutionRuleResponse(ResolutionRuleEntry rule) => new
{
  rule.RuleId,
  rule.FieldName,
  rule.Priority,
  rule.SourceCategory,
  rule.SourcePattern,
  sourcePatternMatch = string.Equals(rule.SourcePattern, "*", StringComparison.Ordinal) ? "wildcard" : "exact",
  rule.IsDefault,
};

static object ToResolutionJobSummaryResponse(ResolutionJobSummary summary) => new
{
  summary.JobId,
  summary.ResolvedItemCount,
  summary.MissingRawMetadataCount,
  summary.ConflictCount,
  summary.WarningCountsByType,
  summary.SourceDistribution,
  summary.NullableFieldCounts,
  problemItems = summary.ProblemItems.Select(item => new { item.FileCopyId, displayName = BoundMetadataText(item.DisplayName, "string").Value, item.ConflictCount, item.NullableFieldCount }),
};

static object ToControlResponse(PipelineControlResult result, HttpContext context) => new
{
  result.JobId,
  result.SubtaskId,
  result.PreviousState,
  result.CurrentState,
  traceId = ReadTraceId(context),
  spanId = ReadSpanId(context),
};

static object ToEventResponse(PipelineJobEventSnapshot snapshot) => new
{
  snapshot.EventId,
  snapshot.JobId,
  snapshot.SubtaskId,
  snapshot.EventType,
  priority = PipelineStateSerialization.SerializeEventPriority(snapshot.Priority),
  snapshot.Message,
  details = ParseNullableJsonObject(snapshot.DetailsJson),
  snapshot.CreatedAt,
};

static object ToWarningResponse(PipelineJobWarningSnapshot snapshot) => new
{
  snapshot.WarningId,
  snapshot.JobId,
  snapshot.SubtaskId,
  snapshot.WarningType,
  priority = PipelineStateSerialization.SerializeEventPriority(snapshot.Priority),
  snapshot.Message,
  snapshot.ItemCount,
  details = ParseNullableJsonObject(snapshot.DetailsJson),
  snapshot.CreatedAt,
};

static object ToDagResponse(PipelineDag dag) => new
{
  nodes = dag.Nodes.Select(node => new
  {
    stageId = node.StageId.Value,
    node.DisplayName,
    category = CategoryWire(node.Category),
    executionClass = ExecutionClassWire(node.ExecutionClass),
    node.Tier,
    peerPriority = node.Priority,
  }),
  edges = dag.Edges.Select(edge => new
  {
    from = edge.FromStageId.Value,
    to = edge.ToStageId.Value,
    field = edge.FieldName.Value,
    type = DependencyTypeWire(edge.DependencyType),
  }),
  tiers = dag.Tiers.Select(tier => new { tier.Index, stageIds = tier.StageIds.Select(stageId => stageId.Value) }),
  peerGroups = dag.PeerGroups.Select(group => new
  {
    group.Tier,
    readinessFields = group.ReadinessFields.Select(field => field.Value),
    stageIds = group.StageIds.Select(stageId => stageId.Value),
  }),
};

static JsonElement ParseJsonObject(string json)
{
  using var document = JsonDocument.Parse(json);
  return document.RootElement.Clone();
}

static JsonElement ParseJsonArray(string json)
{
  using var document = JsonDocument.Parse(json);
  if (document.RootElement.ValueKind != JsonValueKind.Array)
  {
    throw new JsonException("Expected persisted pipeline JSON array.");
  }

  return document.RootElement.Clone();
}

static JsonElement? ParseNullableJsonObject(string? json)
{
  if (string.IsNullOrWhiteSpace(json))
  {
    return null;
  }

  return ParseJsonObject(json);
}

static IReadOnlyList<string> ParseCsvQuery(HttpContext context, string name)
{
  var value = context.Request.Query[name].ToString();
  if (string.IsNullOrWhiteSpace(value))
  {
    return Array.Empty<string>();
  }

  return value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
          .Select(token => token.ToLowerInvariant())
          .ToArray();
}

static string? NormalizeOptionalQueryValue(HttpContext context, string name)
{
  var value = context.Request.Query[name].ToString();
  return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

static string JobTypeWire(PipelineJobType jobType) => jobType switch
{
  PipelineJobType.Import => "import",
  PipelineJobType.Enrichment => "enrichment",
  PipelineJobType.Rerun => "rerun",
  _ => jobType.ToString(),
};

static object BuildOpenApiDocument(IStageRegistry stageRegistry, HttpContext context) => new Dictionary<string, object>(StringComparer.Ordinal)
{
  ["openapi"] = "3.1.0",
  ["info"] = new { title = "Minnex.Photos Sidecar API", version = "0.2.20" },
  ["servers"] = new[] { new { url = ApiPrefix } },
  ["paths"] = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    ["/health"] = OpenApiGet("Health check"),
    ["/ready"] = OpenApiGet("Readiness check"),
    ["/minnex-items"] = OpenApiGet("Browse the minnex items of the library",
                        OpenApiQueryParameter("limit", "Maximum minnex items to return (1-500)", "integer"),
                        OpenApiQueryParameter("offset", "Zero-based minnex item offset", "integer"),
                        OpenApiQueryParameter("includeMissing", "true to add minnex items without a present file copy", "boolean")),
    ["/minnex-items/{minnexItemId}"] = OpenApiGet("Get a minnex item",
                        OpenApiPathParameter("minnexItemId", "Minnex item identifier or alias", "MinnexItemId"),
                        OpenApiQueryParameter("include", "Comma-separated extras: fileCopies, provenance, history", "string")),
    ["/minnex-items/{minnexItemId}/content"] = OpenApiImageGet("Read the original a minnex item shows", OpenApiPathParameter("minnexItemId", "Minnex item identifier or alias", "MinnexItemId")),
    ["/minnex-items/{minnexItemId}/thumbnail"] = OpenApiImageGet("Read a minnex item thumbnail",
                        OpenApiPathParameter("minnexItemId", "Minnex item identifier or alias", "MinnexItemId"),
                        OpenApiQueryParameter("size", "Thumbnail tier: small, medium or large", "string"),
                        OpenApiQueryParameter("v", "Cache version from the library listing", "string")),
    ["/minnex-items/{minnexItemId}/display"] = OpenApiImageGet("Read the minnex item display image",
                        OpenApiPathParameter("minnexItemId", "Minnex item identifier or alias", "MinnexItemId"),
                        OpenApiQueryParameter("prefetch", "1 when the viewer loads the image ahead of showing it", "integer"),
                        OpenApiQueryParameter("rendition", "1 for the keyframe of a video the viewer otherwise plays from its original", "integer"),
                        OpenApiQueryParameter("v", "Cache version from the library listing", "string")),
    ["/minnex-items/{minnexItemId}/file-copies"] = OpenApiGet("Compare the file copies of a minnex item: roles, own values, the values it uses from each, pair decisions and the copies split off", OpenApiPathParameter("minnexItemId", "Minnex item identifier or alias", "MinnexItemId")),
    ["/minnex-items/{minnexItemId}/similar"] = OpenApiGet("List the look-alikes of a minnex item with its near-duplicate group and the evidence Tidy reads", OpenApiPathParameter("minnexItemId", "Minnex item identifier or alias", "MinnexItemId")),
    ["/minnex-items/{minnexItemId}/history"] = OpenApiGet("List the history of a minnex item: its identity events and user intent changes, newest first",
                        OpenApiPathParameter("minnexItemId", "Minnex item identifier or alias", "MinnexItemId"),
                        OpenApiQueryParameter("limit", "Maximum entries to return (1-500)", "integer"),
                        OpenApiQueryParameter("offset", "Zero-based entry offset", "integer")),
    ["/minnex-items/{minnexItemId}/provenance"] = OpenApiResolutionGet("Get the provenance of the resolved values of a minnex item", "ResolutionProvenanceListResponse", OpenApiPathParameter("minnexItemId", "Minnex item identifier or alias", "MinnexItemId")),
    ["/file-copies/{fileCopyId}"] = OpenApiGet("Get a file copy with its path history and revisions", OpenApiPathParameter("fileCopyId", "File copy identifier", "FileCopyId")),
    ["/file-copies/{fileCopyId}/content"] = OpenApiImageGet("Read the original of a file copy", OpenApiPathParameter("fileCopyId", "File copy identifier", "FileCopyId")),
    ["/file-copies/{fileCopyId}/thumbnail"] = OpenApiImageGet("Read a thumbnail of a file copy's active revision",
                        OpenApiPathParameter("fileCopyId", "File copy identifier", "FileCopyId"),
                        OpenApiQueryParameter("size", "Thumbnail tier: small, medium or large", "string")),
    ["/file-copies/{fileCopyId}/metadata-record"] = OpenApiMetadataGet("Get raw metadata record with bounded nested collections", "RawMetadataRecordResponse",
                        OpenApiPathParameter("fileCopyId", "File copy identifier", "FileCopyId"),
                        OpenApiQueryParameter("revision", "Revision identifier; the active revision when absent", "string"),
                        OpenApiQueryParameter("limit", "Maximum rows returned for each nested collection (1-500)", "integer"),
                        OpenApiQueryParameter("offset", "Zero-based offset applied to each nested collection", "integer")),
    ["/file-copies/{fileCopyId}/metadata-record/fields/{fieldName}"] = OpenApiMetadataGet("Get all raw provenance values for one metadata field", "RawMetadataFieldLookupResponse",
                        OpenApiPathParameter("fileCopyId", "File copy identifier", "FileCopyId"),
                        OpenApiPathParameter("fieldName", "Normalized lowercase metadata field name", "FieldName"),
                        OpenApiQueryParameter("revision", "Revision identifier; the active revision when absent", "string"),
                        OpenApiQueryParameter("limit", "Maximum values to return (1-500)", "integer"),
                        OpenApiQueryParameter("offset", "Zero-based value offset", "integer")),
    ["/file-copies/{fileCopyId}/resolution"] = OpenApiResolutionGet("Get the resolved values of a file copy", "FileCopyResolutionResponse", OpenApiPathParameter("fileCopyId", "File copy identifier", "FileCopyId")),
    ["/file-copies/{fileCopyId}/resolution/provenance"] = OpenApiResolutionGet("Get field resolution provenance", "ResolutionProvenanceListResponse", OpenApiPathParameter("fileCopyId", "File copy identifier", "FileCopyId")),
    ["/file-copies/{fileCopyId}/resolution/provenance/{fieldName}"] = OpenApiResolutionGet(
                        "Get field resolution provenance",
                        "ResolutionProvenanceResponse",
                        OpenApiPathParameter("fileCopyId", "File copy identifier", "FileCopyId"),
                        OpenApiPathParameter("fieldName", "Normalized lowercase metadata field name", "FieldName"),
                        OpenApiQueryParameter("include", "Optional comma-separated extras: candidates", "string"),
                        OpenApiQueryParameter("minnexItemId", "Optional minnex item id (with include=candidates) to include candidates across active copies of the item", "string")),
    ["/source-folders"] = OpenApiGet("List source folders"),
    ["/source-folders/{sourceFolderId}"] = OpenApiGet("Get a source folder", OpenApiPathParameter("sourceFolderId", "Source folder identifier", "SourceFolderId")),
    ["/stages"] = OpenApiGet("List registered stage contracts"),
    ["/stages/{stageId}"] = OpenApiGet("Get a registered stage contract", OpenApiPathParameter("stageId", "Registered stage identifier", "StageId")),
    ["/stages/dag"] = OpenApiGet("Resolve the DAG of the default import, or of the enabled stages and optional gates, with the library step order"),
    ["/jobs"] = OpenApiPath(
                        OpenApiOperation("get", "List jobs",
                                OpenApiQueryParameter("state", "Comma-separated job states to include", "string"),
                                OpenApiQueryParameter("type", "Job type to include", "string"),
                                OpenApiQueryParameter("search", "Case-sensitive job name search text", "string"),
                                OpenApiQueryParameter("limit", "Maximum jobs to return", "integer"),
                                OpenApiQueryParameter("offset", "Zero-based job offset", "integer")),
                        OpenApiCreatedOperation("post", "Create a job")),
    ["/jobs/{jobId}"] = OpenApiGet("Get job detail", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/jobs/pause-all"] = OpenApiPost("Pause all pending and running jobs"),
    ["/jobs/resume-all"] = OpenApiPost("Resume all paused jobs"),
    ["/jobs/{jobId}/pause"] = OpenApiPatch("Pause a job", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/jobs/{jobId}/resume"] = OpenApiPatch("Resume a job", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/jobs/{jobId}/cancel"] = OpenApiPatch("Cancel a job", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/jobs/{jobId}/rerun"] = OpenApiPostCreated("Create a rerun job", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/jobs/{jobId}/log"] = OpenApiGet("Export job log",
                        OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId"),
                        OpenApiQueryParameter("limit", "Maximum events and warnings to return", "integer"),
                        OpenApiQueryParameter("afterEventId", "Return events after this event id", "integer"),
                        OpenApiQueryParameter("afterWarningId", "Return warnings after this warning id", "integer")),
    ["/jobs/{jobId}/subtasks"] = OpenApiGet("List job subtasks", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/jobs/{jobId}/subtasks/{subtaskId}"] = OpenApiGet("Get subtask detail", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId"), OpenApiPathParameter("subtaskId", "Pipeline subtask identifier", "SubtaskId")),
    ["/jobs/{jobId}/subtasks/{subtaskId}/pause"] = OpenApiPatch("Pause a subtask", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId"), OpenApiPathParameter("subtaskId", "Pipeline subtask identifier", "SubtaskId")),
    ["/jobs/{jobId}/subtasks/{subtaskId}/resume"] = OpenApiPatch("Resume a subtask", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId"), OpenApiPathParameter("subtaskId", "Pipeline subtask identifier", "SubtaskId")),
    ["/jobs/{jobId}/subtasks/{subtaskId}/cancel"] = OpenApiPatch("Cancel a subtask", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId"), OpenApiPathParameter("subtaskId", "Pipeline subtask identifier", "SubtaskId")),
    ["/jobs/{jobId}/subtasks/{subtaskId}/items"] = OpenApiGet("List subtask items",
                        OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId"),
                        OpenApiPathParameter("subtaskId", "Pipeline subtask identifier", "SubtaskId"),
                        OpenApiQueryParameter("state", "Comma-separated item states to include", "string"),
                        OpenApiQueryParameter("blockedReason", "Blocked reason to include", "string"),
                        OpenApiQueryParameter("limit", "Maximum items to return", "integer"),
                        OpenApiQueryParameter("offset", "Zero-based item offset", "integer")),
    ["/jobs/{jobId}/subtasks/{subtaskId}/items/{itemId}"] = OpenApiGet("Get subtask item detail", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId"), OpenApiPathParameter("subtaskId", "Pipeline subtask identifier", "SubtaskId"), OpenApiPathParameter("itemId", "Pipeline item identifier", "ItemId")),
    ["/jobs/{jobId}/source-folders"] = OpenApiGet("List the source folders an import job scanned", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/exports"] = OpenApiGet("List the exports", OpenApiQueryParameter("limit", "Maximum exports to return (1-100)", "integer")),
    ["/exports/targets"] = OpenApiGet("List the export targets"),
    ["/jobs/{jobId}/extraction-summary"] = OpenApiMetadataGet("Get bounded raw metadata extraction summary", "ExtractionSummaryResponse", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/jobs/{jobId}/resolution-summary"] = OpenApiResolutionGet("Get bounded metadata resolution summary", "ResolutionSummaryResponse", OpenApiPathParameter("jobId", "Pipeline job identifier", "JobId")),
    ["/resolution/rulesets"] = OpenApiResolutionGet("List active resolution rulesets", "ResolutionRulesetsResponse"),
    ["/resolution/rulesets/{fieldName}"] = OpenApiResolutionGet("Get an active resolution ruleset", "ResolutionRulesetResponse", OpenApiPathParameter("fieldName", "Normalized lowercase metadata field name", "FieldName")),
    ["/discovery/scan"] = OpenApiPost("Preview a discovery folder scan"),
    ["/discovery/scan/{scanToken}"] = OpenApiDelete("Cancel a discovery folder scan", OpenApiPathParameter("scanToken", "Discovery scan token", "ScanToken")),
    ["/people/review-batch"] = OpenApiJsonPost("Get the next viewport-sized face review batch, optionally scoped to one personId or unknown groupId", "ReviewBatchRequest"),
    ["/config/profiles"] = OpenApiGet("List parallelism profiles"),
    ["/config/profiles/{name}"] = OpenApiGet("Get a parallelism profile", OpenApiPathParameter("name", "Parallelism profile name", "ProfileName")),
    ["/config/hardware"] = OpenApiGet("Get detected hardware facts"),
    ["/openapi.json"] = OpenApiGet("OpenAPI JSON document"),
    ["/openapi.yaml"] = OpenApiGet("OpenAPI YAML document"),
  },
  ["components"] = new
  {
    schemas = new Dictionary<string, object>(StringComparer.Ordinal)
    {
      ["StageId"] = new { type = "string", @enum = stageRegistry.ListStages().Select(stage => stage.StageId.Value) },
      ["JobId"] = new { type = "string" },
      ["MinnexItemId"] = new { type = "string" },
      ["FileCopyId"] = new { type = "string" },
      ["RevisionId"] = new { type = "string" },
      ["SourceFolderId"] = new { type = "string" },
      ["FieldName"] = new { type = "string", pattern = "^[a-z][a-z0-9_]{0,127}$" },
      ["SubtaskId"] = new { type = "string" },
      ["ItemId"] = new { type = "string" },
      ["ScanToken"] = new { type = "string" },
      ["JobState"] = new { type = "string", @enum = new[] { "creating", "pending", "running", "paused", "resuming", "cancelling", "completed", "completed_with_errors", "failed", "cancelled" } },
      ["ItemState"] = new { type = "string", @enum = new[] { "ready", "queued", "active", "completed", "failed", "blocked" } },
      ["ProfileName"] = new { type = "string", @enum = ProfileNames() },
      ["ReviewBatchRequest"] = new
      {
        type = "object",
        properties = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["maxFaces"] = new { type = "integer", minimum = PeopleQueries.MinReviewBatchFaces, maximum = PeopleQueries.MaxReviewBatchFaces },
          ["personId"] = new { type = "string", minLength = 1, description = "Optional person or pet id to scope review to one subject (mutually exclusive with groupId)." },
          ["groupId"] = new { type = "string", minLength = 1, description = "Optional unknown cluster face id to scope review to one unknown group (mutually exclusive with personId)." },
          ["skippedKeys"] = new
          {
            type = "array",
            maxItems = PeopleQueries.MaxSkippedBatchKeys,
            items = new { type = "string" },
          },
        },
      },
      ["ErrorResponse"] = new
      {
        type = "object",
        required = new[] { "error" },
        properties = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["error"] = new
          {
            type = "object",
            required = new[] { "code", "message", "traceId", "spanId" },
            properties = new Dictionary<string, object>(StringComparer.Ordinal)
            {
              ["code"] = new { type = "string" },
              ["message"] = new { type = "string" },
              ["details"] = new { },
              ["traceId"] = new { type = "string" },
              ["spanId"] = new { type = "string" },
            },
          },
        },
      },
      ["RawMetadataRecordResponse"] = OpenApiResponseSchema("metadataRecord", new Dictionary<string, object>(StringComparer.Ordinal)
      {
        ["type"] = "object",
        ["required"] = new[] { "recordId", "jobId", "fileCopyId", "revisionId", "fields", "warnings", "sidecars", "technicalProfileEvidence", "pages" },
        ["properties"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["recordId"] = new { type = "string" },
          ["jobId"] = OpenApiSchemaReference("JobId"),
          ["fileCopyId"] = OpenApiSchemaReference("FileCopyId"),
          ["revisionId"] = OpenApiSchemaReference("RevisionId"),
          ["extractionVersion"] = new { type = "string", description = "The evidence schema version, the mapping version and each metadata tool with its version, for example 'evidence-v2; mapping-v5; exiftool 13.59; ffprobe 8.1.2'." },
          ["fields"] = new { type = "array", items = OpenApiSchemaReference("RawMetadataField") },
          ["warnings"] = new { type = "array", items = OpenApiSchemaReference("RawMetadataWarning") },
          ["sidecars"] = new { type = "array", items = OpenApiSchemaReference("DetectedSidecar") },
          ["technicalProfileEvidence"] = new { type = "array", items = OpenApiSchemaReference("TechnicalProfileEvidence") },
          ["pages"] = new { type = "object" },
        },
      }),
      ["RawMetadataFieldLookupResponse"] = new
      {
        type = "object",
        required = new[] { "fileCopyId", "fieldName", "values", "page", "traceId", "spanId" },
        properties = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["fileCopyId"] = OpenApiSchemaReference("FileCopyId"),
          ["fieldName"] = OpenApiSchemaReference("FieldName"),
          ["values"] = new { type = "array", items = OpenApiSchemaReference("RawMetadataField") },
          ["page"] = OpenApiSchemaReference("RawMetadataPage"),
          ["traceId"] = new { type = "string" },
          ["spanId"] = new { type = "string" },
        },
      },
      ["ExtractionSummaryResponse"] = OpenApiResponseSchema("summary", new Dictionary<string, object>(StringComparer.Ordinal)
      {
        ["type"] = "object",
        ["required"] = new[] { "jobId", "recordCount", "fieldCount", "sourceCategoryCounts", "warningCount", "failedItemCount", "blockedItemCount", "technicalProfile", "sidecars" },
        ["properties"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["jobId"] = OpenApiSchemaReference("JobId"),
          ["recordCount"] = new { type = "integer" },
          ["fieldCount"] = new { type = "integer" },
          ["sourceCategoryCounts"] = new { type = "object", additionalProperties = new { type = "integer" } },
          ["warningCount"] = new { type = "integer" },
          ["failedItemCount"] = new { type = "integer" },
          ["blockedItemCount"] = new { type = "integer" },
          ["technicalProfile"] = new { type = "object" },
          ["sidecars"] = new { type = "object" },
        },
      }),
      ["FileCopyResolutionResponse"] = OpenApiResponseSchema("resolution", new { type = "object", required = new[] { "fileCopy", "values", "displayName", "resolutionVersion", "resolvedAt" }, properties = new { fileCopy = OpenApiSchemaReference("ResolvedFileCopy"), values = OpenApiSchemaReference("ResolvedValues"), displayName = new { type = "string" }, resolutionVersion = new { type = "string" }, resolvedAt = new { type = "string" } } }),
      ["ResolutionProvenanceListResponse"] = new { type = "object", required = new[] { "fileCopyId", "entries", "traceId", "spanId" }, properties = new { minnexItemId = OpenApiSchemaReference("MinnexItemId"), fileCopyId = OpenApiSchemaReference("FileCopyId"), entries = new { type = "array", items = OpenApiSchemaReference("ResolutionProvenance") }, traceId = new { type = "string" }, spanId = new { type = "string" } } },
      ["ResolutionProvenanceResponse"] = new
      {
        type = "object",
        required = new[] { "fileCopyId", "provenance", "traceId", "spanId" },
        properties = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["fileCopyId"] = OpenApiSchemaReference("FileCopyId"),
          ["provenance"] = OpenApiSchemaReference("ResolutionProvenance"),
          ["candidates"] = new { type = "array", items = OpenApiSchemaReference("ResolutionCandidate"), description = "All evaluated candidates for this field when include=candidates is requested." },
          ["traceId"] = new { type = "string" },
          ["spanId"] = new { type = "string" },
        },
      },
      ["ResolutionCandidate"] = new
      {
        type = "object",
        required = new[] { "fieldId", "rawValue", "source", "sourceCategory", "sourceFile", "valid", "selected", "countsAsConflict", "fileCopyId" },
        properties = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["fieldId"] = new { type = "string" },
          ["value"] = new { },
          ["rawValue"] = new { type = "string" },
          ["precision"] = new { type = "string", @enum = new[] { "datetime", "date", "month", "year" } },
          ["source"] = new { type = "string" },
          ["sourceCategory"] = new { type = "string" },
          ["sourceFile"] = new { type = "string", description = "Sanitized source filename; never an original path." },
          ["rulePriority"] = new { type = "integer" },
          ["valid"] = new { type = "boolean" },
          ["selected"] = new { type = "boolean" },
          ["countsAsConflict"] = new { type = "boolean" },
          ["fileCopyId"] = OpenApiSchemaReference("FileCopyId"),
        },
      },
      ["ResolutionProvenance"] = new { type = "object", required = new[] { "fieldName", "selectedBy", "candidateCount", "hadConflicts", "warningSummary", "resolvedAt" }, properties = new { fieldName = OpenApiSchemaReference("FieldName"), selectedValue = new { }, rawFieldId = new { type = "string", description = "Evidence address of the selected value in the evidence version the item was resolved from: {evidenceVersion}/{file}/{source}#{position}. Null for derived and empty decisions." }, source = new { type = "string" }, sourceCategory = new { type = "string" }, sourceFile = new { type = "string", description = "Sanitized source filename; never an original path." }, selectedBy = new { type = "string" }, candidateCount = new { type = "integer" }, hadConflicts = new { type = "boolean" }, warningSummary = new { type = "object" }, resolvedAt = new { type = "string" } } },
      ["ResolutionRulesetsResponse"] = new { type = "object", required = new[] { "rulesets", "traceId", "spanId" }, properties = new { rulesets = new { type = "object", additionalProperties = new { type = "array", items = OpenApiSchemaReference("ResolutionRule") } }, traceId = new { type = "string" }, spanId = new { type = "string" } } },
      ["ResolutionRulesetResponse"] = new { type = "object", required = new[] { "fieldName", "rules", "traceId", "spanId" }, properties = new { fieldName = OpenApiSchemaReference("FieldName"), rules = new { type = "array", items = OpenApiSchemaReference("ResolutionRule") }, traceId = new { type = "string" }, spanId = new { type = "string" } } },
      ["ResolvedFileCopy"] = new { type = "object", required = new[] { "fileCopyId", "revisionId", "minnexItemId", "sourceFolderId", "fileName", "relativePath", "fileSize", "fileModifiedDate", "fileFormat" }, properties = new { fileCopyId = OpenApiSchemaReference("FileCopyId"), revisionId = OpenApiSchemaReference("RevisionId"), minnexItemId = OpenApiSchemaReference("MinnexItemId"), sourceFolderId = OpenApiSchemaReference("SourceFolderId"), fileName = new { type = "string", description = "File name within its folder; never an original path." }, relativePath = new { type = "string", description = "Path within the source folder." }, fileSize = new { type = "integer" }, fileModifiedDate = new { type = "string" }, fileFormat = new { type = "string" } } },
      ["ResolvedValues"] = new { type = "object", required = new[] { "capturedAt", "capturedAtPrecision", "capturedAtTimezone", "latitude", "longitude", "altitude", "cameraMake", "cameraModel", "lensModel", "width", "height", "aspectRatio", "durationSeconds", "orientation", "mimeType", "title", "description", "keywords", "aperture", "exposureTime", "iso", "focalLength", "flashFired" }, properties = new { capturedAt = new { type = "string" }, capturedAtPrecision = new { type = "string" }, capturedAtTimezone = new { type = "string" }, latitude = new { type = "number" }, longitude = new { type = "number" }, altitude = new { type = "number" }, cameraMake = new { type = "string" }, cameraModel = new { type = "string" }, lensModel = new { type = "string" }, width = new { type = "integer" }, height = new { type = "integer" }, aspectRatio = new { type = "number" }, durationSeconds = new { type = "number" }, orientation = new { type = "integer" }, mimeType = new { type = "string" }, title = new { type = "string" }, description = new { type = "string" }, keywords = new { type = "array", items = new { type = "string" } }, aperture = new { type = "number", description = "The f-number; null when unknown." }, exposureTime = new { type = "number", description = "Seconds; null when unknown." }, iso = new { type = "integer", description = "ISO speed; null when unknown." }, focalLength = new { type = "number", description = "Millimetres as recorded, not the 35 mm equivalent; null when unknown." }, flashFired = new { type = "boolean", description = "True when the flash fired; null when unknown." } } },
      ["ResolutionRule"] = new { type = "object", required = new[] { "ruleId", "fieldName", "priority", "sourceCategory", "sourcePattern", "sourcePatternMatch", "isDefault" }, properties = new { ruleId = new { type = "string" }, fieldName = OpenApiSchemaReference("FieldName"), priority = new { type = "integer" }, sourceCategory = new { type = "string" }, sourcePattern = new { type = "string", description = "Source tag matching value." }, sourcePatternMatch = new { type = "string", @enum = new[] { "exact", "wildcard" } }, isDefault = new { type = "boolean" } } },
      ["ResolutionSummaryResponse"] = OpenApiResponseSchema("summary", new { type = "object", required = new[] { "jobId", "resolvedItemCount", "missingRawMetadataCount", "conflictCount", "warningCountsByType", "sourceDistribution", "nullableFieldCounts", "problemItems" }, properties = new { jobId = OpenApiSchemaReference("JobId"), resolvedItemCount = new { type = "integer" }, missingRawMetadataCount = new { type = "integer" }, conflictCount = new { type = "integer" }, warningCountsByType = new { type = "object", additionalProperties = new { type = "integer" } }, sourceDistribution = new { type = "object", additionalProperties = new { type = "integer" } }, nullableFieldCounts = new { type = "object", additionalProperties = new { type = "integer" } }, problemItems = new { type = "array", maxItems = ResolutionQueryService.MaximumProblemItems, items = new { type = "object" } } } }),
      ["RawMetadataPage"] = new { type = "object", required = new[] { "limit", "offset", "total" }, properties = new { limit = new { type = "integer" }, offset = new { type = "integer" }, total = new { type = "integer" } } },
      ["RawMetadataField"] = new { type = "object", required = new[] { "fieldId", "normalizedName", "rawValue", "source", "sourceCategory", "extractedByAdapter", "sourceFile" }, properties = new { fieldId = new { type = "string", description = "Evidence address of this value: {evidenceVersion}/{file}/{source}#{position}. The file part is empty for the media file and the sidecar file name for a sidecar value; the position counts values with the same file and source." }, normalizedName = OpenApiSchemaReference("FieldName"), normalizedValue = new { }, rawValue = new { type = "string" }, source = new { type = "string" }, sourceCategory = new { type = "string" }, extractedByAdapter = new { type = "string" }, sourceFile = new { type = "string", description = "Sanitized source filename; never an original path." } } },
      ["RawMetadataWarning"] = new { type = "object", required = new[] { "warningId", "warningType", "severity", "message", "source", "sourceFile" }, properties = new { warningId = new { type = "string" }, warningType = new { type = "string" }, severity = new { type = "string" }, message = new { type = "string" }, source = new { type = "string" }, sourceFile = new { type = "string", description = "Sanitized source filename; never an original path." } } },
      ["DetectedSidecar"] = new { type = "object", required = new[] { "sidecarId", "sidecarName", "sidecarType", "status" }, properties = new { sidecarId = new { type = "string" }, sidecarName = new { type = "string", description = "Sanitized sidecar filename; never an original path." }, sidecarType = new { type = "string" }, status = new { type = "string" } } },
      ["TechnicalProfileEvidence"] = new { type = "object", required = new[] { "evidenceId", "propertyName", "rawValue", "source", "sourceFile" }, properties = new { evidenceId = new { type = "string" }, propertyName = new { type = "string" }, rawValue = new { type = "string" }, source = new { type = "string" }, sourceFile = new { type = "string", description = "Sanitized source filename; never an original path." } } },
    },
  },
  ["x-traceId"] = ReadTraceId(context),
  ["x-spanId"] = ReadSpanId(context),
};

static Dictionary<string, object> OpenApiGet(string summary, params object[] parameters)
{
  return OpenApiPath(OpenApiOperation("get", summary, parameters));
}

static Dictionary<string, object> OpenApiImageGet(string summary, params object[] parameters)
{
  var binarySchema = new { schema = new { type = "string", format = "binary" } };
  var operation = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    ["summary"] = summary,
    ["parameters"] = parameters,
    ["responses"] = new Dictionary<string, object>(StringComparer.Ordinal)
    {
      ["200"] = new
      {
        description = "Source image bytes",
        content = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["image/jpeg"] = binarySchema,
          ["image/png"] = binarySchema,
          ["image/gif"] = binarySchema,
          ["image/webp"] = binarySchema,
          ["image/bmp"] = binarySchema,
          ["image/avif"] = binarySchema,
        },
      },
      ["400"] = new { description = "Invalid request" },
      ["404"] = new { description = "Not found, or the original is missing or not connected" },
      ["415"] = new { description = "Media format is not supported by the built-in viewer" },
      ["500"] = new { description = "Internal error" },
    },
  };
  return OpenApiPath(new KeyValuePair<string, object>("get", operation));
}

static Dictionary<string, object> OpenApiMetadataGet(string summary, string responseSchema, params object[] parameters)
{
  var operation = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    ["summary"] = summary,
    ["parameters"] = parameters,
    ["responses"] = new Dictionary<string, object>(StringComparer.Ordinal)
    {
      ["200"] = new
      {
        description = "Raw metadata response",
        content = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["application/json"] = new { schema = OpenApiSchemaReference(responseSchema) },
        },
      },
      ["400"] = OpenApiErrorResponse("Malformed request or invalid field name"),
      ["404"] = OpenApiErrorResponse("File, raw metadata record, or job was not found"),
      ["500"] = OpenApiErrorResponse("Internal error"),
    },
  };
  return OpenApiPath(new KeyValuePair<string, object>("get", operation));
}

static Dictionary<string, object> OpenApiResolutionGet(string summary, string responseSchema, params object[] parameters)
{
  var operation = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    ["summary"] = summary,
    ["parameters"] = parameters,
    ["responses"] = new Dictionary<string, object>(StringComparer.Ordinal)
    {
      ["200"] = new
      {
        description = "Metadata resolution response",
        content = new Dictionary<string, object>(StringComparer.Ordinal)
        {
          ["application/json"] = new { schema = OpenApiSchemaReference(responseSchema) },
        },
      },
      ["400"] = OpenApiErrorResponse("Malformed request or invalid field name"),
      ["404"] = OpenApiErrorResponse("Resolved item, provenance, ruleset, or job was not found"),
      ["500"] = OpenApiErrorResponse("Internal error"),
    },
  };
  return OpenApiPath(new KeyValuePair<string, object>("get", operation));
}

static object OpenApiErrorResponse(string description) => new
{
  description,
  content = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    ["application/json"] = new { schema = OpenApiSchemaReference("ErrorResponse") },
  },
};

static object OpenApiResponseSchema(string propertyName, object propertySchema) => new
{
  type = "object",
  required = new[] { propertyName, "traceId", "spanId" },
  properties = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    [propertyName] = propertySchema,
    ["traceId"] = new { type = "string" },
    ["spanId"] = new { type = "string" },
  },
};

static Dictionary<string, object> OpenApiPostCreated(string summary, params object[] parameters)
{
  return OpenApiPath(OpenApiCreatedOperation("post", summary, parameters));
}

static Dictionary<string, object> OpenApiPost(string summary, params object[] parameters)
{
  return OpenApiPath(OpenApiOperation("post", summary, parameters));
}

static Dictionary<string, object> OpenApiJsonPost(string summary, string requestSchemaName, params object[] parameters)
{
  var operation = (Dictionary<string, object>)OpenApiOperation("post", summary, parameters).Value;
  operation["requestBody"] = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    ["required"] = true,
    ["content"] = new Dictionary<string, object>(StringComparer.Ordinal)
    {
      ["application/json"] = new Dictionary<string, object>(StringComparer.Ordinal)
      {
        ["schema"] = OpenApiSchemaReference(requestSchemaName),
      },
    },
  };
  return OpenApiPath(new KeyValuePair<string, object>("post", operation));
}

static Dictionary<string, object> OpenApiPatch(string summary, params object[] parameters)
{
  return OpenApiPath(OpenApiOperation("patch", summary, parameters));
}

static Dictionary<string, object> OpenApiDelete(string summary, params object[] parameters)
{
  return OpenApiPath(OpenApiOperation("delete", summary, parameters));
}

static Dictionary<string, object> OpenApiPath(params KeyValuePair<string, object>[] operations) => operations.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

static KeyValuePair<string, object> OpenApiOperation(string method, string summary, params object[] parameters)
{
  return OpenApiOperationWithResponse(method, summary, "200", "OK", parameters);
}

static KeyValuePair<string, object> OpenApiCreatedOperation(string method, string summary, params object[] parameters)
{
  return OpenApiOperationWithResponse(method, summary, "201", "Created", parameters);
}

static KeyValuePair<string, object> OpenApiOperationWithResponse(string method, string summary, string successStatusCode, string successDescription, params object[] parameters)
{
  var operation = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    ["summary"] = summary,
    ["responses"] = new Dictionary<string, object>(StringComparer.Ordinal)
    {
      [successStatusCode] = new { description = successDescription },
      ["400"] = new { description = "Invalid request" },
      ["404"] = new { description = "Not found" },
      ["500"] = new { description = "Internal error" },
    },
  };

  if (parameters.Length > 0)
  {
    operation["parameters"] = parameters;
  }

  return new KeyValuePair<string, object>(method, operation);
}

static object OpenApiPathParameter(string name, string description, string schemaName) => new Dictionary<string, object>(StringComparer.Ordinal)
{
  ["name"] = name,
  ["in"] = "path",
  ["required"] = true,
  ["description"] = description,
  ["schema"] = OpenApiSchemaReference(schemaName),
};

static object OpenApiQueryParameter(string name, string description, string type) => new Dictionary<string, object>(StringComparer.Ordinal)
{
  ["name"] = name,
  ["in"] = "query",
  ["required"] = false,
  ["description"] = description,
  ["schema"] = new Dictionary<string, object>(StringComparer.Ordinal)
  {
    ["type"] = type,
  },
};

static object OpenApiSchemaReference(string schemaName) => new Dictionary<string, object>(StringComparer.Ordinal)
{
  ["$ref"] = $"#/components/schemas/{schemaName}",
};

static string BuildOpenApiYaml(IStageRegistry stageRegistry, HttpContext context)
{
  var builder = new StringBuilder();
  builder.AppendLine("openapi: 3.1.0");
  builder.AppendLine("info:");
  builder.AppendLine("  title: Minnex.Photos Sidecar API");
  builder.AppendLine("  version: 0.2.20");
  builder.AppendLine("servers:");
  builder.AppendLine("  - url: /api/app");
  builder.AppendLine("paths:");
  var pathOperations = new Dictionary<string, IReadOnlyList<OpenApiYamlOperation>>(StringComparer.Ordinal)
  {
    ["/health"] = new[] { new OpenApiYamlOperation("get", "Health check") },
    ["/ready"] = new[] { new OpenApiYamlOperation("get", "Readiness check") },
    ["/minnex-items"] = new[] { new OpenApiYamlOperation("get", "Browse the minnex items of the library") },
    ["/minnex-items/{minnexItemId}"] = new[] { new OpenApiYamlOperation("get", "Get a minnex item") },
    ["/minnex-items/{minnexItemId}/content"] = new[] { new OpenApiYamlOperation("get", "Read the original a minnex item shows", "200", "Source image bytes") },
    ["/minnex-items/{minnexItemId}/thumbnail"] = new[] { new OpenApiYamlOperation("get", "Read a minnex item thumbnail", "200", "Thumbnail image bytes") },
    ["/minnex-items/{minnexItemId}/display"] = new[] { new OpenApiYamlOperation("get", "Read the minnex item display image", "200", "Display image bytes") },
    ["/minnex-items/{minnexItemId}/file-copies"] = new[] { new OpenApiYamlOperation("get", "List the file copies of a minnex item") },
    ["/minnex-items/{minnexItemId}/history"] = new[] { new OpenApiYamlOperation("get", "List the history of a minnex item: its identity events and user intent changes, newest first") },
    ["/minnex-items/{minnexItemId}/provenance"] = new[] { new OpenApiYamlOperation("get", "Get the provenance of the resolved values of a minnex item", "200", "Metadata resolution response") },
    ["/file-copies/{fileCopyId}"] = new[] { new OpenApiYamlOperation("get", "Get a file copy with its path history and revisions") },
    ["/file-copies/{fileCopyId}/content"] = new[] { new OpenApiYamlOperation("get", "Read the original of a file copy", "200", "Source image bytes") },
    ["/file-copies/{fileCopyId}/metadata-record"] = new[] { new OpenApiYamlOperation("get", "Get raw metadata record with bounded nested collections", "200", "Raw metadata record") },
    ["/file-copies/{fileCopyId}/metadata-record/fields/{fieldName}"] = new[] { new OpenApiYamlOperation("get", "Get all raw provenance values for one metadata field", "200", "Raw metadata field values") },
    ["/file-copies/{fileCopyId}/resolution"] = new[] { new OpenApiYamlOperation("get", "Get the resolved values of a file copy", "200", "Metadata resolution response") },
    ["/file-copies/{fileCopyId}/resolution/provenance"] = new[] { new OpenApiYamlOperation("get", "Get field resolution provenance", "200", "Metadata resolution response") },
    ["/file-copies/{fileCopyId}/resolution/provenance/{fieldName}"] = new[] { new OpenApiYamlOperation("get", "Get field resolution provenance", "200", "Metadata resolution response") },
    ["/source-folders"] = new[] { new OpenApiYamlOperation("get", "List source folders") },
    ["/source-folders/{sourceFolderId}"] = new[] { new OpenApiYamlOperation("get", "Get a source folder") },
    ["/stages"] = new[] { new OpenApiYamlOperation("get", "List registered stage contracts") },
    ["/stages/{stageId}"] = new[] { new OpenApiYamlOperation("get", "Get a registered stage contract") },
    ["/stages/dag"] = new[] { new OpenApiYamlOperation("get", "Resolve the DAG of the default import, or of the enabled stages and optional gates, with the library step order") },
    ["/jobs"] = new[] { new OpenApiYamlOperation("get", "List jobs"), new OpenApiYamlOperation("post", "Create a job", "201", "Created") },
    ["/jobs/{jobId}"] = new[] { new OpenApiYamlOperation("get", "Get job detail") },
    ["/jobs/pause-all"] = new[] { new OpenApiYamlOperation("post", "Pause all pending and running jobs") },
    ["/jobs/resume-all"] = new[] { new OpenApiYamlOperation("post", "Resume all paused jobs") },
    ["/jobs/{jobId}/pause"] = new[] { new OpenApiYamlOperation("patch", "Pause a job") },
    ["/jobs/{jobId}/resume"] = new[] { new OpenApiYamlOperation("patch", "Resume a job") },
    ["/jobs/{jobId}/cancel"] = new[] { new OpenApiYamlOperation("patch", "Cancel a job") },
    ["/jobs/{jobId}/rerun"] = new[] { new OpenApiYamlOperation("post", "Create a rerun job", "201", "Created") },
    ["/jobs/{jobId}/log"] = new[] { new OpenApiYamlOperation("get", "Export job log") },
    ["/jobs/{jobId}/subtasks"] = new[] { new OpenApiYamlOperation("get", "List job subtasks") },
    ["/jobs/{jobId}/subtasks/{subtaskId}"] = new[] { new OpenApiYamlOperation("get", "Get subtask detail") },
    ["/jobs/{jobId}/subtasks/{subtaskId}/pause"] = new[] { new OpenApiYamlOperation("patch", "Pause a subtask") },
    ["/jobs/{jobId}/subtasks/{subtaskId}/resume"] = new[] { new OpenApiYamlOperation("patch", "Resume a subtask") },
    ["/jobs/{jobId}/subtasks/{subtaskId}/cancel"] = new[] { new OpenApiYamlOperation("patch", "Cancel a subtask") },
    ["/jobs/{jobId}/subtasks/{subtaskId}/items"] = new[] { new OpenApiYamlOperation("get", "List subtask items") },
    ["/jobs/{jobId}/subtasks/{subtaskId}/items/{itemId}"] = new[] { new OpenApiYamlOperation("get", "Get subtask item detail") },
    ["/jobs/{jobId}/source-folders"] = new[] { new OpenApiYamlOperation("get", "List the source folders an import job scanned") },
    ["/jobs/{jobId}/extraction-summary"] = new[] { new OpenApiYamlOperation("get", "Get bounded raw metadata extraction summary", "200", "Raw metadata extraction summary") },
    ["/exports"] = new[] { new OpenApiYamlOperation("get", "List the exports") },
    ["/exports/targets"] = new[] { new OpenApiYamlOperation("get", "List the export targets") },
    ["/jobs/{jobId}/resolution-summary"] = new[] { new OpenApiYamlOperation("get", "Get bounded metadata resolution summary", "200", "Metadata resolution summary") },
    ["/resolution/rulesets"] = new[] { new OpenApiYamlOperation("get", "List active resolution rulesets", "200", "Metadata resolution response") },
    ["/resolution/rulesets/{fieldName}"] = new[] { new OpenApiYamlOperation("get", "Get an active resolution ruleset", "200", "Metadata resolution response") },
    ["/discovery/scan"] = new[] { new OpenApiYamlOperation("post", "Preview a discovery folder scan") },
    ["/discovery/scan/{scanToken}"] = new[] { new OpenApiYamlOperation("delete", "Cancel a discovery folder scan") },
    ["/people/review-batch"] = new[] { new OpenApiYamlOperation("post", "Get the next viewport-sized face review batch, optionally scoped to one personId or unknown groupId") },
    ["/config/profiles"] = new[] { new OpenApiYamlOperation("get", "List parallelism profiles") },
    ["/config/profiles/{name}"] = new[] { new OpenApiYamlOperation("get", "Get a parallelism profile") },
    ["/config/hardware"] = new[] { new OpenApiYamlOperation("get", "Get detected hardware facts") },
    ["/openapi.json"] = new[] { new OpenApiYamlOperation("get", "OpenAPI JSON document") },
    ["/openapi.yaml"] = new[] { new OpenApiYamlOperation("get", "OpenAPI YAML document") },
  };
  foreach (var (path, operations) in pathOperations)
  {
    builder.AppendLine($"  {path}:");
    foreach (var operation in operations)
    {
      builder.AppendLine($"    {operation.Method}:");
      builder.AppendLine($"      summary: {YamlDoubleQuotedScalar(operation.Summary)}");
      AppendOpenApiYamlParameters(builder, path, operation.Method);
      if (string.Equals(path, "/people/review-batch", StringComparison.Ordinal) && string.Equals(operation.Method, "post", StringComparison.Ordinal))
      {
        builder.AppendLine("      requestBody:");
        builder.AppendLine("        required: true");
        builder.AppendLine("        content:");
        builder.AppendLine("          application/json:");
        builder.AppendLine("            schema:");
        builder.AppendLine("              $ref: '#/components/schemas/ReviewBatchRequest'");
      }
      builder.AppendLine("      responses:");
      builder.AppendLine($"        '{operation.SuccessStatusCode}':");
      builder.AppendLine($"          description: {operation.SuccessDescription}");
      if (path.EndsWith("/content", StringComparison.Ordinal))
      {
        builder.AppendLine("          content:");
        foreach (var contentType in ViewerNativeFormats.DistinctContentTypes)
        {
          builder.AppendLine($"            {contentType}:");
          builder.AppendLine("              schema:");
          builder.AppendLine("                type: string");
          builder.AppendLine("                format: binary");
        }
      }
      else if (path.Contains("metadata-record", StringComparison.Ordinal)
              || path.Contains("/resolution", StringComparison.Ordinal)
              || path.EndsWith("/provenance", StringComparison.Ordinal)
              || path.Contains("resolution/rulesets", StringComparison.Ordinal)
              || path.Contains("resolution-summary", StringComparison.Ordinal)
              || string.Equals(path, "/jobs/{jobId}/extraction-summary", StringComparison.Ordinal))
      {
        builder.AppendLine("          content:");
        builder.AppendLine("            application/json:");
        builder.AppendLine("              schema:");
        builder.AppendLine("                type: object");
      }
      builder.AppendLine("        '400':");
      builder.AppendLine("          description: Invalid request");
      builder.AppendLine("        '404':");
      builder.AppendLine("          description: Not found");
      if (path.EndsWith("/content", StringComparison.Ordinal))
      {
        builder.AppendLine("        '415':");
        builder.AppendLine("          description: Media format is not supported by the built-in viewer");
      }
      builder.AppendLine("        '500':");
      builder.AppendLine("          description: Internal error");
    }
  }

  builder.AppendLine("components:");
  builder.AppendLine("  schemas:");
  builder.AppendLine("    StageId:");
  builder.AppendLine("      type: string");
  builder.AppendLine("      enum:");
  foreach (var stage in stageRegistry.ListStages())
  {
    builder.AppendLine($"        - {stage.StageId.Value}");
  }

  builder.AppendLine("    JobId:");
  builder.AppendLine("      type: string");
  builder.AppendLine("    MinnexItemId:");
  builder.AppendLine("      type: string");
  builder.AppendLine("    FileCopyId:");
  builder.AppendLine("      type: string");
  builder.AppendLine("    RevisionId:");
  builder.AppendLine("      type: string");
  builder.AppendLine("    SourceFolderId:");
  builder.AppendLine("      type: string");
  builder.AppendLine("    FieldName:");
  builder.AppendLine("      type: string");
  builder.AppendLine("      pattern: '^[a-z][a-z0-9_]{0,127}$'");
  builder.AppendLine("    SubtaskId:");
  builder.AppendLine("      type: string");
  builder.AppendLine("    ItemId:");
  builder.AppendLine("      type: string");
  builder.AppendLine("    ScanToken:");
  builder.AppendLine("      type: string");
  builder.AppendLine("    JobState:");
  builder.AppendLine("      type: string");
  builder.AppendLine("      enum:");
  foreach (var state in new[] { "creating", "pending", "running", "paused", "resuming", "cancelling", "completed", "completed_with_errors", "failed", "cancelled" })
  {
    builder.AppendLine($"        - {state}");
  }

  builder.AppendLine("    ItemState:");
  builder.AppendLine("      type: string");
  builder.AppendLine("      enum:");
  foreach (var state in new[] { "ready", "queued", "active", "completed", "failed", "blocked" })
  {
    builder.AppendLine($"        - {state}");
  }

  builder.AppendLine("    ProfileName:");
  builder.AppendLine("      type: string");
  builder.AppendLine("      enum:");
  foreach (var profileName in ProfileNames())
  {
    builder.AppendLine($"        - {profileName}");
  }

  builder.AppendLine("    ReviewBatchRequest:");
  builder.AppendLine("      type: object");
  builder.AppendLine("      properties:");
  builder.AppendLine("        maxFaces:");
  builder.AppendLine("          type: integer");
  builder.AppendLine($"          minimum: {PeopleQueries.MinReviewBatchFaces}");
  builder.AppendLine($"          maximum: {PeopleQueries.MaxReviewBatchFaces}");
  builder.AppendLine("        personId:");
  builder.AppendLine("          type: string");
  builder.AppendLine("          minLength: 1");
  builder.AppendLine("        groupId:");
  builder.AppendLine("          type: string");
  builder.AppendLine("          minLength: 1");
  builder.AppendLine("        skippedKeys:");
  builder.AppendLine("          type: array");
  builder.AppendLine($"          maxItems: {PeopleQueries.MaxSkippedBatchKeys}");
  builder.AppendLine("          items:");
  builder.AppendLine("            type: string");

  builder.AppendLine("    ErrorResponse:");
  builder.AppendLine("      type: object");
  builder.AppendLine("      required:");
  builder.AppendLine("        - error");
  builder.AppendLine("      properties:");
  builder.AppendLine("        error:");
  builder.AppendLine("          type: object");
  builder.AppendLine("          required:");
  builder.AppendLine("            - code");
  builder.AppendLine("            - message");
  builder.AppendLine("            - traceId");
  builder.AppendLine("            - spanId");
  builder.AppendLine("          properties:");
  builder.AppendLine("            code:");
  builder.AppendLine("              type: string");
  builder.AppendLine("            message:");
  builder.AppendLine("              type: string");
  builder.AppendLine("            details: {}");
  builder.AppendLine("            traceId:");
  builder.AppendLine("              type: string");
  builder.AppendLine("            spanId:");
  builder.AppendLine("              type: string");
  builder.AppendLine($"x-traceId: {YamlDoubleQuotedScalar(ReadTraceId(context))}");
  builder.AppendLine($"x-spanId: {YamlDoubleQuotedScalar(ReadSpanId(context))}");
  return builder.ToString();
}

static string YamlDoubleQuotedScalar(string value) => $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

static void AppendOpenApiYamlParameters(StringBuilder builder, string path, string method)
{
  var parameters = new List<OpenApiYamlParameter>();
  if (string.Equals(path, "/stages/{stageId}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("stageId", "Registered stage identifier", "StageId"));
  }

  if (path.Contains("{jobId}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("jobId", "Pipeline job identifier", "JobId"));
  }

  if (path.Contains("{subtaskId}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("subtaskId", "Pipeline subtask identifier", "SubtaskId"));
  }

  if (path.Contains("{itemId}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("itemId", "Pipeline item identifier", "ItemId"));
  }

  if (path.Contains("{minnexItemId}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("minnexItemId", "Minnex item identifier or alias", "MinnexItemId"));
  }

  if (path.Contains("{fileCopyId}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("fileCopyId", "File copy identifier", "FileCopyId"));
  }

  if (path.Contains("{sourceFolderId}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("sourceFolderId", "Source folder identifier", "SourceFolderId"));
  }

  if (path.Contains("{fieldName}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("fieldName", "Normalized lowercase metadata field name", "FieldName"));
  }

  if (path.Contains("{scanToken}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("scanToken", "Discovery scan token", "ScanToken"));
  }

  if (string.Equals(path, "/config/profiles/{name}", StringComparison.Ordinal))
  {
    parameters.Add(OpenApiYamlParameter.Path("name", "Parallelism profile name", "ProfileName"));
  }

  if (string.Equals(method, "get", StringComparison.Ordinal))
  {
    if (string.Equals(path, "/minnex-items", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("limit", "Maximum minnex items to return (1-500)", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("offset", "Zero-based minnex item offset", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("includeMissing", "true to add minnex items without a present file copy", "boolean"));
    }
    else if (string.Equals(path, "/minnex-items/{minnexItemId}", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("include", "Comma-separated extras: fileCopies, provenance, history", "string"));
    }
    else if (string.Equals(path, "/minnex-items/{minnexItemId}/history", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("limit", "Maximum entries to return (1-500)", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("offset", "Zero-based entry offset", "integer"));
    }
    else if (string.Equals(path, "/minnex-items/{minnexItemId}/thumbnail", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("size", "Thumbnail tier: small, medium or large", "string"));
      parameters.Add(OpenApiYamlParameter.Query("v", "Cache version from the library listing", "string"));
    }
    else if (string.Equals(path, "/minnex-items/{minnexItemId}/display", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("prefetch", "1 when the viewer loads the image ahead of showing it", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("rendition", "1 for the keyframe of a video the viewer otherwise plays from its original", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("v", "Cache version from the library listing", "string"));
    }
    else if (string.Equals(path, "/jobs", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("state", "Comma-separated job states to include", "string"));
      parameters.Add(OpenApiYamlParameter.Query("type", "Job type to include", "string"));
      parameters.Add(OpenApiYamlParameter.Query("search", "Case-sensitive job name search text", "string"));
      parameters.Add(OpenApiYamlParameter.Query("limit", "Maximum jobs to return", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("offset", "Zero-based job offset", "integer"));
    }
    else if (string.Equals(path, "/jobs/{jobId}/log", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("limit", "Maximum events and warnings to return", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("afterEventId", "Return events after this event id", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("afterWarningId", "Return warnings after this warning id", "integer"));
    }
    else if (string.Equals(path, "/jobs/{jobId}/subtasks/{subtaskId}/items", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("state", "Comma-separated item states to include", "string"));
      parameters.Add(OpenApiYamlParameter.Query("blockedReason", "Blocked reason to include", "string"));
      parameters.Add(OpenApiYamlParameter.Query("limit", "Maximum items to return", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("offset", "Zero-based item offset", "integer"));
    }
    else if (path.Contains("metadata-record", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("revision", "Revision identifier; the active revision when absent", "string"));
      parameters.Add(OpenApiYamlParameter.Query("limit", "Maximum values to return (1-500)", "integer"));
      parameters.Add(OpenApiYamlParameter.Query("offset", "Zero-based offset", "integer"));
    }
    else if (string.Equals(path, "/file-copies/{fileCopyId}/resolution/provenance/{fieldName}", StringComparison.Ordinal))
    {
      parameters.Add(OpenApiYamlParameter.Query("include", "Optional comma-separated extras: candidates", "string"));
      parameters.Add(OpenApiYamlParameter.Query("minnexItemId", "Optional minnex item id (with include=candidates) to include candidates across active copies of the item", "string"));
    }
  }

  if (parameters.Count == 0)
  {
    return;
  }

  builder.AppendLine("      parameters:");
  foreach (var parameter in parameters)
  {
    builder.AppendLine($"        - name: {parameter.Name}");
    builder.AppendLine($"          in: {parameter.Location}");
    builder.AppendLine($"          required: {parameter.Required.ToString().ToLowerInvariant()}");
    builder.AppendLine($"          description: {parameter.Description}");
    builder.AppendLine("          schema:");
    if (parameter.SchemaName is null)
    {
      builder.AppendLine($"            type: {parameter.Type}");
    }
    else
    {
      builder.AppendLine($"            $ref: '#/components/schemas/{parameter.SchemaName}'");
    }
  }
}

static string ExecutionClassWire(PipelineExecutionClass executionClass) => executionClass switch
{
  PipelineExecutionClass.StreamingItemWorker => "streaming-item-worker",
  PipelineExecutionClass.ConvergenceSweep => "convergence-sweep",
  PipelineExecutionClass.ProviderBound => "provider-bound",
  PipelineExecutionClass.ModelBoundBatch => "model-bound-batch",
  _ => executionClass.ToString(),
};

static string CategoryWire(StageCategory category) => category switch
{
  StageCategory.Core => "core",
  StageCategory.LocalEnrichment => "local-enrichment",
  StageCategory.ExternalEnrichment => "external-enrichment",
  StageCategory.Ai => "ai",
  _ => category.ToString(),
};

static string ScopePolicyWire(ScopePolicy scopePolicy) => scopePolicy switch
{
  ScopePolicy.ImportScope => "import-scope",
  ScopePolicy.LibraryWide => "library-wide",
  ScopePolicy.SelectedPlusNeighbors => "selected-plus-neighbors",
  _ => scopePolicy.ToString(),
};

static string DependencyTypeWire(PipelineDagDependencyType dependencyType) => dependencyType switch
{
  PipelineDagDependencyType.Required => "required",
  PipelineDagDependencyType.OptionalGate => "optional-gate",
  _ => dependencyType.ToString(),
};

static string DiskKindWire(PipelineDiskKind diskKind) => diskKind switch
{
  PipelineDiskKind.Hdd => "hdd",
  PipelineDiskKind.Ssd => "ssd",
  _ => "unknown",
};

sealed record DatabaseBootstrapResult(
        string DatabasePath,
        bool Ready,
        string? JournalMode,
        string MigrationId,
        int MigrationRows,
        string? ErrorMessage,
        MigrationRecoverySummary? MigrationRecovery = null);

sealed record OpenApiYamlOperation(
        string Method,
        string Summary,
        string SuccessStatusCode = "200",
        string SuccessDescription = "OK");

sealed record OpenApiYamlParameter(
        string Name,
        string Location,
        bool Required,
        string Description,
        string? Type,
        string? SchemaName)
{
  public static OpenApiYamlParameter Path(string name, string description, string schemaName) => new(name, "path", true, description, null, schemaName);

  public static OpenApiYamlParameter Query(string name, string description, string type) => new(name, "query", false, description, type, null);
};

sealed record PipelineJobApiCreateRequest(
        string? Type = null,
        string? Name = null,
        IReadOnlyList<string>? Stages = null,
        IReadOnlyList<string>? Gates = null,
        string Profile = "standard",
        PipelineParallelismApiConfig? Overrides = null,
        JsonElement? JobParams = null,
        [property: JsonPropertyName("job_params")] JsonElement? JobParamsSnake = null,
        IReadOnlyList<PipelineSeedItem>? SeedItems = null,
        string? SourceJobId = null,
        string? Scope = null,
        IReadOnlyDictionary<string, int>? PeerPriorityOverrides = null,
        string? Stage = null);

sealed record PipelineParallelismApiConfig(
        int? SubtaskSlots = null,
        IReadOnlyDictionary<string, PipelineStageParallelismApiOverride>? StageOverrides = null,
        int? ConvergenceBudget = null);

sealed record PipelineStageParallelismApiOverride(int? ItemWorkers = null);

sealed record PipelineRerunApiRequest(string? Scope = null, string? Name = null, string? Stage = null);

sealed record DiscoveryScanApiRequest(
        IReadOnlyList<string>? SourceFolders = null,
        string? ScanToken = null,
        DiscoveryScanOptionsApiRequest? ScanOptions = null);

sealed record DiscoveryScanOptionsApiRequest(
        bool? FollowSymlinks = null,
        bool? IncludeHidden = null);
