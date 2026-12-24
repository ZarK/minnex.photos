using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A kept preview: its id, until when it is kept, its index, the target folder it was computed for, and the folders of
/// its layout, by which a page plans its photos again.
/// </summary>
internal sealed record ExportPreview(string Id, DateTimeOffset ExpiresAt, ExportPreviewIndex Index, string Folder, IExportFolders Folders, ExportPlanOptions PlanOptions = default);

/// <summary>Which files of a preview a page of rows holds, and in what order.</summary>
/// <param name="Folder">The folder number whose files directly in it are given; null for every file.</param>
/// <param name="Sort">The order; null for export order.</param>
/// <param name="Find">Only the files whose path in the export holds this text.</param>
/// <param name="AlreadyThere">Only the files already in the target folder with the same content.</param>
internal sealed record ExportFileFilter(int? Folder, ExportPreviewSort? Sort, string? Find, bool AlreadyThere)
{
  public const string AlreadyThereSet = "alreadyThere";
  public const string LeftOutSet = "leftOut";
}

/// <summary>
/// The previews of exports (<c>POST /api/app/exports/preview</c>): the totals of a plan, its folders, its file rows by
/// pages, the files found by a part of their path, the files already in the target folder and the photos left out, with
/// nothing written. Each file the export writes is followed by its sidecar, which counts as a file and has no size yet. A preview keeps the index of its plan (<see cref="ExportPreviewIndex"/>); a page of rows plans the
/// photos of its rows again from their ordinals. The last two previews are kept, each for ten minutes.
/// </summary>
internal sealed class ExportPreviews
{
  /// <summary>The most rows of one page.</summary>
  public const int PageLimit = 500;

  /// <summary>The role of the row of a sidecar, which follows the row of its file.</summary>
  public const string SidecarRole = "sidecar";

  /// <summary>The previews kept (the number of results <see cref="LibraryQueries"/> keeps).</summary>
  private const int Kept = 2;

  private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(10);
  private static readonly MediaFormatCatalog Formats = MediaFormatCatalog.CreateDefault();

  private readonly string databasePath;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly IExportFileWriter writer;
  private readonly LibraryIdentityQueries identity;
  private readonly DerivativeStore? derivatives;
  private readonly object gate = new();
  private readonly List<ExportPreview> previews = new();

  public ExportPreviews(string databasePath, Func<DateTimeOffset> utcNow, IExportFileWriter writer, LibraryIdentityQueries identity, DerivativeStore? derivatives = null)
  {
    this.databasePath = databasePath;
    this.utcNow = utcNow;
    this.writer = writer;
    this.identity = identity;
    this.derivatives = derivatives;
  }

  /// <summary>
  /// Plans an export in the folders of its layout and keeps it as a preview; the answer holds the totals and the first
  /// page of file rows.
  /// </summary>
  public JsonObject Make(ExportSettings settings, IReadOnlyList<int> ordinals, IExportFolders folders, CancellationToken cancellationToken)
  {
    var index = new ExportPreviewIndex();
    var names = ExportNames.ForTarget(settings.Folder);
    var planOptions = new ExportPlanOptions(settings.IncludeCompanionRaw, settings.EditedVersions);
    var writeOptions = new ExportWriteOptions(settings.EmbedMetadataInFiles, settings.AiValues, settings.AllRegions);
    var targetExists = Directory.Exists(settings.Folder);
    var previewImageFiles = targetExists ? new List<(string MinnexItemId, string FileCopyId)>() : null;
    IReadOnlySet<string>? previewPetsWithRegion = null;
    var rows = new JsonArray();
    var ready = 0;
    var notReady = 0;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      foreach (var planned in ExportPlanner.Plan(connection, ordinals, 0, folders, cancellationToken, planOptions))
      {
        if (!planned.Ready)
        {
          notReady++;
          continue;
        }

        // Named in export order, as the start names its plan, so the preview gives the names the job writes.
        var item = names.Apply(planned);
        ready++;
        var first = index.Files;
        index.Add(item);
        if (previewImageFiles is not null && item.LeftOut is null)
        {
          foreach (var file in item.Files)
          {
            if (file.FileCopyId is not null && Formats.Classify(file.FileName)?.Entry.Kind != MediaFormatKind.Video)
            {
              previewImageFiles.Add((file.MinnexItemId, file.FileCopyId));
            }
          }
        }

        // Each file and then its sidecar (ExportPreviewIndex.Add).
        for (var at = 0; item.LeftOut is null && at < 2 * item.Files.Count && rows.Count < PageLimit; at++)
        {
          rows.Add(Row(item.Files[at / 2], index.File(first + at)));
        }
      }

      if (ready + notReady == 0)
      {
        throw ExportRefusedException.Invalid(settings.ScopeField, "The export holds no photos.");
      }

      if (notReady > 0)
      {
        throw ExportJobs.NotReady(notReady);
      }

      index.Finish();
      ReadProblems(connection, index.LeftOut);
      if (previewImageFiles is not null)
      {
        previewPetsWithRegion = ExportPeople.PetsWithRegion(connection, previewImageFiles);
      }
    }

