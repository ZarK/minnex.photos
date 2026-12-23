using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One detected sidecar file in evidence: its file name, type (<c>xmp</c>, <c>takeout_json</c>,
/// <c>apple_plist</c>, <c>apple_aae</c>, <c>lifelog_meta</c>), form (<c>same_stem</c>,
/// <c>full_filename</c>, <c>supplemental</c>, <c>meta_folder</c>) and status (<c>read</c>,
/// <c>detected</c>, <c>warning</c>); when read, the reader and its output.
/// </summary>
public sealed record EvidenceSidecar(string Name, string Type, string Form, string Status, string? Reader, JsonElement? Output);

/// <summary>
/// One catalogue that holds a record of the file: the name of the catalogue folder (no local path), the kind,
/// status (read, warning), the record id and the record's values as the catalogue holds them.
/// </summary>
public sealed record EvidenceCatalogueRecord(string Name, string Kind, string Status, string? RecordId, JsonElement? Values);

/// <summary>A warning from the act of extracting that the stored tool outputs cannot show again.</summary>
public sealed record EvidenceNote(string Type, string Severity, string Message, string Source, string Category, string Adapter, string File);

/// <summary>
/// What the tools said about one discovered file: the complete tool outputs for the media file
/// (<c>exiftool</c>, then <c>ffprobe</c> for videos), every detected sidecar file with its reader
/// output, the file's created time and the notes of the extraction. It holds no local path.
/// </summary>
public sealed record MetadataEvidenceDocument(
        int Mapping,
        IReadOnlyDictionary<string, string> Tools,
        IReadOnlyList<KeyValuePair<string, JsonElement>> Media,
        IReadOnlyList<EvidenceSidecar> Sidecars,
        IReadOnlyList<EvidenceCatalogueRecord> Catalogues,
        string? FilesystemCreated,
        IReadOnlyList<EvidenceNote> Notes)
{
  public MetadataEvidenceDocument(
          int mapping,
          IReadOnlyDictionary<string, string> tools,
          IReadOnlyList<KeyValuePair<string, JsonElement>> media,
          IReadOnlyList<EvidenceSidecar> sidecars,
          string? filesystemCreated,
          IReadOnlyList<EvidenceNote> notes)
      : this(mapping, tools, media, sidecars, Array.Empty<EvidenceCatalogueRecord>(), filesystemCreated, notes)
  {
  }

  /// <summary>
  /// The layout of the stored document, including the exiftool arguments that decide its key names:
  /// version 1 read <c>-json -a -G1 -n</c>, which leaves out repeated tags; version 2 reads
  /// <c>-json -a -G1:4 -n</c>, which keeps them with copy numbers; version 3 adds <c>catalogues</c>.
  /// The mapping reads all versions from <see cref="OldestReadableSchemaVersion"/>.
  /// </summary>
  public const int SchemaVersion = 3;

  /// <summary>The oldest stored layout this build still reads.</summary>
  public const int OldestReadableSchemaVersion = 1;

  /// <summary>The output of one tool for the media file, if that tool ran.</summary>
  public JsonElement? MediaOutput(string tool)
  {
    foreach (var (name, output) in Media)
    {
      if (string.Equals(name, tool, StringComparison.Ordinal))
      {
        return output;
      }
    }

    return null;
  }
}

/// <summary>
/// Names one candidate inside evidence: the evidence version, the file (empty for the media file,
/// otherwise the sidecar file name), the source and the occurrence number among candidates with the
/// same file and source.
/// </summary>
public readonly record struct EvidenceAddress(int EvidenceVersion, string File, string Source, int Position)
{
  public string Format() => string.Create(CultureInfo.InvariantCulture, $"{EvidenceVersion}/{File}/{Source}#{Position}");
}

/// <summary>
/// Builds, writes and reads evidence documents. Building removes every local path: the exiftool
/// keys that name the file or its folder, ffprobe's <c>format.filename</c>, and the media file's
/// folder from note messages and note files. A key that a tool output repeats keeps its first
/// value, and a note records the repeat, so every reader sees the same value.
/// </summary>
public static class MetadataEvidenceBuilder
{
  public const string ExiftoolTool = "exiftool";
  public const string FfprobeTool = "ffprobe";

  private static readonly HashSet<string> ExiftoolPathKeys = new(StringComparer.Ordinal)
  {
        "SourceFile",
        "System:FileName",
        "System:Directory",
        "System:FileSize",
        "File:FileName",
        "File:Directory",
        "File:FileSize",
  };

  private static readonly JsonWriterOptions WriterOptions = new()
  {
    // Keeps non-ASCII text readable in stored documents; the output is valid JSON either way.
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  public static MetadataEvidenceDocument Build(
          string mediaFilePath,
          IReadOnlyDictionary<string, string> tools,
          JsonElement? exiftoolOutput,
          JsonElement? ffprobeOutput,
          IReadOnlyList<CapturedSidecar> sidecars,
          string? filesystemCreated,
          IReadOnlyList<EvidenceNote> notes) =>
      Build(mediaFilePath, tools, exiftoolOutput, ffprobeOutput, sidecars, Array.Empty<EvidenceCatalogueRecord>(), filesystemCreated, notes);

  public static MetadataEvidenceDocument Build(
          string mediaFilePath,
          IReadOnlyDictionary<string, string> tools,
          JsonElement? exiftoolOutput,
          JsonElement? ffprobeOutput,
          IReadOnlyList<CapturedSidecar> sidecars,
          IReadOnlyList<EvidenceCatalogueRecord> catalogues,
          string? filesystemCreated,
          IReadOnlyList<EvidenceNote> notes)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(mediaFilePath);
    ArgumentNullException.ThrowIfNull(tools);
    ArgumentNullException.ThrowIfNull(sidecars);
    ArgumentNullException.ThrowIfNull(catalogues);
    ArgumentNullException.ThrowIfNull(notes);

    var folder = Path.GetDirectoryName(mediaFilePath) ?? string.Empty;
    var mediaName = Path.GetFileName(mediaFilePath);
    var builtNotes = notes.Select(note => note with
    {
      Message = RemoveFolder(note.Message, folder),
      File = RemoveFolder(note.File, folder),
    }).ToList();

    var media = new List<KeyValuePair<string, JsonElement>>(2);
    if (exiftoolOutput is { } exiftool)
    {
      media.Add(KeyValuePair.Create(ExiftoolTool, Copy(exiftool, ExiftoolPathKeys, removeFormatFilename: false, ExiftoolTool, mediaName, builtNotes)));
    }

    if (ffprobeOutput is { } ffprobe)
    {
      media.Add(KeyValuePair.Create(FfprobeTool, Copy(ffprobe, null, removeFormatFilename: true, FfprobeTool, mediaName, builtNotes)));
    }

    var builtSidecars = new List<EvidenceSidecar>(sidecars.Count);
    foreach (var sidecar in sidecars)
    {
      var name = Path.GetFileName(sidecar.Candidate.SidecarPath);
      JsonElement? output = sidecar.Payload is { } payload
              ? Copy(
                      payload,
                      sidecar.Candidate.SidecarType == MetadataSidecarDetector.XmpSidecarType ? ExiftoolPathKeys : null,
                      removeFormatFilename: false,
                      sidecar.Reader ?? sidecar.Candidate.SidecarType,
                      name,
                      builtNotes)
              : null;
      builtSidecars.Add(new EvidenceSidecar(name, sidecar.Candidate.SidecarType, FormName(sidecar.Candidate.Form), sidecar.Status, sidecar.Reader, output));
    }

    var builtCatalogues = new List<EvidenceCatalogueRecord>(catalogues.Count);
    foreach (var catalogue in catalogues)
    {
      var name = Path.GetFileName(catalogue.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
      JsonElement? values = catalogue.Values is { } rawValues
          ? Copy(rawValues, null, removeFormatFilename: false, catalogue.Kind, name, builtNotes)
          : null;
      builtCatalogues.Add(new EvidenceCatalogueRecord(name, catalogue.Kind, catalogue.Status, catalogue.RecordId, values));
    }

    return new MetadataEvidenceDocument(MetadataEvidenceMapper.Version, tools, media, builtSidecars, builtCatalogues, filesystemCreated, builtNotes);
  }

  /// <summary>The stored name of a sidecar form.</summary>
  public static string FormName(SidecarForm form) => form switch
  {
    SidecarForm.SameStem => "same_stem",
    SidecarForm.FullFilename => "full_filename",
    SidecarForm.MetaFolder => "meta_folder",
    _ => "supplemental",
  };

  /// <summary>Writes the document as compact UTF-8 JSON; each tool output keeps its key order and number text.</summary>
  public static byte[] Serialize(MetadataEvidenceDocument document)
  {
    ArgumentNullException.ThrowIfNull(document);
    var buffer = new ArrayBufferWriter<byte>(4096);
    using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
    {
      writer.WriteStartObject();
      writer.WriteNumber("mapping", document.Mapping);
      writer.WriteStartObject("tools");
      foreach (var (tool, version) in document.Tools.OrderBy(entry => entry.Key, StringComparer.Ordinal))
      {
        writer.WriteString(tool, version);
      }

      writer.WriteEndObject();
      writer.WriteStartObject("media");
      foreach (var (tool, output) in document.Media)
      {
        writer.WritePropertyName(tool);
        output.WriteTo(writer);
      }

      writer.WriteEndObject();
      writer.WriteStartArray("sidecars");
      foreach (var sidecar in document.Sidecars)
      {
        writer.WriteStartObject();
        writer.WriteString("name", sidecar.Name);
        writer.WriteString("type", sidecar.Type);
        writer.WriteString("form", sidecar.Form);
        writer.WriteString("status", sidecar.Status);
        if (sidecar.Reader is not null)
        {
          writer.WriteString("reader", sidecar.Reader);
        }

        if (sidecar.Output is { } output)
        {
          writer.WritePropertyName("output");
          output.WriteTo(writer);
        }

        writer.WriteEndObject();
      }

      writer.WriteEndArray();
      writer.WriteStartArray("catalogues");
      foreach (var catalogue in document.Catalogues)
      {
        writer.WriteStartObject();
        writer.WriteString("name", catalogue.Name);
        writer.WriteString("kind", catalogue.Kind);
        writer.WriteString("status", catalogue.Status);
        if (catalogue.RecordId is not null)
        {
          writer.WriteString("record_id", catalogue.RecordId);
        }

        if (catalogue.Values is { } values)
        {
          writer.WritePropertyName("values");
          values.WriteTo(writer);
        }

        writer.WriteEndObject();
      }

      writer.WriteEndArray();
      writer.WriteStartObject("filesystem");
      if (document.FilesystemCreated is not null)
      {
        writer.WriteString("created", document.FilesystemCreated);
      }

      writer.WriteEndObject();
      writer.WriteStartArray("notes");
      foreach (var note in document.Notes)
      {
        writer.WriteStartObject();
        writer.WriteString("type", note.Type);
        writer.WriteString("severity", note.Severity);
        writer.WriteString("message", note.Message);
        writer.WriteString("source", note.Source);
        writer.WriteString("category", note.Category);
        writer.WriteString("adapter", note.Adapter);
        writer.WriteString("file", note.File);
        writer.WriteEndObject();
      }

      writer.WriteEndArray();
      writer.WriteEndObject();
    }

    return buffer.WrittenSpan.ToArray();
  }

  /// <summary>Reads a stored document.</summary>
  public static MetadataEvidenceDocument Parse(string text)
  {
    ArgumentNullException.ThrowIfNull(text);
    JsonElement root;
    using (var parsed = JsonDocument.Parse(text))
    {
      root = parsed.RootElement.Clone();
    }

    var tools = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var tool in root.GetProperty("tools").EnumerateObject())
    {
      tools[tool.Name] = tool.Value.GetString() ?? string.Empty;
    }

    var media = root.GetProperty("media").EnumerateObject()
            .Select(output => KeyValuePair.Create(output.Name, output.Value))
            .ToList();
    var sidecars = root.GetProperty("sidecars").EnumerateArray()
            .Select(sidecar => new EvidenceSidecar(
                    sidecar.GetProperty("name").GetString()!,
                    sidecar.GetProperty("type").GetString()!,
                    sidecar.GetProperty("form").GetString()!,
                    sidecar.GetProperty("status").GetString()!,
                    sidecar.TryGetProperty("reader", out var reader) ? reader.GetString() : null,
                    sidecar.TryGetProperty("output", out var output) ? output : null))
            .ToList();
    var catalogues = root.TryGetProperty("catalogues", out var cataloguesProp) && cataloguesProp.ValueKind == JsonValueKind.Array
            ? cataloguesProp.EnumerateArray()
                    .Select(catalogue => new EvidenceCatalogueRecord(
                            catalogue.GetProperty("name").GetString()!,
                            catalogue.GetProperty("kind").GetString()!,
                            catalogue.GetProperty("status").GetString()!,
                            catalogue.TryGetProperty("record_id", out var recordId) ? recordId.GetString() : null,
                            catalogue.TryGetProperty("values", out var values) ? values : null))
                    .ToList()
            : new List<EvidenceCatalogueRecord>();
    var created = root.GetProperty("filesystem").TryGetProperty("created", out var createdValue) ? createdValue.GetString() : null;
    var notes = root.GetProperty("notes").EnumerateArray()
            .Select(note => new EvidenceNote(
                    note.GetProperty("type").GetString()!,
                    note.GetProperty("severity").GetString()!,
                    note.GetProperty("message").GetString()!,
                    note.GetProperty("source").GetString()!,
                    note.GetProperty("category").GetString()!,
                    note.GetProperty("adapter").GetString()!,
                    note.GetProperty("file").GetString()!))
            .ToList();
    return new MetadataEvidenceDocument(root.GetProperty("mapping").GetInt32(), tools, media, sidecars, catalogues, created, notes);
  }

  /// <summary>
  /// Copies a tool output without the given top-level keys (and ffprobe's <c>format.filename</c>);
  /// a repeated key keeps its first value and adds a note.
  /// </summary>
  private static JsonElement Copy(
          JsonElement output,
          IReadOnlySet<string>? removedKeys,
          bool removeFormatFilename,
          string tool,
          string fileName,
          List<EvidenceNote> notes)
  {
    var buffer = new ArrayBufferWriter<byte>(4096);
    using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
    {
      WriteCopy(writer, output, removedKeys, removeFormatFilename, isTopLevel: true, tool, fileName, notes);
    }

    using var copy = JsonDocument.Parse(buffer.WrittenMemory);
    return copy.RootElement.Clone();
  }

  private static void WriteCopy(
          Utf8JsonWriter writer,
          JsonElement element,
          IReadOnlySet<string>? removedKeys,
          bool removeFormatFilename,
          bool isTopLevel,
          string tool,
          string fileName,
          List<EvidenceNote> notes)
  {
    switch (element.ValueKind)
    {
      case JsonValueKind.Object:
        writer.WriteStartObject();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
          if (isTopLevel && removedKeys?.Contains(ExiftoolKeys.WithoutCopy(property.Name, out _)) == true)
          {
            continue;
          }

          if (!seen.Add(property.Name))
          {
            notes.Add(new EvidenceNote(
                    "duplicate_output_key",
                    "warning",
                    $"{tool} output for '{fileName}' repeats the key '{property.Name}'; the first value is kept.",
                    property.Name,
                    "tool",
                    tool,
                    fileName));
            continue;
          }

          writer.WritePropertyName(property.Name);
          if (isTopLevel && removeFormatFilename && property.Name == "format")
          {
            WriteCopy(writer, property.Value, FormatFilenameKey, removeFormatFilename: false, isTopLevel: true, tool, fileName, notes);
          }
          else
          {
            WriteCopy(writer, property.Value, null, removeFormatFilename: false, isTopLevel: false, tool, fileName, notes);
          }
        }

        writer.WriteEndObject();
        break;
      case JsonValueKind.Array:
        writer.WriteStartArray();
        foreach (var item in element.EnumerateArray())
        {
          WriteCopy(writer, item, null, removeFormatFilename: false, isTopLevel: false, tool, fileName, notes);
        }

        writer.WriteEndArray();
        break;
      default:
        element.WriteTo(writer);
        break;
    }
  }

  private static readonly HashSet<string> FormatFilenameKey = new(StringComparer.Ordinal) { "filename" };

  /// <summary>Removes the folder, with its trailing separator in either style, from a text.</summary>
  private static string RemoveFolder(string text, string folder)
  {
    if (folder.Length == 0 || string.IsNullOrEmpty(text))
    {
      return text;
    }

    var trimmed = folder.TrimEnd('\\', '/');
    if (trimmed.Length == 0)
    {
      return text;
    }

    foreach (var form in new[] { trimmed.Replace('/', '\\'), trimmed.Replace('\\', '/') })
    {
      text = text
              .Replace(form + "\\", string.Empty, StringComparison.OrdinalIgnoreCase)
              .Replace(form + "/", string.Empty, StringComparison.OrdinalIgnoreCase)
              .Replace(form, string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    return text;
  }
}
