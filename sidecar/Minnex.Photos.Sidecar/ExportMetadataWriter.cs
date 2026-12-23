using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Writes the merged metadata of its minnex item into each file an export copies when in-file metadata embedding is
/// enabled, before the file gets its name. By default (<see cref="ExportWriteOptions.EmbedMetadataInFiles"/> false),
/// copies stay byte-identical to the library. When enabled, a RAW file, a file of a format exiftool cannot write, a
/// file whose content family differs from its extension, and a file outside the catalog stay as copied. A file exiftool
/// refuses fails its work item with exiftool's text, and its staged file is removed. Every file, of any format, gets an
/// XMP sidecar with the same values (<see cref="WriteSidecar"/>).
/// </summary>
internal sealed class ExportMetadataWriter : IExportFileWriter
{
  private const int MaxCachedExports = 64;

  private readonly string databasePath;
  private readonly ExiftoolWriteAdapter tool;
  private readonly MediaFormatCatalog catalog;
  private readonly Func<IPlaceInferenceSources?> sources;
  private readonly ImageReadingVocabularies? vocabularies;
  private readonly object cacheGate = new();
  private readonly Dictionary<string, IReadOnlySet<string>> petsByExport = new(StringComparer.Ordinal);
  private readonly Queue<string> cachedExportOrder = new();

  public ExportMetadataWriter(
      string databasePath,
      ExiftoolWriteAdapter tool,
      MediaFormatCatalog catalog,
      Func<IPlaceInferenceSources?> sources,
      ImageReadingVocabularies? vocabularies = null)
  {
    this.databasePath = databasePath;
    this.tool = tool;
    this.catalog = catalog;
    this.sources = sources;
    this.vocabularies = vocabularies;
  }

  public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
  {
    if (!options.EmbedMetadataInFiles)
    {
      return null;
    }

    // The format is that of the name the file gets, never of the staged name.
    var classification = catalog.Classify(file.FileName);
    if (classification is null || classification.Entry.Family == "images_raw")
    {
      return null;
    }

    var extensions = tool.WritableExtensions(out var error);
    if (extensions is null)
    {
      return Refused(stagedPath, error ?? "exiftool is not available.");
    }

    if (!extensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant()))
    {
      return null;
    }

    // exiftool writes a file as the format it reads from its content. A file whose content it reads as a media format
    // of another family than its name (a compact HEIF image it takes for an MP4 video) would be written as that format
    // and broken, so it stays as copied. Any other file is written, and one exiftool cannot write is refused with its
    // error. When exiftool cannot be asked, the format of the content is not known and the file is never written.
    var content = tool.ContentExtension(stagedPath, cancellationToken, out var probeError);
    if (probeError is not null)
    {
      return Refused(stagedPath, probeError);
    }

    if (content is not null && catalog.Classify(content) is { } read && read.Entry.Family != classification.Entry.Family)
    {
      return null;
    }

    var video = classification.Entry.Kind == MediaFormatKind.Video;
    if (ReadItemAndPeople(file, video, options.AllRegions) is not { } loaded)
    {
      return null;
    }

    // The copy keeps the last-write time of the file of the library; the write must not change it.
    var modified = File.GetLastWriteTimeUtc(stagedPath);
    ExiftoolWriteResult result;
    try
    {
      result = tool.WriteTags(stagedPath, ExportMetadataTags.ForFile(loaded.Item, video, loaded.People, options.AiValues), cancellationToken);
    }
    catch (OperationCanceledException)
    {
      DeleteLeftovers(stagedPath);
      throw;
    }

    if (!result.Success)
    {
      return Refused(stagedPath, result.Error ?? "exiftool did not write the file.");
    }

    File.SetLastWriteTimeUtc(stagedPath, modified);
    return null;
  }

  /// <summary>
  /// Makes the XMP sidecar of a written file, whatever its format, with every value of its minnex item and its albums:
  /// in the temporary folder under a name ending in <c>.xmp</c>, as exiftool makes a new XMP file only under such a name,
  /// then moved to the staged path, also on another volume. A minnex item that is no longer active has no values to write:
  /// its sidecar is refused, so the photo fails and no file of it is written without its sidecar.
  /// </summary>
  public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
  {
    if (tool.WritableExtensions(out var error) is null)
    {
      return SidecarRefused(file, error ?? "exiftool is not available.");
    }

    var video = catalog.Classify(file.FileName)?.Entry.Kind == MediaFormatKind.Video;
    if (ReadItemAndPeople(file, video, options.AllRegions) is not { } loaded)
    {
      return SidecarRefused(file, "the photo is no longer in the library.");
    }

    var temporary = Path.Combine(Path.GetTempPath(), $"minnex-export-sidecar-{Guid.NewGuid():N}{ExportFileRow.SidecarExtension}");
    try
    {
      var result = tool.CreateSidecar(temporary, ExportMetadataTags.ForSidecar(loaded.Item, file.Albums, loaded.People, options.AiValues), cancellationToken);
      if (!result.Success)
      {
        return SidecarRefused(file, result.Error ?? "exiftool did not write the sidecar.");
      }

      File.Move(temporary, stagedPath);
      return null;
    }
    finally
    {
      if (File.Exists(temporary))
      {
        File.Delete(temporary);
      }
    }
  }

  /// <summary>The merged metadata and people/pets of the minnex item of a file; null when it is no longer active.</summary>
  private (ExportItemMetadata Item, ExportFilePeople People)? ReadItemAndPeople(ExportFileRow file, bool video, bool allRegions)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (ExportMetadataReader.Read(connection, [file.MinnexItemId], sources(), vocabularies).GetValueOrDefault(file.MinnexItemId) is not { } item)
    {
      return null;
    }

    var petsWithRegion = file.PetsWithRegion ?? PetsWithRegionFor(connection, file.ExportId);
    var people = ExportPeople.Read(connection, file.MinnexItemId, file.FileCopyId, video, allRegions, petsWithRegion);
    return (item, people);
  }

  private IReadOnlySet<string> PetsWithRegionFor(Microsoft.Data.Sqlite.SqliteConnection connection, string exportId)
  {
    if (string.IsNullOrEmpty(exportId))
    {
      return new HashSet<string>(StringComparer.Ordinal);
    }

    lock (cacheGate)
    {
      if (petsByExport.TryGetValue(exportId, out var cached))
      {
        return cached;
      }
    }

    var computed = ExportPeople.PetsWithRegion(connection, exportId, catalog);
    lock (cacheGate)
    {
      if (petsByExport.TryGetValue(exportId, out var existing))
      {
        return existing;
      }

      if (petsByExport.Count >= MaxCachedExports && cachedExportOrder.Count > 0)
      {
        petsByExport.Remove(cachedExportOrder.Dequeue());
      }

      petsByExport[exportId] = computed;
      cachedExportOrder.Enqueue(exportId);
      return computed;
    }
  }

  private static string SidecarRefused(ExportFileRow file, string error) => $"The sidecar of {file.FileName} could not be written: {error}";

  private static string Refused(string stagedPath, string message)
  {
    DeleteLeftovers(stagedPath);
    return message;
  }

  /// <summary>Removes the staged file and the temporary file exiftool writes beside it.</summary>
  private static void DeleteLeftovers(string stagedPath)
  {
    foreach (var path in new[] { stagedPath, stagedPath + "_exiftool_tmp" })
    {
      if (File.Exists(path))
      {
        File.Delete(path);
      }
    }
  }
}
