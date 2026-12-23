using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Generator stage of an import job: the scan. It resolves each selected folder to a
/// source folder, lists every folder of it once, matches what it finds against the stored file
/// copies, and emits one work item per new, changed or moved file. Unchanged files create no work
/// and no rows, unless their last import left a step blocked or failed; the job counts them.
/// </summary>
public sealed class DiscoveryStageExecutor : IItemSourceExecutor
{
  private const int FirstEmitSize = 32;
  // One emit holds the pipeline write turn while it commits, so it stays small enough not to
  // delay the stage lanes' commits. The buffer lets the scan run further ahead than one emit.
  private const int MaxEmitSize = 1_000;
  private const int ScanBufferSize = 5_000;
  private static readonly TimeSpan FirstEmitWait = TimeSpan.FromMilliseconds(250);
  private static readonly StageExecutionWarning ZeroByteFileWarning = new("zero_byte_file", "Discovered a zero-byte media file.");

  // One scan of a source folder at a time in this process; a second one waits and then finds the files unchanged.
  private static readonly ConcurrentDictionary<string, SemaphoreSlim> ScanLocks = new(StringComparer.Ordinal);
  private static readonly SemaphoreSlim SourceFolderResolution = new(1, 1);

  private readonly string databasePath;
  private readonly MediaFormatCatalog catalog;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly EngineDerivationRequests? derivations;
  private readonly IMediaContentCheck contentCheck;

  /// <param name="derivations">
  /// Where the scan asks for the photos whose files changed their path to be merged again, so their file name and folder
  /// follow the path (<see cref="EngineDerivationRequests.ItemFolders"/>); without it no path is compared.
  /// </param>
  /// <param name="contentCheck">
  /// How the scan reads the type of a new or changed file from its first bytes; by default with the signatures of the
  /// catalog.
  /// </param>
  internal DiscoveryStageExecutor(
      string databasePath,
      MediaFormatCatalog? catalog = null,
      Func<DateTimeOffset>? utcNow = null,
      EngineDerivationRequests? derivations = null,
      IMediaContentCheck? contentCheck = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    this.catalog = catalog ?? MediaFormatCatalog.CreateDefault();
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.derivations = derivations;
    this.contentCheck = contentCheck ?? MediaContentCheck.Of(this.catalog);
  }

  public StageId StageId => PipelineReferenceStages.DiscoveryStageId;

  /// <summary>Receives the minnex items each scan batch created or changed, once the batch committed.</summary>
  internal ILibraryChangeSink? LibraryChanges { get; init; }

