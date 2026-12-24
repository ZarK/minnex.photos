using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One photo of an export plan: its number in the export, and the files it writes once it is ready.</summary>
/// <param name="Ready">False while the photo has no file name or folder yet; such a photo has no files.</param>
/// <param name="Ordinal">The photo's ordinal, by which a page of a preview is planned again.</param>
/// <param name="Pair">
/// <see cref="ExportPlanner.LivePair"/> or <see cref="ExportPlanner.RawJpegPair"/> when the photo writes the two halves of
/// a pair; else null.
/// </param>
/// <param name="LeftOut">The visual copy of a ready photo that writes no file: it is damaged and has no partner.</param>
/// <param name="BaseName">
/// The photo's file name, which each of its files has before its own extension; null while the photo is not ready.
/// </param>
internal sealed record ExportPlannedItem(
    int ItemIndex,
    string MinnexItemId,
    bool Ready,
    IReadOnlyList<ExportFileRow> Files,
    int Ordinal,
    string? Pair = null,
    ExportLeftOut? LeftOut = null,
    string? BaseName = null,
    bool FallbackName = false,
    bool FallbackFolder = false,
    bool Shortened = false,
    bool DuplicateName = false)
{
  /// <summary>
  /// The positions in <see cref="ExportAlbums.Albums"/> of the albums that hold the photo, with the album layout; empty
  /// with another layout.
  /// </summary>
  public IReadOnlyList<int> AlbumPositions { get; init; } = Array.Empty<int>();
}

/// <summary>The resolved destination folders of one photo, together with any template fallback or shortening notice.</summary>
internal readonly record struct ExportResolvedFolders(IReadOnlyList<string> Folders, bool FallbackFolder = false, bool Shortened = false);

/// <summary>The resolved base file name of one photo, together with any template fallback or shortening notice.</summary>
internal readonly record struct ExportResolvedBaseName(string BaseName, bool FallbackName = false, bool Shortened = false);

/// <summary>The folders and file base names of the export a photo's files go to, by the layout of the export.</summary>
internal interface IExportFolders
{
  /// <summary>Prepares any per-batch values needed before planning the photos in <paramref name="ordinals"/>.</summary>
  void Prepare(SqliteConnection connection, IReadOnlyList<int> ordinals)
  {
  }

  /// <summary>Clears any prepared batch state after planning finishes.</summary>
  void ClearPrepared()
  {
  }

  /// <summary>The folders, relative to the target folder, in the order the photo's files are written there.</summary>
  IReadOnlyList<string> FoldersOf(int ordinal, string minnexItemFolder);

  /// <summary>The base file name (without extension) for the photo's files in this layout.</summary>
  string BaseNameOf(int ordinal, string minnexItemFileName) => minnexItemFileName;

  /// <summary>Resolves the destination folders and whether a folder template fell back to root or was shortened.</summary>
  ExportResolvedFolders ResolveFolders(int ordinal, string minnexItemFolder) => new(FoldersOf(ordinal, minnexItemFolder));

  /// <summary>Resolves the base file name and whether a file-name template fell back to the original name or was shortened.</summary>
  ExportResolvedBaseName ResolveBaseName(int ordinal, string minnexItemFileName) => new(BaseNameOf(ordinal, minnexItemFileName));

  /// <summary>The positions of the albums that hold the photo; empty when the layout has no albums.</summary>
  IReadOnlyList<int> AlbumPositionsOf(int ordinal);

  /// <summary>
  /// The albums the sidecars of the photo's files record: every album that holds it, in order, when the layout writes it
  /// once for all of them; else none.
  /// </summary>
  IReadOnlyList<ExportAlbumName> SidecarAlbumsOf(int ordinal);
}

/// <summary>The source folder structure (FR-32-011): each photo in the folder it has in the library.</summary>
internal sealed class ExportSourceFolders : IExportFolders
{
  public static readonly ExportSourceFolders Instance = new();

  private ExportSourceFolders()
  {
  }

  public IReadOnlyList<string> FoldersOf(int ordinal, string minnexItemFolder) => new[] { minnexItemFolder };

