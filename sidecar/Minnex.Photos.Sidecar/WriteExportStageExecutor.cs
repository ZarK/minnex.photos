using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The stage of an export job: each work item copies the planned files of one photo to the export's target folder.
/// A file is copied under a staged name and gets its name when every file of the photo is whole, so the folder never
/// holds half a file or half a pair. It never overwrites a file, never changes a name and never makes the target folder
/// itself: a folder that cannot be reached fails the work item, and a rerun of the failed items writes them later. A
/// file that already has its name and is byte for byte the file it writes is kept as it is: so a run after a stop
/// between the renames and the state write finishes the photo. Each file is written with the sidecar the writer makes
/// for it, <c>&lt;file name&gt;.xmp</c> beside it, by the same rules: staged, named after it, never over another file,
/// and removed with it when the photo cannot be written whole.
/// </summary>
internal sealed class WriteExportStageExecutor : ItemStageExecutor
{
  /// <summary>The block of one read and one write of a copy.</summary>
  private const int BlockBytes = 1024 * 1024;

  private readonly string databasePath;
  private readonly IExportFileWriter writer;
  private readonly LibraryIdentityQueries identity;
  private readonly DerivativeStore derivatives;

  public WriteExportStageExecutor(string databasePath, IExportFileWriter writer, DerivativeStore derivatives)
  {
    this.databasePath = databasePath;
    this.writer = writer;
    this.derivatives = derivatives;
    identity = new LibraryIdentityQueries(databasePath);
  }

  public override StageId StageId => ExportStageContracts.WriteExportStageId;

  protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
  {
    if (ExportOf(context.JobParams) is not { } export)
    {
      return Failed("The job names no export.");
    }

    var (exportId, targetFolder, writeOptions) = export;
    // A photo without rows writes nothing: the import could not read any file of it, and the report lists them.
    var rows = ReadRows(exportId, item.ItemIndex);
    var planned = rows.Where(row => !row.Written).Select(row => row.File).ToArray();
    if (planned.Length == 0)
    {
      return Written(0);
    }

    if (!Directory.Exists(targetFolder))
    {
      return Failed($"The export folder '{targetFolder}' cannot be reached.");
    }

    // The staged files of this photo, and the files of it that got their names in this call: removed again when the
    // photo cannot be written whole. A file kept from an earlier run is never in it.
    var made = new List<string>(planned.Length);
    try
    {
      var files = new List<PlannedFile>(planned.Length);
      foreach (var file in planned)
      {
        var (plannedFile, problem) = Prepare(file, targetFolder, cancellationToken);
        if (problem is not null)
        {
          return Undo(made, problem);
        }

        files.Add(plannedFile!);
      }

      // Each file of the photo with what still needs its name: the file, its sidecar, both or neither.
      var toName = new List<(PlannedFile File, bool Media, bool Sidecar)>(files.Count);
      foreach (var file in files)
      {
        made.Add(file.Staged);
        if (file.Row.DerivativeId is null && NarArchive.IsNarExtension(file.Source))
        {
          if (!NarArchive.TryExtractPrimaryStillToFile(file.Source, file.Staged, out var narError))
          {
            return Undo(made, $"Could not export .nar archive: {narError}");
          }
        }
        else
        {
          Copy(file.Source, file.Staged, context, cancellationToken);
        }

        if (writer.AfterCopy(file.Staged, file.Row, writeOptions, cancellationToken) is { } message)
        {
          return Undo(made, message);
        }

        made.Add(file.SidecarStaged);
        if (writer.WriteSidecar(file.SidecarStaged, file.Row, writeOptions, cancellationToken) is { } refused)
        {
          return Undo(made, refused);
        }

        var nameSidecar = File.Exists(file.SidecarStaged);
        if (!nameSidecar)
        {
          made.Remove(file.SidecarStaged);
        }
        else if (file.SidecarTaken)
        {
          // A sidecar already has the name: kept only when it is byte for byte the sidecar this export writes, as a file is.
          if (!SameBytes(file.SidecarStaged, file.SidecarTarget, cancellationToken))
          {
            return Undo(made, AlreadyThere(file.Row.SidecarName, file.Folder));
          }

          File.Delete(file.SidecarStaged);
          made.Remove(file.SidecarStaged);
          nameSidecar = false;
        }

        if (!file.NameTaken)
        {
          toName.Add((file, true, nameSidecar));
          continue;
        }

        // A file already has the name. When it is byte for byte the file this export writes, it is the file of an
        // earlier run of this photo whose state write did not commit: it is kept as it is and its row is marked
        // written. Any other file fails the photo and is never changed.
        if (!SameBytes(file.Staged, file.Target, cancellationToken))
        {
          return Undo(made, AlreadyThere(file.Row.FileName, file.Folder));
        }

        File.Delete(file.Staged);
        made.Remove(file.Staged);
        toName.Add((file, false, nameSidecar));
      }

      cancellationToken.ThrowIfCancellationRequested();
      foreach (var (file, media, sidecar) in toName)
      {
        if (media && Name(file.Staged, file.Target, file.Row.FileName, file.Folder, made) is { } taken)
        {
          return Undo(made, taken);
        }

        if (sidecar && Name(file.SidecarStaged, file.SidecarTarget, file.Row.SidecarName, file.Folder, made) is { } sidecarTaken)
        {
          return Undo(made, sidecarTaken);
        }
      }
    }
    catch (OperationCanceledException)
    {
      Remove(made);
      throw;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return Undo(made, DiskProblem(ex));
    }

    return Written(planned.Length, command =>
    {
      command.CommandText = """
          UPDATE export_files SET state = 'written', written_at = $now
          WHERE export_id = $export AND item_index = $index AND state = 'planned';
          """;
      command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
      command.Parameters.AddWithValue("$export", exportId);
      command.Parameters.AddWithValue("$index", item.ItemIndex);
      command.ExecuteNonQuery();
    });
  }