  /// <summary>
  /// Resolves the job's source folders, then scans each scope on a scan thread that fills a
  /// bounded buffer while this thread emits: at most one emit is in flight, and each takes what the
  /// scan buffered meanwhile, up to <see cref="MaxEmitSize"/> decisions. The first takes at most
  /// <see cref="FirstEmitSize"/>, so downstream stages start early. Only this thread calls the sink.
  /// </summary>
  public void Generate(ItemSourceContext context, IItemSink sink, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(context);
    ArgumentNullException.ThrowIfNull(sink);
    var request = DiscoveryJobParams.Parse(context.JobParams);
    var scopes = ResolveScopes(context, request, sink, cancellationToken);
    var processedWarningCatalogues = new HashSet<string>(StringComparer.Ordinal);
    foreach (var scope in scopes)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var scanLock = ScanLocks.GetOrAdd(scope.Scope.SourceFolder.Id, _ => new SemaphoreSlim(1, 1));
      scanLock.Wait(cancellationToken);
      try
      {
        ScanScope(context, request, scope, sink, processedWarningCatalogues, cancellationToken);
      }
      finally
      {
        scanLock.Release();
      }
    }
  }

  /// <summary>
  /// The scopes to scan: each selected folder resolved to a source folder and recorded as one of
  /// the job's source folders, then one scope per source folder root or subfolder that no other
  /// selected folder of the same source folder contains. A job that resumes reuses its rows.
  /// </summary>
  private List<JobScope> ResolveScopes(ItemSourceContext context, DiscoveryJobParams request, IItemSink sink, CancellationToken cancellationToken)
  {
    var hostId = LibraryHost.Id;
    var selections = new List<(string JobSourceFolderId, SourceFolderSelection Selection)>();
    SourceFolderResolution.Wait(cancellationToken);
    try
    {
      var existing = ReadJobSourceFolders(context.JobId, hostId);
      for (var position = 0; position < request.SourceFolders.Count; position++)
      {
        var selectedPath = request.SourceFolders[position];
        if (existing.TryGetValue(position, out var recorded))
        {
          selections.Add(recorded);
          continue;
        }

        // A selected folder that is gone is an error of the import; the other folders are scanned.
        var fullPath = Path.GetFullPath(selectedPath);
        if (!Directory.Exists(fullPath))
        {
          sink.Warn(new StageExecutionWarning("missing_source_folder", "A source folder was not found.", Priority: EventPriority.High), new { path = fullPath });
          continue;
        }

        SourceFolderSelection selection;
        using (var connection = PipelineSqlite.OpenRead(databasePath))
        {
          selection = SourceFolders.Resolve(connection, position, selectedPath, hostId, () => $"{SourceFolders.IdPrefix}{Guid.NewGuid():N}", utcNow());
        }

        var absorbedLocations = new Dictionary<string, SourceFolderLocationRow>(StringComparer.Ordinal);
        if (selection.AbsorbedSourceFolders.Count > 0)
        {
          using var connection = PipelineSqlite.OpenRead(databasePath);
          foreach (var absorbed in selection.AbsorbedSourceFolders)
          {
            absorbedLocations[absorbed.Id] = SourceFolders.FindLocation(connection, absorbed.Id, hostId)!;
          }
        }

        var jobSourceFolderId = $"job_source_folder_{Guid.NewGuid():N}";
        var now = SourceFolders.FormatTimestamp(utcNow());
        Action asked = () => { };
        sink.Emit(command =>
        {
          // A retried commit asks again.
          asked = () => { };
          if (selection.Created)
          {
            SourceFolders.Insert(command, selection, absorbedLocations);
            if (derivations is not null && selection.AbsorbedSourceFolders.Count > 0)
            {
              asked = AskForFolders(command, derivations, AbsorbedMinnexItems(command, selection.SourceFolder.Id), context.JobId);
            }
          }

          command.Parameters.Clear();
          command.CommandText = """
              INSERT INTO job_source_folders (id, job_id, position, source_folder_id, relative_root, selected_path, created_at)
              VALUES ($id, $jobId, $position, $sourceFolderId, $relativeRoot, $selectedPath, $now);
              """;
          command.Parameters.AddWithValue("$id", jobSourceFolderId);
          command.Parameters.AddWithValue("$jobId", context.JobId);
          command.Parameters.AddWithValue("$position", position);
          command.Parameters.AddWithValue("$sourceFolderId", selection.SourceFolder.Id);
          command.Parameters.AddWithValue("$relativeRoot", selection.RelativeRoot);
          command.Parameters.AddWithValue("$selectedPath", selectedPath);
          command.Parameters.AddWithValue("$now", now);
          command.ExecuteNonQuery();
          command.Parameters.Clear();
          return Array.Empty<EmittedItem>();
        });
        asked();
        selections.Add((jobSourceFolderId, selection));
      }
    }
    finally
    {
      SourceFolderResolution.Release();
    }

    var scopes = new List<JobScope>();
    foreach (var group in selections.GroupBy(entry => entry.Selection.SourceFolder.Id, StringComparer.Ordinal))
    {
      var ordered = group.OrderBy(entry => entry.Selection.RelativeRoot.Length).ThenBy(entry => entry.Selection.Position).ToList();
      var kept = new List<(string JobSourceFolderId, SourceFolderSelection Selection, List<string> Covered)>();
      foreach (var entry in ordered)
      {
        var folder = entry.Selection.SourceFolder;
        var rootKey = PathKeys.Key(entry.Selection.RelativeRoot, folder.IgnoresCase);
        var covering = kept.FirstOrDefault(other => PathKeys.IsAtOrBelow(rootKey, PathKeys.Key(other.Selection.RelativeRoot, folder.IgnoresCase)));
        if (covering.Covered is not null)
        {
          // The scope that covers this selection scans it and records its outcome.
          covering.Covered.Add(entry.JobSourceFolderId);
        }
        else
        {
          kept.Add((entry.JobSourceFolderId, entry.Selection, new List<string>()));
        }
      }

      scopes.AddRange(kept
          .OrderBy(entry => entry.Selection.Position)
          .Select(entry => new JobScope(entry.JobSourceFolderId, new ScanScope(entry.Selection.SourceFolder, entry.Selection.Location, entry.Selection.RelativeRoot), entry.Covered)));
    }

    return scopes.OrderBy(scope => selections.FindIndex(entry => entry.JobSourceFolderId == scope.JobSourceFolderId)).ToList();
  }

  /// <summary>The job's source folder rows of an earlier run of this generator, keyed by position.</summary>
  private Dictionary<int, (string JobSourceFolderId, SourceFolderSelection Selection)> ReadJobSourceFolders(string jobId, string hostId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, position, source_folder_id, relative_root, selected_path FROM job_source_folders WHERE job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var rows = new List<(string Id, int Position, string SourceFolderId, string RelativeRoot, string SelectedPath)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
      }
    }

    var selections = new Dictionary<int, (string, SourceFolderSelection)>();
    foreach (var row in rows)
    {
      // A folder that a later selected folder holds was absorbed into it (an import of a folder and its parent): the
      // selection goes on as that part of the parent, so a resumed scan finds it recorded and does not record it again.
      var folder = SourceFolders.Find(connection, row.SourceFolderId);
      var relativeRoot = row.RelativeRoot;
      for (var hops = 0; folder?.RetiredIntoId is { } into && hops < 16; hops++)
      {
        var prefix = folder.RetiredPrefix ?? string.Empty;
        relativeRoot = prefix.Length == 0 ? relativeRoot : relativeRoot.Length == 0 ? prefix : $"{prefix}/{relativeRoot}";
        folder = SourceFolders.Find(connection, into);
      }

      var location = folder is null ? null : SourceFolders.FindLocation(connection, folder.Id, hostId);
      if (folder is not null && location is not null)
      {
        selections[row.Position] = (row.Id, new SourceFolderSelection(row.Position, row.SelectedPath, folder, location, relativeRoot, false, Array.Empty<SourceFolderRow>()));
      }
    }

    return selections;
  }

  private void ScanScope(
      ItemSourceContext context,
      DiscoveryJobParams request,
      JobScope jobScope,
      IItemSink sink,
      HashSet<string> processedWarningCatalogues,
      CancellationToken cancellationToken)
  {
    var scope = jobScope.Scope;
    var writeContext = new ScanWriteContext(context.JobId, jobScope.JobSourceFolderId, context.SubtaskId, scope.Location.RootPath, SourceFolders.FormatTimestamp(utcNow()));
    var connection = SourceFolders.ConnectionOf(scope.Location);
    if (connection != SourceFolderConnection.Connected)
    {
      // Nothing inside a source folder that is not connected is checked or marked missing.
      var empty = connection == SourceFolderConnection.RootEmpty;
      sink.Warn(
          empty
              ? new StageExecutionWarning("source_folder_empty", "A source folder's root is empty; it is treated as not connected.")
              : new StageExecutionWarning("source_folder_not_connected", "A source folder is not connected on this computer.", Priority: EventPriority.High),
          new { path = scope.Location.RootPath, sourceFolderId = scope.SourceFolder.Id });
      var notConnected = new ScanTally { NotConnectedFolders = 1 };
      sink.Emit(command =>
      {
        LibraryScanWriter.AddCounts(command, writeContext, notConnected);
        SetScanState(command, jobScope, "not_connected");
        return Array.Empty<EmittedItem>();
      });
      return;
    }

    using var scanStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    using var buffer = new BlockingCollection<ScanOutput>(ScanBufferSize);
    LibraryScan? scan = null;
    var scanThread = Task.Factory.StartNew(
        () =>
        {
          using var _ = PipelineSqlite.BeginBackgroundScope();
          try
          {
            Dictionary<string, SourceFolderRow> folders;
            IReadOnlyDictionary<string, SourceFolderLocationRow> locations;
            using (var readConnection = PipelineSqlite.OpenRead(databasePath))
            {
              folders = SourceFolders.ListActive(readConnection).ToDictionary(folder => folder.Id, StringComparer.Ordinal);
              locations = SourceFolders.ListLocations(readConnection, LibraryHost.Id);
            }

            var reported = new ScanTally();
            scan = new LibraryScan(
                () => PipelineSqlite.OpenRead(databasePath),
                scope,
                catalog,
                request.ScanOptions,
                folders,
                locations,
                decision => buffer.Add(new ScanOutput(Decision: decision, Counts: scan!.Tally.TakeDelta(reported)), scanStop.Token),
                (warning, details) => buffer.Add(new ScanOutput(Warning: warning, WarningDetails: details), scanStop.Token),
                HashFile,
                contentCheck,
                () => scanStop.Token.IsCancellationRequested);
            scan.Run();
            buffer.Add(new ScanOutput(Counts: scan.Tally.TakeDelta(reported)), scanStop.Token);
          }
          finally
          {
            buffer.CompleteAdding();
          }
        },
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default);
    try
    {
      var decisions = new List<ScanDecision>(FirstEmitSize);
      var counts = new ScanTally();
      var mixing = new Random(DecisionsSeed(scope.Location.RootPath));
      for (var first = true; TakeBatch(buffer, decisions, counts, sink, first, cancellationToken); first = false)
      {
        Emit(writeContext, decisions.ToArray(), counts, sink, LibraryChanges, derivations, mixing);
        counts = new ScanTally();
      }

      if (counts.HasCounts)
      {
        Emit(writeContext, Array.Empty<ScanDecision>(), counts, sink, LibraryChanges, derivations);
      }
    }
    catch
    {
      scanStop.Cancel();
      scanThread.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
      throw;
    }

    // The buffer is complete once the scan ended; a scan that failed or was cancelled throws here.
    scanThread.GetAwaiter().GetResult();
    var finished = scan!;
    var outsideTargets = CollectCatalogueOutsideTargets(scope, finished.ListedCatalogues, processedWarningCatalogues, cancellationToken);
    sink.Emit(command =>
    {
      LibraryScanWriter.RecordRenameCandidates(command, context.JobId, finished.RenameCandidates);
      var catchUp = LibraryScanWriter.EmitCatalogueCatchUp(command, writeContext, outsideTargets);
      foreach (var (relativePath, _, stamp, previousStamp) in finished.ListedCatalogues)
      {
        if (!string.Equals(previousStamp, stamp, StringComparison.Ordinal))
        {
          Catalogues.SetStamp(command, scope.SourceFolder.Id, relativePath, stamp);
        }
      }

      if (finished.Complete)
      {
        SourceFolders.RecordCompleteScan(command, scope.SourceFolder.Id, scope.Location.HostId, SourceFolders.FormatTimestamp(utcNow()));
      }

      SetScanState(command, jobScope, finished.Complete ? "scanned" : "failed");
      return catchUp;
    });
  }

  private IReadOnlyList<LibraryScanWriter.CatalogueOutsideTarget> CollectCatalogueOutsideTargets(
      ScanScope scope,
      IReadOnlyList<(string RelativePath, string Kind, string Stamp, string? PreviousStamp)> listedCatalogues,
      HashSet<string> processedWarningCatalogues,
      CancellationToken cancellationToken)
  {
    HashSet<(string Kind, string FolderName)> warningCatalogues;
    IReadOnlyList<CatalogueLocation> connectedCatalogues;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      warningCatalogues = LoadWarningCatalogues(connection);
      connectedCatalogues = warningCatalogues.Count > 0
          ? Catalogues.ListConnected(connection, LibraryHost.Id)
          : Array.Empty<CatalogueLocation>();
    }

    if (listedCatalogues.Count == 0 && warningCatalogues.Count == 0)
    {
      return Array.Empty<LibraryScanWriter.CatalogueOutsideTarget>();
    }

    var targets = new List<LibraryScanWriter.CatalogueOutsideTarget>();
    foreach (var (relativePath, kind, stamp, previousStamp) in listedCatalogues)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var folderName = CatalogueReaders.FolderName(scope.Location.RootPath, relativePath);
      var catalogueSlot = $"{scope.SourceFolder.Id}|{PathKeys.Key(relativePath, scope.SourceFolder.IgnoresCase)}";
      var hasWarnings = warningCatalogues.Contains((kind, folderName));
      var stampUnchanged = string.Equals(previousStamp, stamp, StringComparison.Ordinal);
      if (stampUnchanged && !hasWarnings)
      {
        continue;
      }

      processedWarningCatalogues.Add(catalogueSlot);
      if (CatalogueReaders.ByKind(kind) is not { } reader)
      {
        continue;
      }

      var absolutePath = relativePath.Length == 0
          ? scope.Location.RootPath
          : PathKeys.ToAbsolute(scope.Location.RootPath, relativePath);
      var read = reader.Read(absolutePath, cancellationToken);
      if (stampUnchanged)
      {
        if (read.Problem is not null)
        {
          continue;
        }

        var recoveredOutsidePaths = ExtractOutsidePaths(read);
        targets.Add(new LibraryScanWriter.CatalogueOutsideTarget(
            scope.SourceFolder.Id,
            relativePath,
            folderName,
            kind,
            recoveredOutsidePaths,
            StampChanged: false,
            RecoverWarnings: true));
        continue;
      }

      var stampChanged = previousStamp is not null;
      var recoverWarnings = hasWarnings && read.Problem is null;
      var outsidePaths = read.Problem is null ? ExtractOutsidePaths(read) : Array.Empty<string>();
      if (outsidePaths.Length == 0 && !stampChanged && !recoverWarnings)
      {
        continue;
      }

      targets.Add(new LibraryScanWriter.CatalogueOutsideTarget(
          scope.SourceFolder.Id,
          relativePath,
          folderName,
          kind,
          outsidePaths,
          StampChanged: stampChanged,
          RecoverWarnings: recoverWarnings));
    }

    if (warningCatalogues.Count > 0)
    {
      foreach (var catalogue in connectedCatalogues)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var catalogueSlot = $"{catalogue.SourceFolderId}|{PathKeys.Key(catalogue.RelativePath, catalogue.SourceFolderIgnoresCase)}";
        if (processedWarningCatalogues.Contains(catalogueSlot)
            || !warningCatalogues.Contains((catalogue.Kind, catalogue.FolderName)))
        {
          continue;
        }

        processedWarningCatalogues.Add(catalogueSlot);
        if (CatalogueReaders.ByKind(catalogue.Kind) is not { } reader)
        {
          continue;
        }

        var read = reader.Read(catalogue.AbsolutePath, cancellationToken);
        if (read.Problem is not null)
        {
          continue;
        }

        targets.Add(new LibraryScanWriter.CatalogueOutsideTarget(
            catalogue.SourceFolderId,
            catalogue.RelativePath,
            catalogue.FolderName,
            catalogue.Kind,
            ExtractOutsidePaths(read),
            StampChanged: false,
            RecoverWarnings: true));
      }
    }

    return targets;
  }

  private static string[] ExtractOutsidePaths(CatalogueRead read) =>
      read.Records
          .Where(record => !string.IsNullOrEmpty(record.OutsidePath))
          .Select(record => record.OutsidePath!)
          .Distinct(StringComparer.Ordinal)
          .ToArray();

  private static HashSet<(string Kind, string FolderName)> LoadWarningCatalogues(SqliteConnection connection)
  {
    var warnings = new HashSet<(string Kind, string FolderName)>(WarningCatalogueKeyComparer.Instance);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT DISTINCT
            json_extract(cat.value, '$.kind'),
            json_extract(cat.value, '$.name')
        FROM file_evidence AS e
        CROSS JOIN file_copies AS c ON c.active_revision_id = e.revision_id
        JOIN json_each(e.doc, '$.catalogues') AS cat
        WHERE json_array_length(e.doc, '$.catalogues') > 0
          AND c.state = 'present'
          AND c.active_revision_id IS NOT NULL
          AND json_extract(cat.value, '$.status') = 'warning';
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
      {
        warnings.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    return warnings;
  }

  private sealed class WarningCatalogueKeyComparer : IEqualityComparer<(string Kind, string FolderName)>
  {
    public static WarningCatalogueKeyComparer Instance { get; } = new();

    public bool Equals((string Kind, string FolderName) x, (string Kind, string FolderName) y) =>
        string.Equals(x.Kind, y.Kind, StringComparison.Ordinal)
        && string.Equals(x.FolderName, y.FolderName, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode((string Kind, string FolderName) obj) =>
        HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(obj.Kind),
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FolderName));
  }

  /// <summary>How many folders a batch hands out its files from at once.</summary>
  public const int OpenFolders = 8;

  /// <summary>
  /// The items of one emit in a mixed order: the next comes from a random one of the first <see cref="OpenFolders"/>
  /// folders that still have some, at a random place in it. Items are numbered in this order and the pipeline takes them
  /// by their number, so photos arrive from all over the years from the start. What the scan writes keeps its own order.
  /// </summary>
  public static IReadOnlyList<EmittedItem> MixFolders(IReadOnlyList<EmittedItem> items, Random mixing)
  {
    var folders = new List<List<EmittedItem>>();
    var byFolder = new Dictionary<string, List<EmittedItem>>(StringComparer.Ordinal);
    foreach (var item in items)
    {
      var key = Path.GetDirectoryName(item.FilePath ?? string.Empty) ?? string.Empty;
      if (!byFolder.TryGetValue(key, out var folder))
      {
        byFolder[key] = folder = new List<EmittedItem>();
        folders.Add(folder);
      }

      folder.Add(item);
    }

    var mixed = new EmittedItem[items.Count];
    for (var index = 0; index < mixed.Length; index++)
    {
      var at = mixing.Next(Math.Min(OpenFolders, folders.Count));
      var folder = folders[at];
      var pick = mixing.Next(folder.Count);
      mixed[index] = folder[pick];
      folder[pick] = folder[^1];
      folder.RemoveAt(folder.Count - 1);
      if (folder.Count == 0)
      {
        folders.RemoveAt(at);
      }
    }

    return mixed;
  }

  private static int DecisionsSeed(string path)
  {
    var hash = 2166136261u;
    foreach (var character in path)
    {
      hash = (hash ^ char.ToUpperInvariant(character)) * 16777619u;
    }

    return (int)(hash & 0x7fffffff);
  }

  /// <summary>
  /// Takes the next decisions to emit, in scan order, passes warnings to the sink on the way and
  /// adds up the counts. It waits for one decision, then takes the ones already buffered, up to
  /// <see cref="MaxEmitSize"/>; for the first emit it takes up to <see cref="FirstEmitSize"/> and
  /// waits at most <see cref="FirstEmitWait"/> for them. Returns false when the scan ended and no
  /// decision is left.
  /// </summary>
  private static bool TakeBatch(BlockingCollection<ScanOutput> buffer, List<ScanDecision> decisions, ScanTally counts, IItemSink sink, bool first, CancellationToken cancellationToken)
  {
    decisions.Clear();
    var limit = first ? FirstEmitSize : MaxEmitSize;
    var firstDecisionAt = 0L;
    while (decisions.Count < limit)
    {
      var timeout = decisions.Count == 0
          ? Timeout.Infinite
          : first ? (int)Math.Max(0, (FirstEmitWait - Stopwatch.GetElapsedTime(firstDecisionAt)).TotalMilliseconds) : 0;
      if (!buffer.TryTake(out var output, timeout, cancellationToken))
      {
        break;
      }

      if (output.Warning is { } warning)
      {
        sink.Warn(warning, output.WarningDetails);
        continue;
      }

      if (output.Counts is { } delta)
      {
        counts.AddCounts(delta);
      }

      if (output.Decision is { } decision)
      {
        if (decisions.Count == 0)
        {
          firstDecisionAt = Stopwatch.GetTimestamp();
        }

        decisions.Add(decision);
      }
    }

    return decisions.Count > 0;
  }

  private static void Emit(ScanWriteContext writeContext, ScanDecision[] decisions, ScanTally counts, IItemSink sink, ILibraryChangeSink? libraryChanges, EngineDerivationRequests? derivations, Random? mixing = null)
  {
    IReadOnlyList<EmittedItem> emitted = Array.Empty<EmittedItem>();
    var changed = new HashSet<string>(StringComparer.Ordinal);
    var moved = new HashSet<string>(StringComparer.Ordinal);
    Action asked = () => { };
    var mixingSeed = mixing?.Next() ?? 0;
    sink.Emit(command =>
    {
      // A retried commit writes the batch again, so the changed sets and the request start over with it.
      changed.Clear();
      moved.Clear();
      emitted = LibraryScanWriter.Apply(command, writeContext with { Now = SourceFolders.FormatTimestamp(DateTimeOffset.UtcNow) }, decisions, counts, changed, derivations is null ? null : moved);
      asked = AskForFolders(command, derivations, moved, writeContext.JobId);

      // A retried commit mixes its items again from the same point of the sequence.
      return mixing is null ? emitted : MixFolders(emitted, new Random(mixingSeed));
    });
    asked();
    if (changed.Count > 0)
    {
      libraryChanges?.Publish(new LibraryChange(changed.ToArray(), LibraryChangeCause.Import));
    }

    // Only new files warn about their size, so a scan after a pause does not repeat warnings.
    foreach (var decision in decisions.Where(decision => decision.Outcome == ScanOutcome.New && decision.Observation!.Size == 0))
    {
      var item = emitted.FirstOrDefault(candidate => candidate.FilePath == decision.Observation!.AbsolutePath);
      if (item is not null)
      {
        sink.Warn(ZeroByteFileWarning, new { path = item.FilePath, discoveredFileId = item.DiscoveredFileId });
      }
    }
  }

  /// <summary>The minnex items of the file copies a new source folder took over from the source folders it absorbed.</summary>
  private static IReadOnlyList<string> AbsorbedMinnexItems(SqliteCommand command, string intoId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT DISTINCT minnex_item_id FROM file_copies WHERE source_folder_id = $intoId;";
    command.Parameters.AddWithValue("$intoId", intoId);
    var ids = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return ids;
  }

  /// <summary>Asks, inside the commit, for the photos whose files changed their path to take their file name and folder again.</summary>
  /// <remarks>The requests of one import gather into one job after it.</remarks>
  private static Action AskForFolders(SqliteCommand command, EngineDerivationRequests? derivations, IReadOnlyCollection<string> minnexItemIds, string jobId) =>
      derivations is null || minnexItemIds.Count == 0
          ? () => { }
          : derivations.Save(command, EngineDerivationRequests.ItemFolders, minnexItemIds, EngineReason.OfJob(command, jobId, EngineDerivationRequests.ItemFolders), askingJobId: jobId);

  /// <summary>Records the outcome of a scope on its job source folder and on the selections it covers.</summary>
  private static void SetScanState(SqliteCommand command, JobScope jobScope, string state)
  {
    command.Parameters.Clear();
    command.CommandText = "UPDATE job_source_folders SET scan_state = $state WHERE id = $id;";
    var id = command.Parameters.Add("$id", SqliteType.Text);
    command.Parameters.AddWithValue("$state", state);
    foreach (var jobSourceFolderId in jobScope.CoveredJobSourceFolderIds.Prepend(jobScope.JobSourceFolderId))
    {
      id.Value = jobSourceFolderId;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>
  /// The SHA-256 of a file for the moves the content hash decides, read while other programs may
  /// read but not write it. Null when the file is gone or cannot be read now; the scan then treats
  /// it as vanished.
  /// </summary>
  private static byte[]? HashFile(string path)
  {
    try
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1 << 20, FileOptions.SequentialScan);
      return SHA256.HashData(stream);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  /// <param name="CoveredJobSourceFolderIds">Selections of the same source folder inside this scope, which it scans for them.</param>
  private sealed record JobScope(string JobSourceFolderId, ScanScope Scope, IReadOnlyList<string> CoveredJobSourceFolderIds);

  /// <summary>A decision, a warning, or counts, as the scan thread hands them to the emitting thread.</summary>
  private sealed record ScanOutput(ScanDecision? Decision = null, ScanTally? Counts = null, StageExecutionWarning? Warning = null, object? WarningDetails = null);
}

internal sealed record DiscoveryJobParams(
    IReadOnlyList<string> SourceFolders,
    DiscoveryWalkOptions ScanOptions)
{
  public static DiscoveryJobParams Parse(JsonElement jobParams)
  {
    if (jobParams.ValueKind != JsonValueKind.Object)
    {
      throw new ArgumentException("Discovery job_params must be a JSON object.");
    }

    if (!jobParams.TryGetProperty("sourceFolders", out var sourceFoldersElement) || sourceFoldersElement.ValueKind != JsonValueKind.Array)
    {
      throw new ArgumentException("Discovery job_params.sourceFolders must be a non-empty array.");
    }

    var sourceFolders = sourceFoldersElement.EnumerateArray()
        .Select(ReadSourceFolder)
        .ToArray();
    if (sourceFolders.Length == 0)
    {
      throw new ArgumentException("Discovery job_params.sourceFolders must include at least one source folder.");
    }

    var followSymlinks = true;
    var includeHidden = false;
    var retryUnfinished = true;
    if (jobParams.TryGetProperty("scanOptions", out var scanOptionsElement) && scanOptionsElement.ValueKind == JsonValueKind.Object)
    {
      followSymlinks = ReadOptionalBoolean(scanOptionsElement, "followSymlinks", defaultValue: true);
      includeHidden = ReadOptionalBoolean(scanOptionsElement, "includeHidden", defaultValue: false);
      retryUnfinished = ReadOptionalBoolean(scanOptionsElement, "retryUnfinished", defaultValue: true);
    }

    return new DiscoveryJobParams(sourceFolders, new DiscoveryWalkOptions(followSymlinks, includeHidden, RetryUnfinished: retryUnfinished));
  }

  private static string ReadSourceFolder(JsonElement element)
  {
    if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
    {
      throw new ArgumentException("Discovery source folders must be non-empty strings.");
    }

    return element.GetString()!;
  }

  private static bool ReadOptionalBoolean(JsonElement element, string propertyName, bool defaultValue)
  {
    if (!element.TryGetProperty(propertyName, out var property))
    {
      return defaultValue;
    }

    if (property.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
    {
      throw new ArgumentException($"Discovery scanOptions.{propertyName} must be a boolean.");
    }

    return property.GetBoolean();
  }
}
