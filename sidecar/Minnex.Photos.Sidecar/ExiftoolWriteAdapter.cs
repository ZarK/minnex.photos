using System.Text;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The tags one write sets and removes. <paramref name="RecodeIptc"/>: the IPTC values the file holds are read and
/// written again first, so they keep their text when the IPTC character set changes.
/// </summary>
internal sealed record ExportTagSet(JsonObject Set, IReadOnlyList<string> Remove, bool RecodeIptc);

/// <summary>How a write of tags ended: <paramref name="Error"/> is the tool's own text when it did not write.</summary>
public sealed record ExiftoolWriteResult(bool Success, string? Error);

/// <summary>
/// Writes tags into files with exiftool, in a stay-open process of its own: the tags of one file are a JSON list handed
/// to exiftool as a file, removals are arguments, and the file is written in place. Every call is serialised.
/// </summary>
public sealed class ExiftoolWriteAdapter : IDisposable
{
  private const string ReadyMarker = "{ready}";
  private const string StatusLine = "{status ${status}}";

  private readonly IExternalProcessLauncher launcher;
  private readonly MetadataToolLocator locator;
  private readonly MetadataExtractionToolOptions options;
  private readonly object processGate = new();
  private MetadataToolAvailability? cachedAvailability;
  private IReadOnlySet<string>? writable;
  private IExternalToolProcess? process;
  private bool disposed;

  public ExiftoolWriteAdapter(IExternalProcessLauncher launcher, MetadataToolLocator locator, MetadataExtractionToolOptions options)
  {
    this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    this.locator = locator ?? throw new ArgumentNullException(nameof(locator));
    this.options = MetadataExtractionToolOptions.Normalize(options ?? throw new ArgumentNullException(nameof(options)));
  }

  /// <summary>
  /// The extensions exiftool can write, lower case with the leading dot, as <c>-listwf</c> lists them; null with the error
  /// when exiftool cannot start or does not answer. A list read once is kept for the life of the adapter.
  /// </summary>
  public IReadOnlySet<string>? WritableExtensions(out string? error)
  {
    lock (processGate)
    {
      ObjectDisposedException.ThrowIf(disposed, this);
      error = null;
      if (writable is not null)
      {
        return writable;
      }

      var (output, failure) = Run(["-listwf"], CancellationToken.None);
      if (failure is not null)
      {
        error = failure;
        return null;
      }

      writable = output!
          .Skip(1)
          .SelectMany(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
          .Select(word => "." + word.ToLowerInvariant())
          .ToHashSet(StringComparer.Ordinal);
      return writable;
    }
  }

  /// <summary>
  /// The extension of the format exiftool reads from the content of the file, lower case with the leading dot: the
  /// format it writes the file as, whatever its name. Null when exiftool reads no format from it. Null with the
  /// <paramref name="error"/> when exiftool could not be asked: it cannot start, does not answer in time or stops.
  /// </summary>
  internal string? ContentExtension(string path, CancellationToken cancellationToken, out string? error)
  {
    lock (processGate)
    {
      ObjectDisposedException.ThrowIf(disposed, this);
      var (output, failure) = Run(["-s3", "-FileTypeExtension", path], cancellationToken);
      if (failure is not null)
      {
        error = failure;
        return null;
      }

      error = null;
      DrainStandardError(waitWhenEmpty: false);
      var extension = output!.Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);
      return extension is null ? null : "." + extension.ToLowerInvariant();
    }
  }

  /// <summary>Writes <paramref name="tags"/> into the file at <paramref name="targetPath"/>, in place.</summary>
  internal ExiftoolWriteResult WriteTags(string targetPath, ExportTagSet tags, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(tags);
    return Write(tags.Set, tagsFile => Arguments(targetPath, tagsFile, tags), cancellationToken);
  }