  /// <summary>The export id, target folder, and write options of an export job's parameters; null for a job that names no export.</summary>
  private static (string ExportId, string TargetFolder, ExportWriteOptions Options)? ExportOf(JsonElement jobParams)
  {
    if (jobParams.ValueKind == JsonValueKind.Object
        && jobParams.TryGetProperty("export", out var export) && export.ValueKind == JsonValueKind.Object
        && export.TryGetProperty("exportId", out var id) && id.ValueKind == JsonValueKind.String
        && export.TryGetProperty("targetFolder", out var folder) && folder.ValueKind == JsonValueKind.String)
    {
      var embed = export.TryGetProperty("embedMetadataInFiles", out var embedElement) && embedElement.ValueKind == JsonValueKind.True;
      var aiValues = !export.TryGetProperty("aiValues", out var aiElement) || aiElement.ValueKind != JsonValueKind.False;
      var allRegions = export.TryGetProperty("allRegions", out var regionsElement) && regionsElement.ValueKind == JsonValueKind.True;
      return (id.GetString()!, folder.GetString()!, new ExportWriteOptions(EmbedMetadataInFiles: embed, AiValues: aiValues, AllRegions: allRegions));
    }

    return null;
  }

  /// <summary>The source of a planned file and its place in the target folder, or why it cannot be written.</summary>
  private (PlannedFile? File, string? Problem) Prepare(ExportFileRow row, string targetFolder, CancellationToken cancellationToken)
  {
    string sourcePath;
    if (row.DerivativeId is not null)
    {
      string? derivativePath;
      try
      {
        derivativePath = derivatives.ExportFileAsync(row.DerivativeId, cancellationToken).GetAwaiter().GetResult();
      }
      catch (DerivativeException ex)
      {
        return (null, ex.Message);
      }
      catch (Exception ex) when (ex is IntentValidationException or JsonException)
      {
        return (null, "The picture of this edited version cannot be made now.");
      }

      if (derivativePath is null || !File.Exists(derivativePath))
      {
        return (null, "The picture of this edited version cannot be made now.");
      }

      sourcePath = derivativePath;
    }
    else
    {
      var source = identity.FindFileCopyFile(row.FileCopyId!);
      if (source.Error == "source_folder_not_connected")
      {
        return (null, "The folder of this photo is not connected.");
      }

      if (source.Error is not null || source.FilePath is null || !File.Exists(source.FilePath))
      {
        return (null, "The original file is missing.");
      }

      sourcePath = source.FilePath;
    }

    if (PlaceOf(targetFolder, row.RelativeFolder, row.FileName, out var folder, out var target) is { } problem)
    {
      return (null, problem);
    }

    Directory.CreateDirectory(folder);
    if (Taken(target) is not { } nameTaken)
    {
      return (null, AlreadyThere(row.FileName, folder));
    }

    var sidecarTarget = Path.Combine(folder, row.SidecarName);
    if (Taken(sidecarTarget) is not { } sidecarTaken)
    {
      return (null, AlreadyThere(row.SidecarName, folder));
    }

    return (new PlannedFile(
        row,
        sourcePath,
        Path.Combine(folder, $"{row.FileName}.{Guid.NewGuid():N}.staged"),
        target,
        folder,
        nameTaken,
        Path.Combine(folder, $"{row.SidecarName}.{Guid.NewGuid():N}.staged"),
        sidecarTarget,
        sidecarTaken), null);
  }

