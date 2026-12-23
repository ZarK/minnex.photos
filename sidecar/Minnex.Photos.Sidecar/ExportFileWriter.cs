namespace Minnex.Photos.Sidecar;

/// <summary>Per-export options for writing media files and their sidecars.</summary>
internal readonly record struct ExportWriteOptions
{
  private readonly bool omitAiValues;

  public ExportWriteOptions(bool EmbedMetadataInFiles = false, bool AiValues = true, bool AllRegions = false)
  {
    this.EmbedMetadataInFiles = EmbedMetadataInFiles;
    omitAiValues = !AiValues;
    this.AllRegions = AllRegions;
  }

  /// <summary>
  /// Whether merged metadata is written into writable non-RAW exported files. False by default: copies stay
  /// byte-identical to the library and metadata is written to sidecars only.
  /// </summary>
  public bool EmbedMetadataInFiles { get; init; }

  /// <summary>Whether AI keywords are written into exported files and their sidecars. True by default.</summary>
  public bool AiValues
  {
    get => !omitAiValues;
    init => omitAiValues = !value;
  }

  /// <summary>Whether unnamed face and pet regions are written alongside named regions. False by default.</summary>
  public bool AllRegions { get; init; }
}

/// <summary>What an export does to a written file before it gets its name, and the sidecar it writes beside it.</summary>
internal interface IExportFileWriter
{
  /// <summary>Runs on the staged copy before it gets its name. Returns null, or the message that fails the work item.</summary>
  string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken);

  /// <summary>
  /// Makes the sidecar of a written file as a new file at stagedPath. Returns null, or the message that fails the work item.
  /// A writer that writes no sidecar makes no file and returns null.
  /// </summary>
  string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken);
}

/// <summary>An export that writes each file as it is: the copy of the file of the library, byte for byte, and no sidecar.</summary>
internal sealed class NoExportFileWriter : IExportFileWriter
{
  public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => null;

  public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => null;
}