  /// <summary>
  /// Makes a new XMP file at <paramref name="newXmpPath"/> that holds <paramref name="tags"/> alone. The path must end in
  /// <c>.xmp</c> and name no file or folder; otherwise nothing is sent.
  /// </summary>
  internal ExiftoolWriteResult CreateSidecar(string newXmpPath, JsonObject tags, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(tags);
    if (!newXmpPath.EndsWith(ExportFileRow.SidecarExtension, StringComparison.OrdinalIgnoreCase) || File.Exists(newXmpPath) || Directory.Exists(newXmpPath))
    {
      return new ExiftoolWriteResult(false, "The sidecar path must be a new .xmp file.");
    }

    return Write(tags, tagsFile => SidecarArguments(newXmpPath, tagsFile), cancellationToken);
  }

  /// <summary>
  /// Writes the tags to a tags file of their own as a list of one object with <c>SourceFile</c> <c>"*"</c>, sends the
  /// argument lines on the stay-open process, reads the result, and deletes the tags file.
  /// </summary>
  private ExiftoolWriteResult Write(JsonObject set, Func<string, IReadOnlyList<string>> arguments, CancellationToken cancellationToken)
  {
    var tagsFile = Path.Combine(Path.GetTempPath(), $"minnex-export-tags-{Guid.NewGuid():N}.json");
    try
    {
      var entry = new JsonObject { ["SourceFile"] = "*" };
      foreach (var (name, value) in set)
      {
        entry[name] = value?.DeepClone();
      }

      File.WriteAllText(tagsFile, new JsonArray(entry).ToJsonString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
      lock (processGate)
      {
        ObjectDisposedException.ThrowIf(disposed, this);
        var (output, failure) = Run(arguments(tagsFile), cancellationToken);
        if (failure is not null)
        {
          return new ExiftoolWriteResult(false, failure);
        }

        var stdErr = DrainStandardError(waitWhenEmpty: false);
        if (output!.Any(line => line.Trim() == "{status 0}"))
        {
          return new ExiftoolWriteResult(true, null);
        }

        return new ExiftoolWriteResult(false, ErrorOf(output!, stdErr ?? DrainStandardError(waitWhenEmpty: true)));
      }
    }
    finally
    {
      File.Delete(tagsFile);
    }
  }

  /// <summary>
  /// The argument lines of a new sidecar: the tags file, the status echo, the new file. The XMP toolkit tag that exiftool
  /// adds by itself is left out, so a sidecar of a record without any value is still made (exiftool makes no file with
  /// nothing to write) and a sidecar's bytes do not depend on the version of exiftool.
  /// </summary>
  internal static IReadOnlyList<string> SidecarArguments(string newXmpPath, string tagsFile) =>
      [$"-json={tagsFile}", "-struct", "-XMP-x:XMPToolkit=", "-echo3", StatusLine, newXmpPath];

  public void Dispose()
  {
    lock (processGate)
    {
      if (disposed)
      {
        return;
      }

      disposed = true;
      ShutdownProcessCleanly();
    }
  }

  /// <summary>The argument lines of one write: the IPTC values read again when asked, the tags file, the removals, the status echo.</summary>
  internal static IReadOnlyList<string> Arguments(string targetPath, string tagsFile, ExportTagSet tags)
  {
    var lines = new List<string>();
    if (tags.RecodeIptc)
    {
      lines.AddRange(["-tagsfromfile", "@", "-IPTC:All"]);
    }

    lines.Add($"-json={tagsFile}");
    lines.Add("-struct");
    lines.AddRange(tags.Remove.Select(tag => $"-{tag}="));
    lines.AddRange(["-overwrite_original", "-echo3", StatusLine, targetPath]);
    return lines;
  }

  /// <summary>
  /// The lines of standard error that start with <c>Error:</c>, joined with a space; without such a line the whole text;
  /// without any text the status exiftool ended with.
  /// </summary>
  private static string ErrorOf(IReadOnlyList<string> output, string? stdErr)
  {
    if (!string.IsNullOrWhiteSpace(stdErr))
    {
      var errors = stdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
          .Where(line => line.StartsWith("Error:", StringComparison.Ordinal))
          .ToArray();
      return errors.Length > 0 ? string.Join(' ', errors) : stdErr.Trim();
    }

    var status = output.Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("{status ", StringComparison.Ordinal) && line.EndsWith('}'));
    return $"exiftool ended with status {(status is null ? "unknown" : status[8..^1])}.";
  }