    index.MarkAlreadyThere(ExportTargetCheck.SameFilesThere(index, settings.Folder, (files, token) => PlanFiles(index, folders, planOptions, files, token, previewPetsWithRegion), writer, identity, writeOptions, cancellationToken, derivatives));
    var (drive, free) = ExportTargetCheck.Space(settings.Folder);

    var preview = new ExportPreview($"preview_{Guid.NewGuid():N}", utcNow() + KeptFor, index, settings.Folder, folders, planOptions);
    lock (gate)
    {
      previews.Insert(0, preview);
      if (previews.Count > Kept)
      {
        previews.RemoveRange(Kept, previews.Count - Kept);
      }
    }

    var kinds = new JsonArray();
    for (var kind = 0; kind < ExportPreviewIndex.KindNames.Count; kind++)
    {
      if (index.Kinds[kind] > 0)
      {
        kinds.Add(new JsonObject { ["kind"] = ExportPreviewIndex.KindNames[kind], ["files"] = index.Kinds[kind] });
      }
    }

    var answer = new JsonObject
    {
      ["previewId"] = preview.Id,
      ["items"] = ready,
      ["files"] = index.Files,
      ["bytes"] = index.Bytes,
      ["page"] = Page(PageLimit, 0, index.Files),
      ["rows"] = rows,
      ["photos"] = index.Photos,
      ["folder"] = settings.Folder,
      ["kinds"] = kinds,
      ["pairs"] = new JsonObject { ["live"] = index.Pairs.Live, ["rawJpeg"] = index.Pairs.RawJpeg },
      ["alreadyThere"] = new JsonObject { ["files"] = index.AlreadyThere.Files, ["bytes"] = index.AlreadyThere.Bytes, ["folders"] = index.AlreadyThere.Folders },
      ["leftOut"] = new JsonObject
      {
        ["photos"] = index.LeftOut.Count,
        ["bytes"] = index.LeftOut.Sum(photo => photo.Bytes),
        ["folders"] = index.LeftOut.Select(photo => photo.Folder).Distinct(StringComparer.Ordinal).Count(),
      },
      ["space"] = new JsonObject { ["drive"] = drive, ["needed"] = index.Bytes - index.AlreadyThere.Bytes, ["free"] = free },
      ["tree"] = new JsonObject { ["folders"] = index.Tree.Folders, ["foldersWithFiles"] = index.Tree.FoldersWithFiles },
      ["naming"] = new JsonObject
      {
        ["duplicateNames"] = index.Naming.DuplicateNames,
        ["fallbackNames"] = index.Naming.FallbackNames,
        ["fallbackFolders"] = index.Naming.FallbackFolders,
        ["shortened"] = index.Naming.Shortened,
      },
      ["settings"] = settings.PublicSettings(),
    };
    if (settings.AlbumCopies == ExportSettings.Once)
    {
      // The start writes it; the preview only names it.
      answer["albumList"] = new JsonObject { ["folder"] = settings.Folder, ["name"] = ExportAlbumList.FileName };
    }

