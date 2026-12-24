using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The photos of an export: what the gallery shows for a view query or an album, or the photos of a selection as they
/// are named. The Sensitive default of the gallery is replaced by the export's three options: hidden photos, blurred
/// photos and the photos the sensitivity setting hides are in it or not as they say. Every other rule of what the
/// gallery keeps out (left-out photos, a hidden person or pet, folders left out, photos hidden in Apple Photos) stays.
/// A view or a smart album that chooses in Sensitive itself, and a view that shows everything out of sight, has no
/// Sensitive default in the gallery either: the export holds what it shows, whatever the options.
/// </summary>
internal static class ExportScope
{
  /// <summary>The most ordinals one read of <see cref="LeaveOut"/> takes (the batch of <see cref="ExportPlanner"/>).</summary>
  private const int OrdinalsPerRead = 2_000;

  private static readonly string Sensitive = SensitiveOverrides.ToStored(SensitiveOverride.Sensitive);

  /// <summary>The default the export lifts when it reads an album or a view: the export's options stand for it.</summary>
  internal static readonly IReadOnlySet<string> SensitiveLifted = new HashSet<string>(StringComparer.Ordinal) { AiDimensions.Sensitive };

  /// <summary>The defaults lifted when an export also includes excluded items (or exports a smart album that filters them).</summary>
  internal static readonly IReadOnlySet<string> SensitiveAndExcludedLifted = new HashSet<string>(StringComparer.Ordinal) { AiDimensions.Sensitive, ExportFacetSource.DimensionKey };

  /// <summary>The ordinals of the export in order, each once, at its first position.</summary>
  public static async Task<IReadOnlyList<int>> Resolve(ExportSettings settings, LibraryQueries queries, string databasePath, CancellationToken cancellationToken)
  {
    if (settings.View is { } view)
    {
      // Checked here so that an answer names the field of the export's body.
      var request = LibraryQueryRequest.Parse(view, "view");
      var ownSensitive = request.IncludeOutOfSight
          || (request.Selections.TryGetValue(AiDimensions.Sensitive, out var selection) && !selection.IsEmpty);
      var ownExcluded = request.IncludeOutOfSight
          || (request.Selections.TryGetValue(ExportFacetSource.DimensionKey, out var excludedSelection) && !excludedSelection.IsEmpty);
      var lifted = new HashSet<string>(StringComparer.Ordinal);
      if (!ownSensitive)
      {
        lifted.Add(AiDimensions.Sensitive);
      }

      if (settings.IncludeExcluded && !ownExcluded)
      {
        lifted.Add(ExportFacetSource.DimensionKey);
      }

      var members = await queries.ResultOrdinalsAsync(view, lifted, cancellationToken).ConfigureAwait(false);
      var distinct = Distinct(members);
      return ownSensitive ? distinct : LeaveOut(distinct, settings, databasePath, cancellationToken);
    }

    if (settings.Albums is { } albums)
    {
      var ordinals = new List<int>();
      var seen = new HashSet<int>();
      foreach (var albumId in albums)
      {
        var query = JsonSerializer.SerializeToElement(new { scope = new { albumId } });
        IReadOnlyList<int> members;
        try
        {
          // The gallery opens a smart album with its own selections, so one that chooses in Sensitive or Excluded shows what it chose.
          var lifted = settings.IncludeExcluded || queries.AlbumChooses(albumId, ExportFacetSource.DimensionKey)
              ? SensitiveAndExcludedLifted
              : SensitiveLifted;
          members = await queries.ResultOrdinalsAsync(query, lifted, cancellationToken).ConfigureAwait(false);
          if (!queries.AlbumChooses(albumId, AiDimensions.Sensitive))
          {
            members = LeaveOut(members, settings, databasePath, cancellationToken);
          }
        }
        catch (LibraryQueryValidationException ex)
        {
          throw ExportRefusedException.Invalid("albums", ex.Message);
        }

        ordinals.AddRange(members.Where(seen.Add));
      }

      return ordinals;
    }

    return Distinct(Photos(settings.Photos!, databasePath));
  }