  /// <summary>Sends the argument lines and <c>-execute</c>, and reads the output up to <c>{ready}</c>; or why it could not.</summary>
  private (IReadOnlyList<string>? Output, string? Error) Run(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
  {
    if (!EnsureProcess(out var startError))
    {
      return (null, startError);
    }

    try
    {
      // A text of an earlier call is never told of this one.
      process!.DrainStandardError();
      foreach (var argument in arguments)
      {
        process.WriteInputLine(argument);
      }

      process.WriteInputLine("-execute");
      return ReadToReady(cancellationToken);
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
    {
      // The text of the system error can name paths on the engine computer, so it is never told.
      var stdErr = DrainStandardError(waitWhenEmpty: false);
      StopProcess();
      return (null, stdErr ?? "exiftool stay-open process failed.");
    }
  }

  private (IReadOnlyList<string>? Output, string? Error) ReadToReady(CancellationToken cancellationToken)
  {
    var output = new List<string>();
    var deadline = DateTimeOffset.UtcNow.AddMilliseconds(options.StayOpenBatchTimeoutMs);
    while (true)
    {
      if (cancellationToken.IsCancellationRequested)
      {
        StopProcess();
        cancellationToken.ThrowIfCancellationRequested();
      }

      if (DateTimeOffset.UtcNow >= deadline)
      {
        StopProcess();
        return (null, $"exiftool write timed out after {options.StayOpenBatchTimeoutMs} ms.");
      }

      var line = process!.ReadOutputLine(TimeSpan.FromMilliseconds(100), out var endOfOutput);
      if (line is not null)
      {
        if (line.TrimEnd() == ReadyMarker)
        {
          return (output, null);
        }

        output.Add(line);
        continue;
      }

      if (endOfOutput)
      {
        var stdErr = DrainStandardError(waitWhenEmpty: false);
        StopProcess();
        return (null, stdErr ?? "exiftool stay-open process exited unexpectedly.");
      }
    }
  }

  private bool EnsureProcess(out string startError)
  {
    startError = string.Empty;
    if (process is not null && !process.HasExited)
    {
      return true;
    }

    StopProcess();
    var availability = cachedAvailability ??= locator.Probe("exiftool", options.ExiftoolPath, "-ver");
    if (!availability.Available || availability.ResolvedPath is null)
    {
      startError = availability.Error ?? "exiftool is not available.";
      return false;
    }

    try
    {
      process = launcher.Launch(new ExternalToolProcessStartInfo(availability.ResolvedPath, ExiftoolStayOpenAdapter.LaunchArguments, RedirectStandardInput: true));
      return true;
    }
    catch (ExternalToolProcessStartException ex)
    {
      startError = ex.Message;
      return false;
    }
  }

  /// <summary>
  /// The standard error since the last drain, trimmed; null when there is none. Standard error is read apart from the
  /// output, so a failed write waits up to half a second for its text.
  /// </summary>
  private string? DrainStandardError(bool waitWhenEmpty)
  {
    try
    {
      for (var attempt = 0; ; attempt++)
      {
        var text = process?.DrainStandardError();
        if (!string.IsNullOrWhiteSpace(text))
        {
          return text.Trim();
        }

        if (!waitWhenEmpty || process is null || attempt >= 10)
        {
          return null;
        }

        Thread.Sleep(50);
      }
    }
    catch (ObjectDisposedException)
    {
      return null;
    }
  }

  private void ShutdownProcessCleanly()
  {
    if (process is null)
    {
      return;
    }

    try
    {
      process.WriteInputLine("-stay_open");
      process.WriteInputLine("False");
      process.WriteInputLine("-execute");
      if (!process.WaitForExit(TimeSpan.FromSeconds(3)))
      {
        process.Kill();
      }
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
    {
      process.Kill();
    }
    finally
    {
      StopProcess();
    }
  }

  private void StopProcess()
  {
    process?.Dispose();
    process = null;
  }
}