    return answer;
  }

  /// <summary>A kept preview of this id; null for an unknown or forgotten one.</summary>
  public ExportPreview? Get(string previewId)
  {
    lock (gate)
    {
      var now = utcNow();
      previews.RemoveAll(kept => kept.ExpiresAt <= now);
      return previews.FirstOrDefault(kept => kept.Id == previewId);
    }
  }

  /// <summary>
  /// A page of a preview's file rows: every file in export order, or only those of one folder, found by a text, or
  /// already in the target folder, each in export order or in a sort.
  /// </summary>
  public JsonObject Files(ExportPreview preview, ExportFileFilter filter, long offset, int limit, CancellationToken cancellationToken)
  {
    var index = preview.Index;
    var source = filter.Folder is { } folder ? index.FilesIn(folder, filter.Sort) : index.AllFiles(filter.Sort);
    var matched = filter.Find is { } find ? index.Find(find).Matched : null;
    var picked = new List<int>(limit);
    long total;
    if (matched is null && !filter.AlreadyThere)
    {
      total = source.Count;
      for (var at = offset; at < total && picked.Count < limit; at++)
      {
        picked.Add(source[(int)at]);
      }
    }
    else
    {
      total = 0;
      foreach (var file in source)
      {
        if ((matched is not null && !matched[file]) || (filter.AlreadyThere && !index.IsAlreadyThere(file)))
        {
          continue;
        }

        if (total >= offset && picked.Count < limit)
        {
          picked.Add(file);
        }

        total++;
      }
    }

    // A file whose photo is planned no more (it was deleted or changed after the preview) keeps the row the preview
    // planned, so a page has a row for each file its total counts.
    var planned = PlanFiles(index, preview.Folders, preview.PlanOptions, picked, cancellationToken);
    var missed = picked.Where(file => !planned.ContainsKey(file)).Select(index.OrdinalOf).Distinct().ToArray();
    var ids = missed.Length == 0 ? new Dictionary<int, string>() : MinnexItemIds(missed);
    var rows = new JsonArray();
    foreach (var file in picked)
    {
      var indexed = index.File(file);
      rows.Add(planned.TryGetValue(file, out var row)
          ? Row(row, indexed)
          : Row(ids.GetValueOrDefault(indexed.Ordinal), indexed.Role, indexed.Folder, indexed.Name, indexed.Bytes, indexed.Seq, indexed.Suffixed, indexed));
    }

    return new JsonObject
    {
      ["previewId"] = preview.Id,
      ["page"] = Page(limit, offset, total),
      ["rows"] = rows,
    };
  }

  /// <summary>One level of the tree: a folder's numbers and a page of its subfolders, each with everything below it.</summary>
  public static JsonObject Folder(ExportPreview preview, int folder, ExportPreviewSort sort, long offset, int limit)
  {
    var index = preview.Index;
    var count = index.CountOf(folder);
    var subfolders = index.Subfolders(folder, sort);
    var listed = new JsonArray();
    for (var at = offset; at < subfolders.Count && listed.Count < limit; at++)
    {
      var sub = subfolders[(int)at];
      var subCount = index.CountOf(sub);
      listed.Add(new JsonObject { ["name"] = index.NameOf(sub), ["path"] = index.PathOf(sub), ["photos"] = subCount.Photos, ["files"] = subCount.Files, ["bytes"] = subCount.Bytes });
    }

    return new JsonObject
    {
      ["path"] = index.PathOf(folder),
      ["photos"] = count.Photos,
      ["files"] = count.Files,
      ["bytes"] = count.Bytes,
      ["filesHere"] = index.FilesHere(folder),
      ["page"] = Page(limit, offset, subfolders.Count),
      ["folders"] = listed,
    };
  }

  /// <summary>The folders of the files found by a text, of the files already in the target folder, or of the photos left out.</summary>
  public static JsonObject Groups(ExportPreview preview, string? find, string? set, ExportPreviewSort sort, long offset, int limit)
  {
    var index = preview.Index;
    List<(string Path, ExportPreviewCount Count)> groups;
    long files;
    long photos;
    if (set == ExportFileFilter.LeftOutSet)
    {
      groups = ExportPreviewIndex.Order(index.LeftOutGroups(), sort);
      files = 0;
      photos = index.LeftOut.Count;
    }
    else
    {
      var found = set == ExportFileFilter.AlreadyThereSet ? index.AlreadyThereGroups() : index.Find(find!).Groups;
      groups = ExportPreviewIndex.Order(found.ByFolder.Select(group => (index.PathOf(group.Key), group.Value)), sort);
      files = found.Files;
      photos = found.Photos;
    }

    var listed = new JsonArray();
    for (var at = offset; at < groups.Count && listed.Count < limit; at++)
    {
      var (path, count) = groups[(int)at];
      listed.Add(new JsonObject { ["path"] = path, ["files"] = count.Files, ["photos"] = count.Photos, ["bytes"] = count.Bytes });
    }

    return new JsonObject
    {
      ["files"] = files,
      ["photos"] = photos,
      ["folders"] = groups.Count,
      ["page"] = Page(limit, offset, groups.Count),
      ["groups"] = listed,
    };
  }

  /// <summary>The photos left out of one folder of the library, or of all, by name.</summary>
  public static JsonObject LeftOut(ExportPreview preview, string? folder, long offset, int limit)
  {
    var photos = preview.Index.LeftOut
        .Where(photo => folder is null || string.Equals(photo.Folder, folder, StringComparison.Ordinal))
        .OrderBy(photo => photo.Name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(photo => photo.MinnexItemId, StringComparer.Ordinal)
        .ToList();
    var rows = new JsonArray();
    foreach (var photo in photos.Skip((int)Math.Min(offset, photos.Count)).Take(limit))
    {
      rows.Add(new JsonObject { ["minnexItemId"] = photo.MinnexItemId, ["name"] = photo.Name, ["bytes"] = photo.Bytes, ["problem"] = photo.Problem });
    }

    return new JsonObject { ["page"] = Page(limit, offset, photos.Count), ["rows"] = rows };
  }

  /// <summary>
  /// The details of one file of a preview: where it is in the library, where the export writes it, its size and kind,
  /// and the other file of its pair. Refused with the field for a photo or a file the preview does not write.
  /// </summary>
  public JsonObject File(ExportPreview preview, string minnexItemId, int seq, CancellationToken cancellationToken)
  {
    ExportPlannedItem? item = null;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT ordinal FROM minnex_items WHERE id = $id AND state = 'active';";
      command.Parameters.AddWithValue("$id", minnexItemId);
      if (command.ExecuteScalar() is long ordinal && preview.Index.HasPhoto((int)ordinal))
      {
        item = ExportPlanner.Plan(connection, new[] { (int)ordinal }, 0, preview.Folders, cancellationToken, preview.PlanOptions).FirstOrDefault();
      }
    }

    if (item is null || item.Files.Count == 0)
    {
      throw ExportRefusedException.Invalid("minnexItemId", "That photo writes no file in this export preview.");
    }

    var named = item.Files.Select(row => preview.Index.Named(item.Ordinal, row)).ToArray();
    var file = named.FirstOrDefault(row => row.Seq == seq)
        ?? throw ExportRefusedException.Invalid("seq", "That photo writes no file of this number.");
    var other = item.Pair is null || file.Role == ExportPlanner.EditedRole
        ? null
        : named.FirstOrDefault(row => row.Seq != seq && row.Role is (ExportPlanner.VisualRole or ExportPlanner.PairRole) && row.RelativeFolder == file.RelativeFolder);
    string? libraryPath;
    string? problem = null;
    if (file.DerivativeId is not null)
    {
      if (derivatives is null)
      {
        libraryPath = null;
        problem = "missing";
      }
      else
      {
        var (found, filePath, exists) = derivatives.FindExportFile(file.DerivativeId);
        if (!found)
        {
          libraryPath = null;
          problem = "missing";
        }
        else if (exists)
        {
          libraryPath = filePath;
        }
        else
        {
          var shown = identity.FindShownFile(file.MinnexItemId);
          if (shown.Error == "source_folder_not_connected")
          {
            libraryPath = null;
            problem = "not_connected";
          }
          else if (shown.Error is not null || shown.FilePath is null || !System.IO.File.Exists(shown.FilePath))
          {
            libraryPath = filePath;
            problem = "missing";
          }
          else
          {
            libraryPath = filePath;
          }
        }
      }
    }
    else
    {
      var source = identity.FindFileCopyFile(file.FileCopyId!);
      libraryPath = source.FilePath;
      if (source.Error == "source_folder_not_connected")
      {
        libraryPath = null;
        problem = "not_connected";
      }
      else if (source.Error is not null || source.FilePath is null || !System.IO.File.Exists(source.FilePath))
      {
        problem = "missing";
      }
    }

    return new JsonObject
    {
      ["name"] = file.FileName,
      ["suffixed"] = file.Suffixed,
      ["fallbackName"] = preview.Index.IsFallbackNameOrdinal(item.Ordinal),
      ["shortened"] = preview.Index.IsShortenedOrdinal(item.Ordinal),
      ["folder"] = file.RelativeFolder,
      ["kind"] = ExportPreviewIndex.KindName(file.FileName),
      ["bytes"] = file.Bytes,
      ["libraryPath"] = libraryPath,
      ["libraryProblem"] = problem,
      ["exportPath"] = Path.Combine(preview.Folder, file.RelativeFolder, file.FileName),
      ["pair"] = other is null ? null : new JsonObject { ["name"] = other.FileName, ["bytes"] = other.Bytes, ["kind"] = item.Pair },
    };
  }

  /// <summary>
  /// Plans again the photos of these files of an index in the folders of its layout (one read per 2,000 photos) and
  /// gives each file its row, with the name of the preview.
  /// </summary>
  private Dictionary<int, ExportFileRow> PlanFiles(ExportPreviewIndex index, IExportFolders folders, ExportPlanOptions planOptions, IReadOnlyList<int> files, CancellationToken cancellationToken, IReadOnlySet<string>? petsWithRegion = null)
  {
    var rows = new Dictionary<int, ExportFileRow>(files.Count);
    if (files.Count == 0)
    {
      return rows;
    }

    var ordinals = files.Select(index.OrdinalOf).Distinct().ToArray();
    var items = new Dictionary<int, ExportPlannedItem>(ordinals.Length);
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      foreach (var item in ExportPlanner.Plan(connection, ordinals, 0, folders, cancellationToken, planOptions))
      {
        items[item.Ordinal] = item;
      }
    }

    foreach (var file in files)
    {
      if (items.TryGetValue(index.OrdinalOf(file), out var item) && item.Files.FirstOrDefault(row => row.Seq == index.SeqOf(file)) is { } row)
      {
        var named = index.Named(item.Ordinal, row);
        rows[file] = petsWithRegion is null ? named : named with { PetsWithRegion = petsWithRegion };
      }
    }

    return rows;
  }

  /// <summary>The problem of the newest revision of the file of each photo left out, in one read.</summary>
  private static void ReadProblems(SqliteConnection connection, IReadOnlyList<ExportPreviewLeftOut> photos)
  {
    if (photos.Count == 0)
    {
      return;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT wanted.value, (SELECT r.problem FROM file_copy_revisions AS r WHERE r.file_copy_id = wanted.value ORDER BY r.seq DESC LIMIT 1)
        FROM json_each($ids) AS wanted;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(photos.Select(photo => photo.FileCopyId).Distinct().ToArray()));
    var problems = new Dictionary<string, string?>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        problems[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
      }
    }

    foreach (var photo in photos)
    {
      photo.Problem = problems.GetValueOrDefault(photo.FileCopyId);
    }
  }

  private static JsonObject Page(int limit, long offset, long total) => new()
  {
    ["limit"] = limit,
    ["offset"] = offset,
    ["total"] = total,
  };

  /// <summary>The minnex item id of each of these ordinals, whatever the state of the photo, in one read.</summary>
  private Dictionary<int, string> MinnexItemIds(IReadOnlyList<int> ordinals)
  {
    var ids = new Dictionary<int, string>(ordinals.Count);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT m.ordinal, m.id FROM json_each($ordinals) AS wanted JOIN minnex_items AS m ON m.ordinal = wanted.value;";
    command.Parameters.AddWithValue("$ordinals", JsonSerializer.Serialize(ordinals));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids[reader.GetInt32(0)] = reader.GetString(1);
    }

    return ids;
  }

  /// <summary>The row of an entry of the index: the planned file, or for its sidecar entry the sidecar of that file.</summary>
  private static JsonObject Row(ExportFileRow file, ExportPreviewFile indexed) =>
      Row(file.MinnexItemId, file.Role, file.RelativeFolder, indexed.Sidecar ? file.SidecarName : file.FileName, file.Bytes, file.Seq, file.Suffixed, indexed);

  /// <summary>
  /// A file row; for a sidecar entry the row of the sidecar: role <see cref="SidecarRole"/> and no bytes, as its size is
  /// known only once the export makes it.
  /// </summary>
  /// <param name="suffixed">Whether the name has a short suffix because another file of the export has it in that folder.</param>
  private static JsonObject Row(string? minnexItemId, string role, string folder, string name, long bytes, int seq, bool suffixed, ExportPreviewFile indexed) => new()
  {
    ["minnexItemId"] = minnexItemId,
    ["role"] = indexed.Sidecar ? SidecarRole : role,
    ["folder"] = folder,
    ["name"] = name,
    ["bytes"] = indexed.Sidecar ? null : bytes,
    ["suffixed"] = suffixed,
    ["fallbackName"] = indexed.FallbackName,
    ["shortened"] = indexed.Shortened,
    ["seq"] = seq,
    ["kind"] = indexed.Kind,
    ["pair"] = indexed.PairKind is null ? null : new JsonObject { ["kind"] = indexed.PairKind, ["name"] = indexed.PartnerName },
  };
}