  /// <summary>
  /// Takes out of a result found without the Sensitive default the photos whose option is off: the hidden
  /// photos unless <see cref="ExportSettings.IncludeHidden"/>, and the flagged photos unless the option of what the
  /// setting of flagged photos does with them (hide: <see cref="ExportSettings.IncludeSensitive"/>, blur:
  /// <see cref="ExportSettings.IncludeBlurred"/>) is on. With the setting show a flagged photo is shown as it is and
  /// stays. A photo without an assessment goes as a flagged photo does, or as the user chose for it. The others keep
  /// their order.
  /// </summary>
  private static List<int> LeaveOut(IReadOnlyList<int> ordinals, ExportSettings settings, string databasePath, CancellationToken cancellationToken)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var sensitivity = SensitivitySettingsStore.Read(connection);
    if (!sensitivity.Checking)
    {
      return ordinals.ToList();
    }

    var flagged = sensitivity.Flagged switch
    {
      FlaggedDisplay.Hide => settings.IncludeSensitive,
      FlaggedDisplay.Blur => settings.IncludeBlurred,
      _ => true,
    };
    if (flagged)
    {
      return ordinals.ToList();
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.ordinal
        FROM json_each($ordinals) AS wanted
        JOIN minnex_items AS m ON m.ordinal = wanted.value
        LEFT JOIN item_sensitivity AS s ON s.minnex_item_id = m.id AND s.assessed = 1
        LEFT JOIN sensitive_content_overrides AS chosen ON chosen.minnex_item_id = m.id AND s.minnex_item_id IS NULL
        WHERE COALESCE(s.state, chosen.override_state, '{Sensitive}') IN ('blurred', 'needs_review', '{Sensitive}');
        """;
    var batch = command.Parameters.Add("$ordinals", SqliteType.Text);
    var taken = new HashSet<int>();
    for (var start = 0; start < ordinals.Count; start += OrdinalsPerRead)
    {
      cancellationToken.ThrowIfCancellationRequested();
      batch.Value = JsonSerializer.Serialize(ordinals.Skip(start).Take(OrdinalsPerRead));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        taken.Add(reader.GetInt32(0));
      }
    }

    return ordinals.Where(ordinal => !taken.Contains(ordinal)).ToList();
  }

  private static List<int> Distinct(IEnumerable<int> ordinals)
  {
    var seen = new HashSet<int>();
    return ordinals.Where(seen.Add).ToList();
  }

  /// <summary>The ordinals of the photos named, a merged photo's id standing for the photo it went into.</summary>
  private static List<int> Photos(IReadOnlyList<string> ids, string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT wanted.value, m.ordinal
        FROM json_each($ids) AS wanted
        LEFT JOIN minnex_items AS m ON m.id = COALESCE((SELECT alias.minnex_item_id FROM minnex_item_aliases AS alias WHERE alias.alias_id = wanted.value), wanted.value)
        ORDER BY wanted.key;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var ordinals = new List<int>(ids.Count);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (reader.IsDBNull(1))
      {
        throw ExportRefusedException.Invalid("photos", $"Photo '{reader.GetString(0)}' was not found.");
      }

      ordinals.Add(reader.GetInt32(1));
    }

    return ordinals;
  }
}

/// <summary>An export that started: its job, the photos, files and bytes it writes, and its effective settings.</summary>
internal sealed record ExportStarted(string JobId, string ExportId, int Items, long Files, long Bytes, JsonObject Settings);

/// <summary>
/// Starts exports (<c>POST /api/app/exports</c>); <see cref="ExportReports"/> tells how they stand. An
/// export is an enrichment job with the one stage <c>write_export</c> over the photos of its scope; the files it
/// writes are planned and stored before the job is made, so the job and every rerun of it find them by the export id
/// in their job parameters and by the item number.
/// </summary>
internal sealed class ExportJobs
{
  /// <summary>The most file rows one write transaction inserts.</summary>
  private const int RowsPerTransaction = 5_000;

  /// <summary>How long an export no job names is kept: a start that stopped before it made its job leaves one.</summary>
  private static readonly TimeSpan UnclaimedKept = TimeSpan.FromHours(1);

  private readonly string databasePath;
  private readonly LibraryQueries queries;
  private readonly PipelineJobCreationService jobCreation;
  private readonly PipelineSchedulerService? scheduler;
  private readonly Func<DateTimeOffset> utcNow;

  /// <param name="writer">What the write stage does to a written file: the preview does the same to compare a file already there.</param>
  public ExportJobs(
      string databasePath,
      LibraryQueries queries,
      PipelineJobCreationService jobCreation,
      PipelineSchedulerService? scheduler,
      IExportFileWriter writer,
      LibraryIdentityQueries identity,
      DerivativeStore? derivatives = null,
      Func<DateTimeOffset>? utcNow = null)
  {
    this.databasePath = databasePath;
    this.queries = queries;
    this.jobCreation = jobCreation;
    this.scheduler = scheduler;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    Previews = new ExportPreviews(databasePath, this.utcNow, writer, identity, derivatives);
    Reports = new ExportReports(databasePath);
  }

  /// <summary>The previews of exports, kept for their pages.</summary>
  public ExportPreviews Previews { get; }

  /// <summary>How exports stand, one at a time and as a list of the newest.</summary>
  public ExportReports Reports { get; }

  /// <summary>The plan of an export as a preview: the checks of the start, with nothing written and no folder touched.</summary>
  public async Task<JsonObject> PreviewAsync(ExportSettings settings, CancellationToken cancellationToken)
  {
    ExportTargetCheck.RequireOutsideSourceFolders(databasePath, settings.Folder);
    var ordinals = await ExportScope.Resolve(settings, queries, databasePath, cancellationToken).ConfigureAwait(false);
    var folders = await FoldersAsync(settings, ordinals, cancellationToken).ConfigureAwait(false);
    return Previews.Make(settings, ordinals, folders, cancellationToken);
  }

  public async Task<ExportStarted> StartAsync(ExportSettings settings, CancellationToken cancellationToken)
  {
    ExportTargetCheck.RequireOutsideSourceFolders(databasePath, settings.Folder);
    var ordinals = await ExportScope.Resolve(settings, queries, databasePath, cancellationToken).ConfigureAwait(false);
    var folders = await FoldersAsync(settings, ordinals, cancellationToken).ConfigureAwait(false);
    var albumList = settings.AlbumCopies == ExportSettings.Once ? ((ExportAlbumFolders)folders).Albums : null;
    var now = utcNow();
    DeleteUnclaimed(now - UnclaimedKept);
    var exportId = $"export_{Guid.NewGuid():N}";
    InsertExport(exportId, settings, now);
    string? writtenList = null;
    try
    {
      var planOptions = new ExportPlanOptions(settings.IncludeCompanionRaw, settings.EditedVersions);
      var plan = StorePlan(exportId, ordinals, settings.Folder, folders, albumList is not null, planOptions, cancellationToken);
      if (plan.Items.Count == 0)
      {
        throw ExportRefusedException.Invalid(settings.ScopeField, "The export holds no photos.");
      }

      if (plan.NotReady > 0)
      {
        throw NotReady(plan.NotReady);
      }

      try
      {
        Directory.CreateDirectory(settings.Folder);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
      {
        throw new ExportRefusedException(StatusCodes.Status404NotFound, "folder_not_found", $"The folder '{settings.Folder}' does not exist on the engine's computer and cannot be made.");
      }

      if (albumList is not null)
      {
        writtenList = ExportAlbumList.Write(databasePath, exportId, settings.Folder, albumList, plan.AlbumsOfItems, cancellationToken);
      }

      UpdateCounts(exportId, plan);
      var name = Path.GetFileName(settings.Folder);
      var created = jobCreation.Create(new PipelineJobCreationRequest(
          PipelineJobType.Enrichment,
          $"Export to {(name.Length == 0 ? settings.Folder : name)}",
          new[] { ExportStageContracts.WriteExportStageId },
          JobParams: JsonSerializer.SerializeToElement(new { export = new { exportId, targetFolder = settings.Folder, embedMetadataInFiles = settings.EmbedMetadataInFiles, aiValues = settings.AiValues, allRegions = settings.AllRegions } }),
          SeedItems: plan.Items.Select(minnexItemId => new PipelineSeedItem(MinnexItemId: minnexItemId)).ToArray()));
      scheduler?.Wake();
      return new ExportStarted(created.JobId, exportId, plan.Items.Count, plan.Files, plan.Bytes, settings.PublicSettings());
    }
    catch
    {
      DeleteExport(exportId);
      if (writtenList is not null)
      {
        File.Delete(writtenList);
      }

      throw;
    }
  }

  /// <summary>The folders of the photos by the layout: their own folders, the folders of their albums, or rendered from templates.</summary>
  private async Task<IExportFolders> FoldersAsync(ExportSettings settings, IReadOnlyList<int> ordinals, CancellationToken cancellationToken)
  {
    if (settings.Layout == ExportSettings.AlbumsLayout)
    {
      var albums = await ExportAlbums.ReadAsync(queries, databasePath, ordinals, cancellationToken).ConfigureAwait(false);
      return new ExportAlbumFolders(albums, settings.AlbumCopies!);
    }

    if (settings.Layout == ExportSettings.TemplateLayout)
    {
      var used = ExportTemplateValues.Used(settings.FolderTemplate!, settings.FileNameTemplate!);
      var albums = ExportTemplateAlbums.NeedsAlbums(used)
          ? await ExportTemplateAlbums.ReadAsync(settings, queries, databasePath, ordinals, cancellationToken).ConfigureAwait(false)
          : null;
      var counters = ExportTemplateCounters.NeedsCounters(used)
          ? new ExportTemplateCounters(ordinals)
          : null;
      return new ExportTemplateFolders(settings.FolderTemplate!, settings.FileNameTemplate!, albums, counters);
    }

    return ExportSourceFolders.Instance;
  }

  public static ExportRefusedException NotReady(int count) => new(
      StatusCodes.Status409Conflict,
      "export_not_ready",
      $"{count.ToString(CultureInfo.InvariantCulture)} photos are still being added. Start the export when they are done.");

  /// <summary>
  /// Plans the export in the folders of its layout and stores its file rows, each with the name it is written under in
  /// the target folder (<see cref="ExportNames"/>); the rows of a plan that cannot start are deleted with the export.
  /// </summary>
  /// <param name="keepAlbums">Whether the albums of each photo are kept, by item number, for the album list.</param>
  private StoredPlan StorePlan(string exportId, IReadOnlyList<int> ordinals, string targetFolder, IExportFolders folders, bool keepAlbums, ExportPlanOptions planOptions, CancellationToken cancellationToken)
  {
    var names = ExportNames.ForTarget(targetFolder);
    var items = new List<string>();
    var albumsOfItems = new List<IReadOnlyList<int>>();
    var notReady = 0;
    long files = 0;
    long bytes = 0;
    var pending = new List<ExportFileRow>(RowsPerTransaction);
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      foreach (var item in ExportPlanner.Plan(connection, ordinals, 0, folders, cancellationToken, planOptions))
      {
        items.Add(item.MinnexItemId);
        if (keepAlbums)
        {
          albumsOfItems.Add(item.AlbumPositions);
        }

        if (!item.Ready)
        {
          notReady++;
          continue;
        }

        if (notReady > 0)
        {
          // The export cannot start: what is left is only counted.
          continue;
        }

        foreach (var file in names.Apply(item).Files)
        {
          files++;
          bytes += file.Bytes;
          pending.Add(file with { ExportId = exportId });
          if (pending.Count == RowsPerTransaction)
          {
            InsertFiles(pending);
            pending.Clear();
          }
        }
      }
    }

    if (notReady == 0 && pending.Count > 0)
    {
      InsertFiles(pending);
    }

    return new StoredPlan(items, notReady, files, bytes, albumsOfItems);
  }

  private void InsertFiles(IReadOnlyList<ExportFileRow> rows)
  {
    Write(command =>
    {
      command.CommandText = """
          INSERT INTO export_files (export_id, item_index, seq, minnex_item_id, role, file_copy_id, derivative_id, relative_folder, file_name, bytes, albums)
          VALUES ($export, $index, $seq, $item, $role, $copy, $derivative, $folder, $name, $bytes, $albums);
          """;
      var export = command.Parameters.Add("$export", SqliteType.Text);
      var index = command.Parameters.Add("$index", SqliteType.Integer);
      var seq = command.Parameters.Add("$seq", SqliteType.Integer);
      var item = command.Parameters.Add("$item", SqliteType.Text);
      var role = command.Parameters.Add("$role", SqliteType.Text);
      var copy = command.Parameters.Add("$copy", SqliteType.Text);
      var derivative = command.Parameters.Add("$derivative", SqliteType.Text);
      var folder = command.Parameters.Add("$folder", SqliteType.Text);
      var name = command.Parameters.Add("$name", SqliteType.Text);
      var size = command.Parameters.Add("$bytes", SqliteType.Integer);
      var albums = command.Parameters.Add("$albums", SqliteType.Text);
      foreach (var row in rows)
      {
        albums.Value = (object?)ExportAlbumName.Stored(row.Albums) ?? DBNull.Value;
        export.Value = row.ExportId;
        index.Value = row.ItemIndex;
        seq.Value = row.Seq;
        item.Value = row.MinnexItemId;
        role.Value = row.Role;
        copy.Value = (object?)row.FileCopyId ?? DBNull.Value;
        derivative.Value = (object?)row.DerivativeId ?? DBNull.Value;
        folder.Value = row.RelativeFolder;
        name.Value = row.FileName;
        size.Value = row.Bytes;
        command.ExecuteNonQuery();
      }
    });
  }

  private void DeleteUnclaimed(DateTimeOffset before) => Write(command =>
  {
    command.CommandText = """
        DELETE FROM exports
        WHERE created_at < $before
          AND id NOT IN (SELECT json_extract(job_params, '$.export.exportId') FROM jobs WHERE json_extract(job_params, '$.export.exportId') IS NOT NULL);
        """;
    command.Parameters.AddWithValue("$before", Timestamp(before));
    command.ExecuteNonQuery();
  });

  private void InsertExport(string exportId, ExportSettings settings, DateTimeOffset now) => Write(command =>
  {
    command.CommandText = "INSERT INTO exports (id, target_folder, settings, created_at) VALUES ($id, $folder, $settings, $now);";
    command.Parameters.AddWithValue("$id", exportId);
    command.Parameters.AddWithValue("$folder", settings.Folder);
    command.Parameters.AddWithValue("$settings", settings.Stored);
    command.Parameters.AddWithValue("$now", Timestamp(now));
    command.ExecuteNonQuery();
  });

  private void UpdateCounts(string exportId, StoredPlan plan) => Write(command =>
  {
    command.CommandText = "UPDATE exports SET item_count = $items, file_count = $files, total_bytes = $bytes WHERE id = $id;";
    command.Parameters.AddWithValue("$id", exportId);
    command.Parameters.AddWithValue("$items", plan.Items.Count);
    command.Parameters.AddWithValue("$files", plan.Files);
    command.Parameters.AddWithValue("$bytes", plan.Bytes);
    command.ExecuteNonQuery();
  });

  /// <summary>Deletes an export and, with it, its file rows.</summary>
  private void DeleteExport(string exportId) => Write(command =>
  {
    command.CommandText = "DELETE FROM exports WHERE id = $id;";
    command.Parameters.AddWithValue("$id", exportId);
    command.ExecuteNonQuery();
  });

  private void Write(Action<SqliteCommand> write)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    write(command);
    transaction.Commit();
  }

  /// <summary>A time as the engine stores it (<see cref="PipelineJobCreationService"/>).</summary>
  private static string Timestamp(DateTimeOffset time) =>
      time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  /// <param name="AlbumsOfItems">The album positions of each photo by item number; empty when they are not kept.</param>
  private sealed record StoredPlan(IReadOnlyList<string> Items, int NotReady, long Files, long Bytes, IReadOnlyList<IReadOnlyList<int>> AlbumsOfItems);
}