  public IReadOnlyList<int> AlbumPositionsOf(int ordinal) => Array.Empty<int>();

  public IReadOnlyList<ExportAlbumName> SidecarAlbumsOf(int ordinal) => Array.Empty<ExportAlbumName>();
}

/// <summary>
/// The album structure (FR-32-015, FR-32-016): a photo goes into the folder of each album that holds it
/// (<see cref="ExportSettings.EachAlbum"/>), or once, into the folder of the first of them
/// (<see cref="ExportSettings.Once"/>). A photo that no album holds goes into the target folder itself.
/// </summary>
internal sealed class ExportAlbumFolders : IExportFolders
{
  private static readonly string[] Root = { string.Empty };

  private readonly ExportAlbums albums;
  private readonly bool once;

  public ExportAlbumFolders(ExportAlbums albums, string albumCopies)
  {
    this.albums = albums;
    once = albumCopies switch
    {
      ExportSettings.EachAlbum => false,
      ExportSettings.Once => true,
      _ => throw new ArgumentException($"'{albumCopies}' is no choice of album copies.", nameof(albumCopies)),
    };
  }

  public ExportAlbums Albums => albums;

  public IReadOnlyList<string> FoldersOf(int ordinal, string minnexItemFolder)
  {
    if (!albums.AlbumsOf.TryGetValue(ordinal, out var positions))
    {
      return Root;
    }

    return once ? new[] { albums.Albums[positions[0]].Path } : positions.Select(position => albums.Albums[position].Path).ToArray();
  }

  public IReadOnlyList<int> AlbumPositionsOf(int ordinal) =>
      albums.AlbumsOf.TryGetValue(ordinal, out var positions) ? positions : Array.Empty<int>();

  public IReadOnlyList<ExportAlbumName> SidecarAlbumsOf(int ordinal) =>
      once && albums.AlbumsOf.TryGetValue(ordinal, out var positions)
          ? positions.Select(position => new ExportAlbumName(albums.Albums[position].Name, albums.Albums[position].FolderNames)).ToArray()
          : Array.Empty<ExportAlbumName>();
}

/// <summary>
/// The template layout (FR-32-001, FR-32-002, FR-32-015): each photo's folder and base file name are rendered from
/// parsed templates over its stored values. Per-batch values are stored in an <see cref="AsyncLocal{T}"/> so concurrent
/// preview reads sharing one instance never race.
/// </summary>
internal sealed class ExportTemplateFolders : IExportFolders
{
  private static readonly string[] Root = { string.Empty };
  private static readonly IReadOnlyDictionary<string, string> EmptyValues = new Dictionary<string, string>(StringComparer.Ordinal);

  private readonly ExportTemplate folders;
  private readonly ExportTemplate fileName;
  private readonly ExportTemplateAlbums? albums;
  private readonly ExportTemplateCounters? counters;
  private readonly IReadOnlySet<string> used;
  private readonly AsyncLocal<IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>>?> batchValues = new();

  public ExportTemplateFolders(ExportTemplate folders, ExportTemplate fileName, ExportTemplateAlbums? albums = null, ExportTemplateCounters? counters = null)
  {
    this.folders = folders;
    this.fileName = fileName;
    this.albums = albums;
    this.counters = counters;
    used = ExportTemplateValues.Used(folders, fileName);
  }

  public void Prepare(SqliteConnection connection, IReadOnlyList<int> ordinals) =>
      batchValues.Value = ExportTemplateValues.Read(connection, ordinals, used, albums, counters);

  public void ClearPrepared() => batchValues.Value = null;

  public IReadOnlyList<string> FoldersOf(int ordinal, string minnexItemFolder) =>
      ResolveFolders(ordinal, minnexItemFolder).Folders;

  public ExportResolvedFolders ResolveFolders(int ordinal, string minnexItemFolder)
  {
    var rendered = folders.RenderFolder(ValuesOf(ordinal));
    return rendered.Path.Length == 0
        ? new ExportResolvedFolders(Root, rendered.FallbackToRoot, rendered.Shortened)
        : new ExportResolvedFolders(new[] { rendered.Path }, false, rendered.Shortened);
  }

