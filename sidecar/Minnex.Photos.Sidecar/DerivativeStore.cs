using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>The facts of a derivative's file, made before the command that records it, with the frame its recipe is drawn on.</summary>
internal sealed record RenderedDerivative(string Id, string MinnexItemId, string File, int Width, int Height, string Format, long Bytes, string Sha256, EditFrame Frame);

/// <summary>What a command that renders a derivative needs: the file made before the write turn, and the file taken away when the command fails.</summary>
internal interface IDerivativeRenderer
{
  /// <summary>
  /// Renders the recipe on the original of the minnex item into a new file of the derivatives folder: on the frame of the
  /// version <paramref name="from"/> when the edit is of a version (edited again), else on the photo as it shows now.
  /// </summary>
  /// <exception cref="DerivativeException">The photo is not shown, the version is not one of it, or the original cannot be read, decoded or edited.</exception>
  RenderedDerivative Render(string minnexItemId, EditRecipe recipe, string? from = null, CancellationToken cancellationToken = default);

  /// <summary>Deletes the file of a derivative no row names.</summary>
  void Discard(RenderedDerivative rendered);
}

/// <summary>
/// The picture Studio is given for a photo: the photo (resolved to its id), the bytes and their media type, in pixels,
/// and the frame it was drawn on (the file, its orientation and the user's quarter turns; none for a version that keeps none).
/// </summary>
internal sealed record StudioInput(string ItemId, byte[] Bytes, string MediaType, int Width, int Height, EditFrame? Frame);

/// <summary>The photo and, when known, the size of the picture Studio would be given.</summary>
internal sealed record StudioSize(string ItemId, int? Width, int? Height);

/// <summary>A result of Studio kept in the derivatives folder, not yet named by a version's row.</summary>
internal sealed record HeldPicture(string Id, string MinnexItemId, string File, int Width, int Height, string Format, long Bytes, string Sha256);

/// <summary>A result of Studio on its way into the derivatives folder: the id and file it will have, and the staged file it is written to.</summary>
internal sealed record StagedResult(string Id, string MinnexItemId, string File, string Format, string Staged);

/// <summary>One derivative as the app shows it.</summary>
internal sealed record DerivativeRow(
    string Id,
    string MinnexItemId,
    string Kind,
    JsonNode Recipe,
    JsonNode? Source,
    bool Generated,
    string File,
    int Width,
    int Height,
    string Format,
    long Bytes,
    string Sha256,
    string CreatedAt)
{
  public JsonObject ToJson() => new()
  {
    ["id"] = Id,
    ["minnexItemId"] = MinnexItemId,
    ["kind"] = Kind,
    ["recipe"] = Recipe.DeepClone(),
    ["source"] = Source?.DeepClone(),
    ["generated"] = Generated,
    // Photos has not looked at a generated picture (its check comes with W2.46a); the app says so wherever it shows one.
    ["check"] = Generated ? "not_checked" : null,
    ["label"] = Generated ? Studio.StudioTools.NotCheckedLabel : null,
    ["width"] = Width,
    ["height"] = Height,
    ["format"] = Format,
    ["bytes"] = Bytes,
    ["createdAt"] = CreatedAt,
    ["version"] = Sha256[..16],
  };
}

/// <summary>
/// The derivatives of a library: pictures made from a photo's original by an edit of Photos (crop, rotate, exposure) or,
/// by Studio (generated, and not checked by Photos), each with the recipe that made it. A derivative is a version of its photo: it is not a photo of the
/// library, is in no count or grid, and is shown wherever its photo is shown and nowhere else (<see cref="ShownItems"/>:
/// a photo that is veiled, hidden through a person or a pet, or left out has no derivative to see either). The original
/// never changes. The files are in the library's derivatives folder (<see cref="LibraryFiles.Derivatives"/>),
/// <c>&lt;photo id&gt;/&lt;derivative id&gt;.&lt;ext&gt;</c>, with a preview beside each; the rows are written by the intent
/// service (<see cref="IntentDerivativeCommands"/>), each with the recipe and the frame it was drawn on. A file that is
/// gone is made again from the recipe on that frame when it is asked for.
/// </summary>
internal sealed class DerivativeStore : IDerivativeRenderer
{
  public const string Table = "photo_derivatives";
  public const string EditKind = "edit";
  public const string StudioKind = "studio";