  /// <summary>Whether a plain file has this name; null when a folder or a link has it, which the export never writes over.</summary>
  private static bool? Taken(string target)
  {
    var there = new FileInfo(target);
    return Directory.Exists(target) || (there.Exists && there.LinkTarget is not null) ? null : there.Exists;
  }

  /// <summary>
  /// Gives a staged file its name, never over a file or folder that has it, and keeps it among the files this call made;
  /// the "already there" message when the name is taken.
  /// </summary>
  private static string? Name(string staged, string target, string name, string folder, List<string> made)
  {
    try
    {
      File.Move(staged, target, overwrite: false);
    }
    catch (IOException) when (File.Exists(target) || Directory.Exists(target))
    {
      return AlreadyThere(name, folder);
    }

    made.Remove(staged);
    made.Add(target);
    return null;
  }

  /// <summary>
  /// The folder of a row in the target folder, or why the export writes nothing there: the folder is outside the
  /// target folder, or a folder on the way to it is a link. The export preview reads the target folder by this rule too.
  /// </summary>
  internal static string? FolderOf(string targetFolder, string relativeFolder, out string folder)
  {
    folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(targetFolder, relativeFolder)));
    var root = Path.TrimEndingDirectorySeparator(targetFolder);
    return Outside(root, folder, relativeFolder) ?? LinkProblem(root, folder);
  }

  /// <summary>
  /// The folder and the file of a row in the target folder, or why the export writes nothing there: the reasons of
  /// <see cref="FolderOf"/>, or a name that is no file name.
  /// </summary>
  internal static string? PlaceOf(string targetFolder, string relativeFolder, string fileName, out string folder, out string target)
  {
    folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(targetFolder, relativeFolder)));
    var root = Path.TrimEndingDirectorySeparator(targetFolder);
    target = Path.GetFullPath(Path.Combine(folder, fileName));
    if (Outside(root, folder, relativeFolder) is { } outside)
    {
      return outside;
    }

    if (fileName.Length == 0 || !string.Equals(Path.GetDirectoryName(target), folder, HostPaths.Comparison))
    {
      return $"The name '{fileName}' is not a file name.";
    }

    return LinkProblem(root, folder);
  }

  private static string? Outside(string root, string folder, string relativeFolder) =>
      string.Equals(folder, root, HostPaths.Comparison) || folder.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, HostPaths.Comparison)
          ? null
          : $"The folder '{relativeFolder}' is not inside the export folder.";

  private static string? LinkProblem(string root, string folder) =>
      LinkBetween(root, folder) is { } link ? $"The folder '{Path.GetRelativePath(root, link)}' in the export folder is a link." : null;

  /// <summary>Whether two files hold the same bytes, read in blocks with a stop on cancellation between them.</summary>
  internal static bool SameBytes(string first, string second, CancellationToken cancellationToken)
  {
    using var a = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);
    using var b = new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);
    if (a.Length != b.Length)
    {
      return false;
    }

    var left = ArrayPool<byte>.Shared.Rent(BlockBytes);
    var right = ArrayPool<byte>.Shared.Rent(BlockBytes);
    try
    {
      int read;
      while ((read = a.ReadAtLeast(left.AsSpan(0, BlockBytes), BlockBytes, throwOnEndOfStream: false)) > 0)
      {
        if (b.ReadAtLeast(right.AsSpan(0, read), read, throwOnEndOfStream: false) != read
            || !left.AsSpan(0, read).SequenceEqual(right.AsSpan(0, read)))
        {
          return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
      }

      return b.ReadByte() == -1;
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(left);
      ArrayPool<byte>.Shared.Return(right);
    }
  }

  /// <summary>
  /// The message of a copy, a comparison or a rename that failed on the disk: a sentence of the export, not the text of
  /// the system, which can be in the system's language and name paths of the engine's computer.
  /// </summary>
  private static string DiskProblem(Exception ex) => ex switch
  {
    UnauthorizedAccessException => "The files of this photo could not be copied: access to a file or folder is denied.",
    IOException io when DiskFull(io) => "The disk of the export folder is full.",
    _ => "The files of this photo could not be copied to the export folder.",
  };

  /// <summary>ERROR_DISK_FULL and ERROR_HANDLE_DISK_FULL on Windows; ENOSPC elsewhere.</summary>
  private static bool DiskFull(IOException ex) => OperatingSystem.IsWindows()
      ? ex.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)
      : ex.HResult == 28;

  /// <summary>
  /// The first folder below the export folder, on the way to <paramref name="folder"/>, that is a symbolic link or a
  /// junction; null when there is none. The export writes through no link, so a file never lands outside its folder.
  /// </summary>
  private static string? LinkBetween(string root, string folder)
  {
    string? link = null;
    for (var current = folder; current is not null && current.Length > root.Length; current = Path.GetDirectoryName(current))
    {
      if (new DirectoryInfo(current).LinkTarget is not null)
      {
        link = current;
      }
    }

    return link;
  }

  /// <summary>Copies a file in blocks, stopping between blocks on cancellation, and keeps its last-write time.</summary>
  private static void Copy(string source, string staged, StageLaneContext context, CancellationToken cancellationToken)
  {
    var started = Stopwatch.GetTimestamp();
    long bytes = 0;
    var buffer = ArrayPool<byte>.Shared.Rent(BlockBytes);
    try
    {
      using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);
      using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
      int read;
      while ((read = input.Read(buffer, 0, BlockBytes)) > 0)
      {
        output.Write(buffer, 0, read);
        bytes += read;
        cancellationToken.ThrowIfCancellationRequested();
      }
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }

    File.SetLastWriteTimeUtc(staged, File.GetLastWriteTimeUtc(source));
    context.ReportIoSample(bytes, Stopwatch.GetElapsedTime(started));
  }

  private List<(ExportFileRow File, bool Written)> ReadRows(string exportId, int itemIndex)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT seq, minnex_item_id, role, file_copy_id, derivative_id, relative_folder, file_name, bytes, state, albums
        FROM export_files
        WHERE export_id = $export AND item_index = $index
        ORDER BY seq;
        """;
    command.Parameters.AddWithValue("$export", exportId);
    command.Parameters.AddWithValue("$index", itemIndex);
    var rows = new List<(ExportFileRow, bool)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add((
          new ExportFileRow(
              exportId,
              itemIndex,
              reader.GetInt32(0),
              reader.GetString(1),
              reader.GetString(2),
              reader.IsDBNull(3) ? null : reader.GetString(3),
              reader.GetString(5),
              reader.GetString(6),
              reader.GetInt64(7),
              DerivativeId: reader.IsDBNull(4) ? null : reader.GetString(4))
          {
            Albums = ExportAlbumName.Read(reader.IsDBNull(9) ? null : reader.GetString(9)),
          },
          reader.GetString(8) == "written"));
    }

    return rows;
  }

  private static string AlreadyThere(string name, string folder) => $"A file named {name} is already in {folder}.";

  private static ItemOutcome Undo(List<string> made, string message)
  {
    Remove(made);
    return Failed(message);
  }

  /// <summary>Removes the files this call made; one that cannot be removed now stays, and the failure keeps its own message.</summary>
  private static void Remove(List<string> made)
  {
    foreach (var path in made)
    {
      try
      {
        File.Delete(path);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    made.Clear();
  }

  private static ItemOutcome Failed(string message) => new(new StageExecutionResult(false, ErrorMessage: message));

  private static ItemOutcome Written(int files, Action<Microsoft.Data.Sqlite.SqliteCommand>? write = null) => new(
      new StageExecutionResult(true, new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [ExportStageContracts.ExportedFilesField.Value] = files.ToString(CultureInfo.InvariantCulture),
      }),
      write);

  /// <param name="NameTaken">A file had the name when the photo was prepared: it is kept only when it is byte for byte this file.</param>
  /// <param name="SidecarStaged">The staged name of the file's sidecar, <c>&lt;file name&gt;.xmp.&lt;guid&gt;.staged</c>.</param>
  /// <param name="SidecarTarget">The sidecar's place beside the file: <c>&lt;file name&gt;.xmp</c>.</param>
  /// <param name="SidecarTaken">A file had the sidecar's name when the photo was prepared: kept only when it is byte for byte this sidecar.</param>
  private sealed record PlannedFile(ExportFileRow Row, string Source, string Staged, string Target, string Folder, bool NameTaken, string SidecarStaged, string SidecarTarget, bool SidecarTaken);
}