  public string BaseNameOf(int ordinal, string minnexItemFileName) =>
      ResolveBaseName(ordinal, minnexItemFileName).BaseName;

  public ExportResolvedBaseName ResolveBaseName(int ordinal, string minnexItemFileName)
  {
    var rendered = fileName.RenderFileName(ValuesOf(ordinal));
    if (rendered.BaseName.Length > 0)
    {
      return new ExportResolvedBaseName(rendered.BaseName, FallbackName: false, Shortened: rendered.Shortened);
    }

    var fallback = ExportTemplate.SanitizeFileBaseName(minnexItemFileName, out var fallbackShortened);
    if (fallback.Length == 0)
    {
      fallback = ExportTemplate.FallbackFileBaseName;
    }

    return new ExportResolvedBaseName(fallback, FallbackName: true, Shortened: fallbackShortened);
  }

  public IReadOnlyList<int> AlbumPositionsOf(int ordinal) => Array.Empty<int>();

  public IReadOnlyList<ExportAlbumName> SidecarAlbumsOf(int ordinal) => Array.Empty<ExportAlbumName>();

  private IReadOnlyDictionary<string, string> ValuesOf(int ordinal) =>
      batchValues.Value is { } values && values.TryGetValue(ordinal, out var map) ? map : EmptyValues;
}

/// <summary>A ready photo an export leaves out: the file copy it shows, its name and size, and the photo's folder.</summary>
internal sealed record ExportLeftOut(string FileCopyId, string Name, long Bytes, string Folder);

/// <summary>An album that holds a photo, as the sidecar of a photo written once records it.</summary>
/// <param name="Name">The stored name of the album (<c>albums.name</c>).</param>
/// <param name="Folders">The stored names of the album folders above it, outermost first.</param>
internal sealed record ExportAlbumName(string Name, IReadOnlyList<string> Folders)
{
  /// <summary>The albums as <c>export_files.albums</c> stores them; null for none.</summary>
  public static string? Stored(IReadOnlyList<ExportAlbumName> albums) =>
      albums.Count == 0 ? null : JsonSerializer.Serialize(albums.Select(album => new { name = album.Name, folders = album.Folders }));

  /// <summary>The albums <c>export_files.albums</c> stores; empty for NULL.</summary>
  public static IReadOnlyList<ExportAlbumName> Read(string? stored)
  {
    if (stored is null)
    {
      return Array.Empty<ExportAlbumName>();
    }

    using var document = JsonDocument.Parse(stored);
    return document.RootElement.EnumerateArray()
        .Select(album => new ExportAlbumName(
            album.GetProperty("name").GetString()!,
            album.GetProperty("folders").EnumerateArray().Select(folder => folder.GetString()!).ToArray()))
        .ToArray();
  }
}

/// <summary>One file an export writes: a row of <c>export_files</c>. The planner leaves the export id empty.</summary>
/// <param name="Suffixed">
/// Whether the name has a short suffix because a file planned before it has the same name in its folder
/// (<see cref="ExportNames"/>); the planner gives every file the photo's name.
/// </param>
/// <param name="DerivativeId">The id of an edit made in Photos (<c>photo_derivatives.id</c>); null for a file copy.</param>
internal sealed record ExportFileRow(
    string ExportId,
    int ItemIndex,
    int Seq,
    string MinnexItemId,
    string Role,
    string? FileCopyId,
    string RelativeFolder,
    string FileName,
    long Bytes,
    bool Suffixed = false,
    string? DerivativeId = null)
{
  /// <summary>The extension of the sidecar of a written file, after the whole file name.</summary>
  public const string SidecarExtension = ".xmp";

  /// <summary>
  /// The albums of the photo, in the order of the album list, when the export writes it once for all its albums
  /// (<see cref="ExportSettings.Once"/>); empty otherwise. Its sidecar records them.
  /// </summary>
  public IReadOnlyList<ExportAlbumName> Albums { get; init; } = Array.Empty<ExportAlbumName>();

  /// <summary>
  /// Optional precomputed set of pets that receive a <c>Pet</c> region in this export (used by preview target checks
  /// where no rows exist in <c>export_files</c> yet).
  /// </summary>
  public IReadOnlySet<string>? PetsWithRegion { get; init; }

  /// <summary>The name of the sidecar written beside this file: the whole file name and <see cref="SidecarExtension"/>.</summary>
  public string SidecarName => FileName + SidecarExtension;
}