  /// <summary>The code of a version that is not one of the photo an edit is of.</summary>
  public const string VersionNotFound = "derivative_not_found";

  /// <summary>The code of an edit asked of a version Studio made: such a version is not edited again, nor replaced by an edit.</summary>
  public const string GeneratedVersion = "generated_version";

  public const string GeneratedNotEdited = "A version Studio made is not edited again. Edit the original, or a version Photos made.";

  /// <summary>The code of a photo Photos does not send to Studio: it is not drawn as it is.</summary>
  public const string NotSent = "not_sent";

  public const string NotSentMessage = "Photos does not send a blurred photo, or one that waits for you to look at it, to Minnex Studio.";

  /// <summary>The longest side of a derivative's preview.</summary>
  public const int ThumbnailEdge = 512;

  /// <summary>How long the file of a removed derivative stays, so that an undo finds it: removed, an undone save, or a file no row names yet.</summary>
  public static readonly TimeSpan Grace = TimeSpan.FromHours(24);

  /// <summary>What the app says when a version's file cannot be written; the cause and the path are in the log.</summary>
  public const string UnwritableMessage = "The edited version could not be saved in the library folder.";

  /// <summary>The most files one sweep takes away; the next sweep goes on.</summary>
  public const int MostSweptFiles = 5_000;

  /// <summary>How long a file no row names is left, for the command that is about to record it.</summary>
  private static readonly TimeSpan Unrecorded = TimeSpan.FromMinutes(10);