/// <summary>Per-export options for selecting which files of a photo are planned.</summary>
/// <param name="IncludeCompanionRaw">
/// Whether a RAW+JPEG pair exports its companion RAW/processed partner alongside the visual copy. False by default:
/// only the visual copy is exported, while Live Photo still and motion clip pairs always export together.
/// </param>
/// <param name="EditedVersions">
/// Whether stored edited versions of each photo (marked or stated file copies and edits made in Photos) are planned
/// alongside its visual copy.
/// </param>
internal readonly record struct ExportPlanOptions(bool IncludeCompanionRaw = false, bool EditedVersions = false);

/// <summary>
/// The one place with the rules of which files an export writes and where. A photo writes the file of its visual copy,
/// the other half of a Live Photo pair, when <see cref="ExportPlanOptions.IncludeCompanionRaw"/> is enabled the
/// companion half of a RAW+JPEG pair, and when <see cref="ExportPlanOptions.EditedVersions"/> is enabled each stored
/// edited version that is not its visual copy or planned pair. All go to each folder the layout gives the photo
/// (<see cref="IExportFolders"/>) under the photo's file name, each with its own extension, so a photo in several album
/// folders is written as separate files there. The planner chooses no file: it reads the stored visual copy, the stored
/// roles, and the stored edited versions. A file copy the import could not read (its newest revision is damaged) is not
/// written; the export's report lists it (<see cref="DamagedCopy"/>).
/// </summary>
internal static class ExportPlanner
{
  /// <summary>Photos read in one query (the batch of <see cref="ShownFileRules"/>).</summary>
  private const int ItemsPerRead = 2_000;

  public const string VisualRole = "visual";
  public const string PairRole = "pair";
  public const string EditedRole = "edited";

  /// <summary>The pair of a still and its motion clip.</summary>
  public const string LivePair = "live";

  /// <summary>The pair of a RAW file and the camera's JPEG of it.</summary>
  public const string RawJpegPair = "raw_jpeg";

  /// <summary>
  /// The SQL test that the file copy <c>c</c> is one the import could not read: its newest revision is damaged (empty,
  /// cut short, ending in zeros, or a picture that cannot be decoded). The file on disk is that revision.
  /// </summary>
  public const string DamagedCopy = "COALESCE((SELECT r.state = 'damaged' FROM file_copy_revisions AS r WHERE r.file_copy_id = c.id ORDER BY r.seq DESC LIMIT 1), 0) = 1";