  /// <summary>A file this engine makes in the derivatives folder: a picture or its preview, or one being written; <c>file</c> is the picture or preview it is.</summary>
  private static readonly Regex EngineFile = new(@"^(?<file>[A-Za-z0-9_-]{1,120}/derivative_[0-9a-f]{32}(\.thumb\.jpg|\.jpg|\.png|\.mp4|\.webm))(?<staged>\.[0-9a-f]{32}\.staged)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  private static readonly Regex Safe = new("^[A-Za-z0-9_-]{1,120}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  public static LibrarySchemaPart SchemaPart { get; } = new("derivatives", new[]
  {
    $"""
    -- Pictures made from a photo's original: an edit of Photos or a result of Studio, with the recipe that made it.
    CREATE TABLE IF NOT EXISTS {Table} (
            id TEXT PRIMARY KEY,
            minnex_item_id TEXT,
            kind TEXT CHECK (kind IS NULL OR kind IN ('edit', 'studio')),
            recipe TEXT CHECK (recipe IS NULL OR json_valid(recipe)),
            source TEXT CHECK (source IS NULL OR json_valid(source)),
            generated INTEGER CHECK (generated IS NULL OR generated IN (0, 1)),
            file_path TEXT,
            width INTEGER,
            height INTEGER,
            format TEXT,
            bytes INTEGER,
            sha256 TEXT,
            state TEXT CHECK (state IS NULL OR state IN ('active', 'deleted')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    $"CREATE INDEX IF NOT EXISTS idx_photo_derivatives_item ON {Table}(minnex_item_id);",
  });

  private readonly string databasePath;
  private readonly DerivativeEditor editor;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly SemaphoreSlim restoring = new(1, 1);

  public DerivativeStore(string databasePath, DerivativeEditor editor, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(editor);
    this.databasePath = databasePath;
    this.editor = editor;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  /// <summary>The derivatives folder of this library.</summary>
  public string Folder => LibraryFiles.Derivatives(databasePath);

  public DerivativeEditor Editor => editor;

  // ---------- rendering ----------
  public RenderedDerivative Render(string minnexItemId, EditRecipe recipe, string? from = null, CancellationToken cancellationToken = default)
  {
    var (itemId, source) = ShownSource(minnexItemId, from);
    var picture = editor.Render(source, recipe, cancellationToken);
    var id = $"derivative_{Guid.CreateVersion7():N}";
    var file = $"{itemId}/{id}.{picture.Extension}";
    Write(file, picture.Bytes);
    try
    {
      var thumbBytes = IsVideo(picture.Format)
          ? VideoThumbnail(FullPath(file)!, cancellationToken)
          : Thumbnail(picture.Bytes);
      Write(ThumbnailOf(file), thumbBytes);
    }
    catch
    {
      Delete(file);
      throw;
    }

    return new RenderedDerivative(id, itemId, file, picture.Width, picture.Height, picture.Format, picture.Bytes.LongLength, picture.Sha256, source.Frame);
  }

  public void Discard(RenderedDerivative rendered) => Delete(rendered.File);

  /// <summary>The preview of an edit for the editor, on the frame of the version <paramref name="from"/> when one is edited again.</summary>
  /// <exception cref="DerivativeException">The photo is not shown, the version is not one of it, or the original cannot be read or edited.</exception>
  public Task<EditedPicture> PreviewAsync(string minnexItemId, EditRecipe recipe, string? from, CancellationToken cancellationToken)
  {
    var (_, source) = ShownSource(minnexItemId, from);
    return editor.PreviewAsync(source, recipe, cancellationToken);
  }

  /// <summary>
  /// Why the photo cannot be edited (a video, a picture of several frames or pages), or null when it can or when that is
  /// not known now (its original is missing: the editor says so when it is opened).
  /// </summary>
  public string? NotEditableReason(string minnexItemId)
  {
    try
    {
      editor.FindSource(minnexItemId);
      return null;
    }
    catch (DerivativeException ex) when (ex.Code == DerivativeEditor.NotEditable)
    {
      return ex.Message;
    }
    catch (DerivativeException)
    {
      return null;
    }
  }

  /// <summary>
  /// The original of a photo that is shown, as an edit reads it, in the frame of the version <paramref name="from"/> when
  /// one is given: a photo that is veiled, hidden or left out is not edited, as it is not shown. An edit of Photos never
  /// starts from a version Studio made (<paramref name="studioBase"/> false): what Studio made is no recipe on the original.
  /// </summary>
  private (string ItemId, EditSource Source) ShownSource(string minnexItemId, string? from, bool studioBase = false)
  {
    string? itemId;
    EditFrame? frame = null;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      itemId = MinnexItems.ResolveId(connection, minnexItemId);
      if (itemId is null || !Safe.IsMatch(itemId) || !ShownItems.Of(connection, new[] { itemId }).Contains(itemId))
      {
        throw new DerivativeException("minnex_item_not_found", $"No minnex item '{minnexItemId}' exists.");
      }

      if (from is not null)
      {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT source, kind FROM {Table} WHERE id = $id AND minnex_item_id = $item AND state = 'active';";
        command.Parameters.AddWithValue("$id", from);
        command.Parameters.AddWithValue("$item", itemId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
          throw new DerivativeException(VersionNotFound, "That edited version is not one of this photo.");
        }

        if (!studioBase && !reader.IsDBNull(1) && reader.GetString(1) == StudioKind)
        {
          throw new DerivativeException(GeneratedVersion, GeneratedNotEdited);
        }

        frame = reader.IsDBNull(0) ? null : EditFrame.Parse(JsonNode.Parse(reader.GetString(0)));
      }
    }

    var source = editor.FindSource(itemId) ?? throw new DerivativeException("minnex_item_not_found", $"No minnex item '{minnexItemId}' exists.");
    return (itemId, source.On(frame));
  }


  // ---------- reading ----------
  /// <summary>The active derivatives of a minnex item, newest first; none when the photo is not shown (veiled, hidden through a person or a pet, left out, or gone).</summary>
  public IReadOnlyList<DerivativeRow> ListOf(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (MinnexItems.ResolveId(connection, minnexItemId) is not { } itemId)
    {
      return Array.Empty<DerivativeRow>();
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"{Select} WHERE d.minnex_item_id = $item AND d.state = 'active' AND {ShownItems.Where("d.minnex_item_id")} ORDER BY d.created_at DESC, d.id DESC;";
    command.Parameters.AddWithValue("$item", itemId);
    return Read(command);
  }

  /// <summary>Whether the photo is one the library shows: the rule its versions and their previews follow.</summary>
  public bool IsShown(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return MinnexItems.ResolveId(connection, minnexItemId) is { } itemId && ShownItems.Of(connection, new[] { itemId }).Contains(itemId);
  }

  /// <summary>
  /// Whether the photo is shown as it is (<see cref="ShownItems.Clear"/>): shown, not blurred and not waiting for the
  /// user to look at it. Only such a photo is sent to Studio; a reveal in the app is for the eyes only.
  /// </summary>
  public bool IsClear(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (MinnexItems.ResolveId(connection, minnexItemId) is not { } itemId)
    {
      return false;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT {ShownItems.Clear("$item")};";
    command.Parameters.AddWithValue("$item", itemId);
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
  }

  /// <summary>An active derivative, when its photo is shown.</summary>
  public DerivativeRow? Find(string derivativeId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"{Select} WHERE d.id = $id AND d.state = 'active' AND {ShownItems.Where("d.minnex_item_id")};";
    command.Parameters.AddWithValue("$id", derivativeId);
    return Read(command).FirstOrDefault();
  }

  /// <summary>The picture of an edit made in Photos for an export, made again from its recipe when its file is gone.</summary>
  public async Task<string?> ExportFileAsync(string derivativeId, CancellationToken cancellationToken)
  {
    DerivativeRow? row;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"{Select} WHERE d.id = $id AND d.state = 'active' AND d.kind = '{EditKind}';";
      command.Parameters.AddWithValue("$id", derivativeId);
      row = Read(command).FirstOrDefault();
    }

    return row is null ? null : await PictureFileAsync(row, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Read-only lookup of an active edit made in Photos for export preview inspection and target comparison without
  /// writing to disk.
  /// </summary>
  public (bool Found, string? FilePath, bool Exists) FindExportFile(string derivativeId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT d.file_path FROM {Table} AS d WHERE d.id = $id AND d.state = 'active' AND d.kind = '{EditKind}';";
    command.Parameters.AddWithValue("$id", derivativeId);
    if (command.ExecuteScalar() is not string storedPath)
    {
      return (false, null, false);
    }

    var fullPath = FullPath(storedPath);
    return fullPath is null ? (true, null, false) : (true, fullPath, System.IO.File.Exists(fullPath));
  }

  /// <summary>
  /// The path of a derivative's picture, made again when the file is gone: from its recipe, on the frame it was made on,
  /// so that it is the picture it was after the photo is turned.
  /// </summary>
  public async Task<string?> PictureFileAsync(DerivativeRow row, CancellationToken cancellationToken)
  {
    var path = FullPath(row.File);
    if (path is null)
    {
      return null;
    }

    if (System.IO.File.Exists(path))
    {
      return path;
    }

    if (row.Kind == StudioKind)
    {
      // What Studio made cannot be made again from a recipe: its file is the only copy.
      return null;
    }

    await restoring.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (!System.IO.File.Exists(path))
      {
        var recipe = EditRecipe.Parse(JsonSerializer.SerializeToElement(row.Recipe), "recipe");
        var source = editor.FindSource(row.MinnexItemId);
        if (source is null)
        {
          return null;
        }

        var picture = await editor.RenderAsync(source.On(EditFrame.Parse(row.Source)), recipe, cancellationToken).ConfigureAwait(false);
        Write(row.File, picture.Bytes);
      }
    }
    finally
    {
      restoring.Release();
    }

    return path;
  }

  /// <summary>The path of a derivative's preview, made from its picture when it is gone.</summary>
  public async Task<string?> ThumbnailFileAsync(DerivativeRow row, CancellationToken cancellationToken)
  {
    var picture = await PictureFileAsync(row, cancellationToken).ConfigureAwait(false);
    var thumbnail = FullPath(ThumbnailOf(row.File));
    if (picture is null || thumbnail is null)
    {
      return null;
    }

    if (!System.IO.File.Exists(thumbnail))
    {
      var thumbBytes = IsVideo(row.Format)
          ? VideoThumbnail(picture, cancellationToken)
          : Thumbnail(System.IO.File.ReadAllBytes(picture));
      Write(ThumbnailOf(row.File), thumbBytes);
    }

    return thumbnail;
  }

  /// <summary>The path of a derivative's picture or preview as it is now, made again by nobody: null when the file is gone.</summary>
  public string? ExistingFile(DerivativeRow row, bool thumbnail) =>
      FullPath(thumbnail ? ThumbnailOf(row.File) : row.File) is { } path && System.IO.File.Exists(path) ? path : null;

  // ---------- Studio ----------
  /// <summary>
  /// The picture Studio is given for a photo: the photo as it shows now, at its full size and upright (a RAW or HEIC file
  /// is a JPEG or PNG), or the picture of the version <paramref name="from"/> (a version Photos made or one of Studio's)
  /// when a version is the base; with its colour profile and no other metadata, so no place, camera or note leaves
  /// Photos (<see cref="DerivativeEditor.RenderForStudioAsync"/>). Only a photo shown as it is goes
  /// (<see cref="IsClear"/>): one that is blurred or waits for a look does not, whatever the app shows.
  /// </summary>
  /// <exception cref="DerivativeException">The photo is not shown, or not as it is, the version is not one of it or is a video, or the original cannot be read or decoded.</exception>
  public async Task<StudioInput> StudioInputAsync(string minnexItemId, string? from, CancellationToken cancellationToken)
  {
    var (itemId, source) = SendableSource(minnexItemId, from);
    if (from is null)
    {
      var picture = await editor.RenderForStudioAsync(source, cancellationToken).ConfigureAwait(false);
      return new StudioInput(itemId, picture.Bytes, picture.ContentType, picture.Width, picture.Height, source.Frame);
    }

    var row = Find(from) ?? throw new DerivativeException(VersionNotFound, "That edited version is not one of this photo.");
    if (IsVideo(row.Format))
    {
      throw new DerivativeException(DerivativeEditor.NotEditable, "A video cannot be the picture a tool starts from.");
    }

    var path = await PictureFileAsync(row, cancellationToken).ConfigureAwait(false)
        ?? throw new DerivativeException("derivative_file_missing", "The picture of this edited version cannot be made now.");
    var version = await Task.Run(() => DerivativeEditor.ForStudio(path, row.Format, cancellationToken), cancellationToken).ConfigureAwait(false);
    return new StudioInput(itemId, version.Bytes, version.ContentType, version.Width, version.Height, EditFrame.Parse(row.Source));
  }

  /// <summary>The photo (resolved to its id) and the size in pixels of the picture <see cref="StudioInputAsync"/> would make, when it is known without making it.</summary>
  /// <exception cref="DerivativeException">The photo is not shown, or not as it is, the version is not one of it, or the original cannot be read.</exception>
  public StudioSize StudioInputSize(string minnexItemId, string? from)
  {
    var (itemId, source) = SendableSource(minnexItemId, from);
    if (from is not null)
    {
      return Find(from) is { } row
          ? IsVideo(row.Format) ? throw new DerivativeException(DerivativeEditor.NotEditable, "A video cannot be the picture a tool starts from.") : new StudioSize(itemId, row.Width, row.Height)
          : new StudioSize(itemId, null, null);
    }

    return source.Width is { } width && source.Height is { } height
        ? (source.QuarterTurns % 2 == 1 ? new StudioSize(itemId, height, width) : new StudioSize(itemId, width, height))
        : new StudioSize(itemId, null, null);
  }

  /// <summary>The source of a photo Studio may be given: shown, and shown as it is; a version of Studio may be the base.</summary>
  private (string ItemId, EditSource Source) SendableSource(string minnexItemId, string? from)
  {
    var found = ShownSource(minnexItemId, from, studioBase: true);
    return IsClear(found.ItemId) ? found : throw new DerivativeException(NotSent, NotSentMessage);
  }

  /// <summary>
  /// A place in the derivatives folder for a result of Studio, under the id its version will have: the result is written
  /// to the staged file as it arrives (<see cref="Studio.StudioApi.DownloadToAsync"/>), and becomes the file only when it
  /// is whole and checked (<see cref="HoldStudioResult"/>). A staged file that is left is swept like any staged write.
  /// </summary>
  /// <exception cref="DerivativeException">The folder cannot be written.</exception>
  public StagedResult StageStudioResult(string itemId, string format)
  {
    if (!Safe.IsMatch(itemId))
    {
      throw new DerivativeException("minnex_item_not_found", $"No minnex item '{itemId}' exists.");
    }

    var id = $"derivative_{Guid.CreateVersion7():N}";
    var file = $"{itemId}/{id}.{Extension(format)}";
    var path = FullPath(file) ?? throw new DerivativeException("invalid_derivative_path", "The derivative has no place in the derivatives folder.");
    try
    {
      Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine($"The derivatives folder '{path}' cannot be written: {ex.Message}");
      throw new DerivativeException("unwritable_derivatives", UnwritableMessage);
    }

    return new StagedResult(id, itemId, file, format, $"{path}.{Guid.NewGuid():N}.staged");
  }

  /// <summary>
  /// Keeps a result of Studio that arrived whole in its staged file (<see cref="StageStudioResult"/>) as a file of the
  /// derivatives folder, with its preview (a video's is the poster, a picture of the photo it was made from). No row
  /// names it until a command records it, and the sweep leaves it while the job that holds it names it
  /// (<see cref="Studio.StudioJobStore.HeldFiles"/>). The picture is read from the file, never all at once into memory.
  /// </summary>
  /// <remarks>For a video, <paramref name="width"/> and <paramref name="height"/> are what Studio said; a picture is measured.</remarks>
  /// <exception cref="DerivativeException">The picture cannot be decoded (<c>decode_failure</c>), or the folder cannot be written (<c>unwritable_derivatives</c>).</exception>
  public HeldPicture HoldStudioResult(StagedResult staged, long bytes, string sha256, int width, int height, byte[]? poster)
  {
    var path = FullPath(staged.File) ?? throw new DerivativeException("invalid_derivative_path", "The derivative has no place in the derivatives folder.");
    try
    {
      byte[] preview;
      if (IsVideo(staged.Format))
      {
        preview = Thumbnail(poster ?? throw new DerivativeException("decode_failure", "The video has no picture to show."));
      }
      else
      {
        // A picture's size is its own, not what the sender said.
        using (var header = LibvipsRuntime.Open(staged.Staged, Enums.Access.Sequential))
        {
          (width, height) = (header.Width, header.Height);
        }

        preview = ThumbnailFromFile(staged.Staged);
      }

      Write(ThumbnailOf(staged.File), preview);
      try
      {
        System.IO.File.Move(staged.Staged, path, overwrite: true);
      }
      catch
      {
        Delete(ThumbnailOf(staged.File));
        throw;
      }
    }
    catch (VipsException ex)
    {
      Console.Error.WriteLine($"A result of Studio could not be decoded: {ex.Message}");
      throw new DerivativeException("decode_failure", "The result of Minnex Studio is not a picture Photos can show.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine($"A result of Studio could not be kept at '{path}': {ex.Message}");
      throw new DerivativeException("unwritable_derivatives", UnwritableMessage);
    }
    finally
    {
      DiscardStaged(staged);
    }

    return new HeldPicture(staged.Id, staged.MinnexItemId, staged.File, width, height, staged.Format, bytes, sha256);
  }

  /// <summary>Takes a staged result away: it did not arrive whole, or it was kept already.</summary>
  public static void DiscardStaged(StagedResult staged)
  {
    try
    {
      System.IO.File.Delete(staged.Staged);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      // A staged file that stays is swept.
    }
  }

  /// <summary>The path of a held result's file, or null when it is gone.</summary>
  public string? HeldFile(string file) => FullPath(file) is { } path && System.IO.File.Exists(path) ? path : null;

  /// <summary>Takes a held result away: it was discarded, or its job ended without it.</summary>
  public void DiscardHeld(string file) => Delete(file);

  /// <summary>Whether a format is a video: Studio's animation, not a picture.</summary>
  public static bool IsVideo(string format) => format is "mp4" or "webm";

  private static string Extension(string format) => format switch
  {
    "png" => "png",
    "mp4" => "mp4",
    "webm" => "webm",
    _ => "jpg",
  };

  // ---------- files ----------
  /// <summary>
  /// Takes away the files nothing needs: those of derivatives removed (or whose save was undone) a day ago and more (a
  /// version of Studio's is kept while its row is there, as it cannot be made again), and
  /// those no row names that are older than the time a command takes to record one, at most
  /// <see cref="MostSweptFiles"/> in one pass. Only the files this engine makes are touched (<c>&lt;photo
  /// id&gt;/derivative_&lt;id&gt;</c> pictures, their previews and their staged writes): anything else in the folder
  /// stays, and so does a photo's folder that was made a moment ago. Returns how many files went.
  /// </summary>
  public int Sweep()
  {
    var root = Folder;
    if (!Directory.Exists(root))
    {
      return 0;
    }

    var keep = new HashSet<string>(HostPaths.Comparer);
    var now = utcNow();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"SELECT file_path, state, updated_at, kind FROM {Table} WHERE file_path IS NOT NULL;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var active = !reader.IsDBNull(1) && reader.GetString(1) == "active";
        var recent = DateTimeOffset.TryParse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var changed) && now - changed < Grace;
        // What Studio made cannot be made again: its file stays while its row does, so an undo or a redo finds it at any time.
        var studio = !reader.IsDBNull(3) && reader.GetString(3) == StudioKind;
        if (active || recent || studio)
        {
          keep.Add(reader.GetString(0));
          keep.Add(ThumbnailOf(reader.GetString(0)));
        }
      }

      // A result of Studio that waits for the user's word is not named by a row yet.
      foreach (var held in Studio.StudioJobStore.HeldFiles(connection))
      {
        keep.Add(held);
        keep.Add(ThumbnailOf(held));
      }
    }

    var removed = 0;
    foreach (var folder in Directory.EnumerateDirectories(root))
    {
      if (!Safe.IsMatch(System.IO.Path.GetFileName(folder)))
      {
        continue;
      }

      foreach (var path in Directory.EnumerateFiles(folder))
      {
        if (removed >= MostSweptFiles)
        {
          return removed;
        }

        var relative = PathKeys.ToRelative(System.IO.Path.GetRelativePath(root, path));
        try
        {
          // A staged write that is still there long after it began was left by a write that stopped.
          var match = EngineFile.Match(relative);
          if (match.Success && (match.Groups["staged"].Success || !keep.Contains(match.Groups["file"].Value)) && now - System.IO.File.GetLastWriteTimeUtc(path) > Unrecorded)
          {
            System.IO.File.Delete(path);
            removed++;
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
          // A file in use stays until the next sweep.
        }
      }

      try
      {
        // A folder a render has just made for its file is left for it (Write makes it again if it went all the same).
        if (now - Directory.GetLastWriteTimeUtc(folder) > Unrecorded && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
          Directory.Delete(folder);
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    return removed;
  }

  /// <summary>The full path of a file the library stores relative to the derivatives folder; null for a path that leaves it.</summary>
  public string? FullPath(string file)
  {
    if (string.IsNullOrEmpty(file) || file.Contains("..", StringComparison.Ordinal) || LibraryFiles.IsFullPath(file))
    {
      return null;
    }

    var path = PathKeys.ToAbsolute(Folder, file);
    return ThumbnailCacheRoot.Contains(Folder, path) ? path : null;
  }

  private static string ThumbnailOf(string file) => $"{file[..file.LastIndexOf('.')]}.thumb.jpg";

  private static byte[] VideoThumbnail(string videoPath, CancellationToken cancellationToken)
  {
    var ffmpegPath = VideoDerivativeRenderer.ResolveFfmpeg()
        ?? throw new DerivativeException("decode_failure", "ffmpeg is required to extract a video thumbnail.");
    var tempPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"minnex-video-thumb-{Guid.NewGuid():N}.jpg");
    try
    {
      VideoDerivativeRenderer.ExtractFrameToFile(ffmpegPath, videoPath, tempPath, cancellationToken);
      return Thumbnail(System.IO.File.ReadAllBytes(tempPath));
    }
    finally
    {
      try
      {
        if (System.IO.File.Exists(tempPath))
        {
          System.IO.File.Delete(tempPath);
        }
      }
      catch (IOException)
      {
      }
    }
  }

  private static byte[] Thumbnail(byte[] picture)
  {
    using var small = Image.ThumbnailBuffer(picture, ThumbnailEdge, size: Enums.Size.Down);
    return ThumbnailJpeg(small);
  }

  /// <summary>The preview of a picture read from its file, decoded at about the preview's size.</summary>
  private static byte[] ThumbnailFromFile(string path)
  {
    using var small = LibvipsRuntime.OpenShrunk(path, ThumbnailEdge, Enums.FailOn.Error);
    return ThumbnailJpeg(small);
  }

  private static byte[] ThumbnailJpeg(Image small)
  {
    using var eight = DerivativeEditor.EightBit(small);
    using var flat = eight.HasAlpha() ? eight.Flatten(background: new[] { 255d, 255d, 255d }) : eight.Copy();
    return flat.JpegsaveBuffer(q: 82, keep: Enums.ForeignKeep.None);
  }

  /// <summary>
  /// Writes a file of the derivatives folder whole or not at all. A photo's folder that a sweep took away at the same
  /// moment is made again. What went wrong is in the log; the app says only that the folder cannot be written.
  /// </summary>
  private void Write(string file, byte[] bytes)
  {
    var path = FullPath(file) ?? throw new DerivativeException("invalid_derivative_path", "The derivative has no place in the derivatives folder.");
    var staged = $"{path}.{Guid.NewGuid():N}.staged";
    try
    {
      for (var attempt = 1; ; attempt++)
      {
        try
        {
          Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
          System.IO.File.WriteAllBytes(staged, bytes);
          System.IO.File.Move(staged, path, overwrite: true);
          return;
        }
        catch (DirectoryNotFoundException) when (attempt < 3)
        {
        }
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine($"The derivative '{file}' could not be written to '{path}': {ex.Message}");
      throw new DerivativeException("unwritable_derivatives", UnwritableMessage);
    }
    finally
    {
      try
      {
        System.IO.File.Delete(staged);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }
  }

  private void Delete(string file)
  {
    foreach (var name in new[] { file, ThumbnailOf(file) })
    {
      try
      {
        if (FullPath(name) is { } path)
        {
          System.IO.File.Delete(path);
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }
  }

  private const string Select = $"""
      SELECT d.id, d.minnex_item_id, d.kind, d.recipe, d.source, d.generated, d.file_path, d.width, d.height, d.format, d.bytes, d.sha256, d.created_at
      FROM {Table} AS d
      """;

  private static List<DerivativeRow> Read(SqliteCommand command)
  {
    var rows = new List<DerivativeRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(new DerivativeRow(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          JsonNode.Parse(reader.GetString(3))!,
          reader.IsDBNull(4) ? null : JsonNode.Parse(reader.GetString(4)),
          !reader.IsDBNull(5) && reader.GetInt64(5) != 0,
          reader.GetString(6),
          reader.GetInt32(7),
          reader.GetInt32(8),
          reader.GetString(9),
          reader.GetInt64(10),
          reader.GetString(11),
          reader.GetString(12)));
    }

    return rows;
  }
}