  /// <summary>
  /// The photos of the ordinals in their order, numbered from <paramref name="firstItemIndex"/>, each with its files
  /// in the folders of <paramref name="folders"/>. An ordinal without an active photo gives no item and takes no number.
  /// </summary>
  public static IEnumerable<ExportPlannedItem> Plan(
      SqliteConnection connection,
      IReadOnlyList<int> ordinals,
      int firstItemIndex,
      IExportFolders folders,
      CancellationToken cancellationToken,
      ExportPlanOptions options = default)
  {
    var itemIndex = firstItemIndex;
    try
    {
      for (var start = 0; start < ordinals.Count; start += ItemsPerRead)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var batch = ordinals.Skip(start).Take(ItemsPerRead).ToArray();
        folders.Prepare(connection, batch);
        var visuals = ReadVisuals(connection, batch);
        var partners = ReadPartners(connection, visuals, options);
        var edited = options.EditedVersions ? ReadEditedVersions(connection, visuals) : null;
        foreach (var visual in visuals)
        {
          yield return Item(itemIndex++, visual, partners.GetValueOrDefault(visual.MinnexItemId), edited, folders);
        }
      }
    }
    finally
    {
      folders.ClearPrepared();
    }
  }

  /// <summary>The extension of a file copy's name, with its dot and letter case; empty for a name without one. Nokia Lumia <c>.nar</c> containers export as clean JPEG (<c>.jpg</c>).</summary>
  public static string ExtensionOf(string relativePath)
  {
    var name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
    var dot = name.LastIndexOf('.');
    if (dot <= 0)
    {
      return string.Empty;
    }

    var extension = name[dot..];
    return string.Equals(extension, ".nar", StringComparison.OrdinalIgnoreCase) ? ".jpg" : extension;
  }

  /// <summary>
  /// The role of the other half of a pair, or null for a file copy that is no half of one (or a RAW+JPEG pair when
  /// companion RAW export is off).
  /// </summary>
  public static string? PartnerRole(string? captureRole, bool includeCompanionRaw = false) => captureRole switch
  {
    "still" => "motion_clip",
    "motion_clip" => "still",
    "processed_still" when includeCompanionRaw => "raw_source",
    "raw_source" when includeCompanionRaw => "processed_still",
    _ => null,
  };

  private static ExportPlannedItem Item(int itemIndex, Visual visual, FileCopy? partner, EditedBatch? edited, IExportFolders folders)
  {
    if (visual.FileName is null || visual.Folder is null)
    {
      return new ExportPlannedItem(itemIndex, visual.MinnexItemId, false, Array.Empty<ExportFileRow>(), visual.Ordinal);
    }

    var edits = PlannedEditsOf(visual, partner, edited);

    // For each folder in order: the file of the visual copy (slot 0), the other file of its pair (slot 1), then each
    // planned edited version (slots 2 and up). Keeping slot 0 and 1 reserved preserves seq 0 for visual and seq 1 for
    // pair in a single folder, and multiplying by the stride keeps seq unique across multiple folders.
    var resolvedFolders = folders.ResolveFolders(visual.Ordinal, visual.Folder);
    var resolvedName = folders.ResolveBaseName(visual.Ordinal, visual.FileName);
    var places = resolvedFolders.Folders;
    var baseName = resolvedName.BaseName;
    var albums = folders.SidecarAlbumsOf(visual.Ordinal);
    var stride = 2 + edits.Count;
    var files = new List<ExportFileRow>(places.Count * stride);
    for (var place = 0; place < places.Count; place++)
    {
      var baseSeq = place * stride;
      if (!visual.Damaged)
      {
        var name = baseName.Length == 0 ? string.Empty : baseName + ExtensionOf(visual.Copy.RelativePath);
        files.Add(new(string.Empty, itemIndex, baseSeq, visual.MinnexItemId, VisualRole, visual.Copy.Id, places[place], name, visual.Copy.Bytes) { Albums = albums });
      }

      if (partner is not null)
      {
        var name = baseName.Length == 0 ? string.Empty : baseName + ExtensionOf(partner.RelativePath);
        files.Add(new(string.Empty, itemIndex, baseSeq + 1, visual.MinnexItemId, PairRole, partner.Id, places[place], name, partner.Bytes) { Albums = albums });
      }

      for (var at = 0; at < edits.Count; at++)
      {
        var edit = edits[at];
        var name = baseName.Length == 0 ? string.Empty : baseName + ExtensionOf(edit.RelativePath);
        files.Add(new(string.Empty, itemIndex, baseSeq + 2 + at, visual.MinnexItemId, EditedRole, edit.FileCopyId, places[place], name, edit.Bytes, DerivativeId: edit.DerivativeId) { Albums = albums });
      }
    }

    var pair = !visual.Damaged && partner is not null ? PairOf(visual.CaptureRole) : null;
    var leftOut = files.Count == 0
        ? new ExportLeftOut(visual.Copy.Id, visual.Copy.RelativePath[(visual.Copy.RelativePath.LastIndexOf('/') + 1)..], visual.Copy.Bytes, visual.Folder)
        : null;
    return new ExportPlannedItem(
        itemIndex,
        visual.MinnexItemId,
        true,
        files,
        visual.Ordinal,
        pair,
        leftOut,
        baseName,
        FallbackName: resolvedName.FallbackName,
        FallbackFolder: resolvedFolders.FallbackFolder,
        Shortened: resolvedName.Shortened || resolvedFolders.Shortened)
    {
      AlbumPositions = folders.AlbumPositionsOf(visual.Ordinal),
    };
  }

  private static List<PlannedEdit> PlannedEditsOf(Visual visual, FileCopy? partner, EditedBatch? edited)
  {
    var planned = new List<PlannedEdit>();
    if (edited is null || !edited.ByItem.TryGetValue(visual.MinnexItemId, out var versions))
    {
      return planned;
    }

    foreach (var version in versions)
    {
      if (version.Kind == EditedVersions.FileCopyKind && version.FileCopyId is { } copyId)
      {
        if (copyId == visual.Copy.Id || (partner is not null && copyId == partner.Id))
        {
          continue;
        }

        if (edited.Copies.TryGetValue(copyId, out var copy) && !copy.Damaged)
        {
          planned.Add(new PlannedEdit(copyId, null, copy.RelativePath, copy.Bytes));
        }
      }
      else if (version.Kind == EditedVersions.DerivativeKind && version.DerivativeId is { } derivativeId)
      {
        if (edited.Derivatives.TryGetValue(derivativeId, out var derivative))
        {
          planned.Add(new PlannedEdit(null, derivativeId, derivative.FilePath, derivative.Bytes));
        }
      }
    }

    return planned;
  }

  /// <summary>
  /// Reads the stored edited versions of the ready photos of a batch, plus the file copy and derivative rows they name,
  /// in one round of batched queries.
  /// </summary>
  private static EditedBatch ReadEditedVersions(SqliteConnection connection, IReadOnlyList<Visual> visuals)
  {
    var readyIds = visuals
        .Where(visual => visual.FileName is not null && visual.Folder is not null)
        .Select(visual => visual.MinnexItemId)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    var byItem = EditedVersions.Of(connection, readyIds);
    var copies = new Dictionary<string, EditedCopy>(StringComparer.Ordinal);
    var derivatives = new Dictionary<string, EditedDerivative>(StringComparer.Ordinal);
    if (byItem.Count == 0)
    {
      return new EditedBatch(byItem, copies, derivatives);
    }

    var copyIds = byItem.Values
        .SelectMany(list => list)
        .Where(version => version.Kind == EditedVersions.FileCopyKind && version.FileCopyId is not null)
        .Select(version => version.FileCopyId!)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    if (copyIds.Length > 0)
    {
      using var command = connection.CreateCommand();
      command.CommandText = $"""
          SELECT c.id, c.relative_path, c.size, {DamagedCopy}
          FROM json_each($ids) AS wanted
          JOIN file_copies AS c ON c.id = wanted.value;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(copyIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        copies[reader.GetString(0)] = new EditedCopy(reader.GetString(1), reader.GetInt64(2), reader.GetBoolean(3));
      }
    }

    var derivativeIds = byItem.Values
        .SelectMany(list => list)
        .Where(version => version.Kind == EditedVersions.DerivativeKind && version.DerivativeId is not null)
        .Select(version => version.DerivativeId!)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    if (derivativeIds.Length > 0)
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT d.id, d.file_path, COALESCE(d.bytes, 0)
          FROM json_each($ids) AS wanted
          JOIN photo_derivatives AS d ON d.id = wanted.value AND d.state = 'active' AND d.kind = 'edit' AND d.file_path IS NOT NULL;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(derivativeIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        derivatives[reader.GetString(0)] = new EditedDerivative(reader.GetString(1), reader.GetInt64(2));
      }
    }

    return new EditedBatch(byItem, copies, derivatives);
  }

  /// <summary>The kind of pair of a visual copy with this capture role whose partner is written too.</summary>
  private static string? PairOf(string? captureRole) => captureRole switch
  {
    "still" or "motion_clip" => LivePair,
    "processed_still" or "raw_source" => RawJpegPair,
    _ => null,
  };

  /// <summary>The active photos of the ordinals, in the order of the ordinals, each with its visual copy.</summary>
  private static List<Visual> ReadVisuals(SqliteConnection connection, IReadOnlyList<int> ordinals)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.id, m.file_name, m.folder, m.canonical_file_copy_id, c.relative_path, c.size, c.capture_role, m.ordinal, {DamagedCopy}
        FROM json_each($ordinals) AS wanted
        JOIN minnex_items AS m ON m.ordinal = wanted.value AND m.state = 'active'
        LEFT JOIN file_copies AS c ON c.id = m.canonical_file_copy_id
        ORDER BY wanted.key;
        """;
    command.Parameters.AddWithValue("$ordinals", JsonSerializer.Serialize(ordinals));
    var visuals = new List<Visual>(ordinals.Count);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var minnexItemId = reader.GetString(0);
      if (reader.IsDBNull(4))
      {
        throw new InvalidOperationException($"The visual copy of photo '{minnexItemId}' is not in the library.");
      }

      visuals.Add(new Visual(
          minnexItemId,
          reader.IsDBNull(1) ? null : reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetString(2),
          new FileCopy(reader.GetString(3), reader.GetString(4), reader.GetInt64(5)),
          reader.IsDBNull(6) ? null : reader.GetString(6),
          reader.GetInt32(7),
          reader.GetBoolean(8)));
    }

    return visuals;
  }

  /// <summary>
  /// The other half of each visual copy that is half of a pair: the first present file copy of the photo with the
  /// partner role that the import could read, one the user did not set aside before one they did, then the one seen first.
  /// </summary>
  private static Dictionary<string, FileCopy> ReadPartners(SqliteConnection connection, IReadOnlyList<Visual> visuals, ExportPlanOptions options)
  {
    var wanted = visuals
        .Where(visual => visual.FileName is not null && visual.Folder is not null && PartnerRole(visual.CaptureRole, options.IncludeCompanionRaw) is not null)
        .Select(visual => new[] { visual.MinnexItemId, PartnerRole(visual.CaptureRole, options.IncludeCompanionRaw)! })
        .ToArray();
    var partners = new Dictionary<string, FileCopy>(StringComparer.Ordinal);
    if (wanted.Length == 0)
    {
      return partners;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT minnex_item_id, id, relative_path, size FROM (
            SELECT c.minnex_item_id, c.id, c.relative_path, c.size,
                   ROW_NUMBER() OVER (PARTITION BY c.minnex_item_id ORDER BY COALESCE(intent.set_aside, 0), c.first_seen_at, c.id) AS position
            FROM json_each($wanted) AS pair
            JOIN file_copies AS c ON c.minnex_item_id = json_extract(pair.value, '$[0]') AND c.capture_role = json_extract(pair.value, '$[1]') AND c.state = 'present'
            LEFT JOIN file_copy_intent AS intent ON intent.file_copy_id = c.id
            WHERE NOT {DamagedCopy})
        WHERE position = 1;
        """;
    command.Parameters.AddWithValue("$wanted", JsonSerializer.Serialize(wanted));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      partners[reader.GetString(0)] = new FileCopy(reader.GetString(1), reader.GetString(2), reader.GetInt64(3));
    }

    return partners;
  }

  private sealed record FileCopy(string Id, string RelativePath, long Bytes);

  private sealed record EditedCopy(string RelativePath, long Bytes, bool Damaged);

  private sealed record EditedDerivative(string FilePath, long Bytes);

  private sealed record PlannedEdit(string? FileCopyId, string? DerivativeId, string RelativePath, long Bytes);

  private sealed record EditedBatch(
      IReadOnlyDictionary<string, IReadOnlyList<EditedVersion>> ByItem,
      Dictionary<string, EditedCopy> Copies,
      Dictionary<string, EditedDerivative> Derivatives);

  /// <param name="Damaged">Whether the import could not read the visual copy: it is not written.</param>
  private sealed record Visual(string MinnexItemId, string? FileName, string? Folder, FileCopy Copy, string? CaptureRole, int Ordinal, bool Damaged);
}
