using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Minnex.Photos.Sidecar;

public sealed record ExternalToolProcessStartInfo(
        string ExecutablePath,
        IReadOnlyList<string> Arguments,
        string? WorkingDirectory = null,
        bool RedirectStandardInput = false);

public interface IExternalToolProcess : IDisposable
{
  bool HasExited { get; }

  int ExitCode { get; }

  void WriteInputLine(string line);

  string? ReadOutputLine(TimeSpan timeout, out bool endOfOutput);

  bool WaitForExit(TimeSpan timeout);

  void Kill();

  /// <summary>
  /// Returns the standard error accumulated since the previous drain and
  /// clears the buffer, so long-lived stay-open processes cannot attribute
  /// stale diagnostics from earlier batches to later files.
  /// </summary>
  string DrainStandardError();
}

public interface IExternalProcessLauncher
{
  IExternalToolProcess Launch(ExternalToolProcessStartInfo startInfo);
}

public sealed class ExternalToolProcessStartException : Exception
{
  public ExternalToolProcessStartException(string message, Exception? innerException = null)
          : base(message, innerException)
  {
  }
}

public sealed class DefaultExternalProcessLauncher : IExternalProcessLauncher
{
  // Tool stdin must be BOM-less UTF-8: a BOM prefixes the first argfile line,
  // which breaks exiftool stay-open option parsing.
  private static readonly Encoding Utf8WithoutBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

  public IExternalToolProcess Launch(ExternalToolProcessStartInfo startInfo)
  {
    ArgumentNullException.ThrowIfNull(startInfo);
    var processStartInfo = new ProcessStartInfo
    {
      FileName = startInfo.ExecutablePath,
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      RedirectStandardInput = startInfo.RedirectStandardInput,
      StandardOutputEncoding = Utf8WithoutBom,
      StandardErrorEncoding = Utf8WithoutBom,
    };
    if (startInfo.RedirectStandardInput)
    {
      processStartInfo.StandardInputEncoding = Utf8WithoutBom;
    }

    if (!string.IsNullOrWhiteSpace(startInfo.WorkingDirectory))
    {
      processStartInfo.WorkingDirectory = startInfo.WorkingDirectory;
    }

    foreach (var argument in startInfo.Arguments)
    {
      processStartInfo.ArgumentList.Add(argument);
    }

    var process = new Process { StartInfo = processStartInfo };
    try
    {
      if (!process.Start())
      {
        process.Dispose();
        throw new ExternalToolProcessStartException($"Failed to start external tool process '{startInfo.ExecutablePath}'.");
      }
    }
    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
    {
      process.Dispose();
      throw new ExternalToolProcessStartException($"Failed to start external tool process '{startInfo.ExecutablePath}': {ex.Message}", ex);
    }

    return new DefaultExternalToolProcess(process);
  }

  private sealed class DefaultExternalToolProcess : IExternalToolProcess
  {
    private readonly Process process;
    private readonly BlockingCollection<string?> outputLines = new();
    private readonly StringBuilder standardError = new();
    private readonly object errorGate = new();
    private int disposed;

    public DefaultExternalToolProcess(Process process)
    {
      this.process = process;
      process.OutputDataReceived += (_, args) => TryAddOutputLine(args.Data);
      process.ErrorDataReceived += (_, args) =>
      {
        if (args.Data is not null)
        {
          lock (errorGate)
          {
            standardError.AppendLine(args.Data);
          }
        }
      };
      process.BeginOutputReadLine();
      process.BeginErrorReadLine();
    }

    public bool HasExited
    {
      get
      {
        try
        {
          return process.HasExited;
        }
        catch (InvalidOperationException)
        {
          return true;
        }
      }
    }

    public int ExitCode => process.ExitCode;

    public void WriteInputLine(string line)
    {
      process.StandardInput.WriteLine(line);
      process.StandardInput.Flush();
    }

    public string? ReadOutputLine(TimeSpan timeout, out bool endOfOutput)
    {
      endOfOutput = false;
      if (outputLines.TryTake(out var line, timeout))
      {
        if (line is null)
        {
          endOfOutput = true;
          return null;
        }

        return line;
      }

      if (outputLines.IsAddingCompleted && outputLines.Count == 0)
      {
        endOfOutput = true;
      }

      return null;
    }

    public bool WaitForExit(TimeSpan timeout)
    {
      if (!process.WaitForExit((int)Math.Min(int.MaxValue, Math.Max(0, timeout.TotalMilliseconds))))
      {
        return false;
      }

      // The overload with a timeout does not wait for redirected output to drain.
      process.WaitForExit();
      return true;
    }

    public void Kill()
    {
      try
      {
        if (!process.HasExited)
        {
          process.Kill(entireProcessTree: true);
        }
      }
      catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
      {
        // The process exited between the check and the kill request.
      }
    }

    public string DrainStandardError()
    {
      lock (errorGate)
      {
        var drained = standardError.ToString();
        standardError.Clear();
        return drained;
      }
    }

    public void Dispose()
    {
      if (Interlocked.Exchange(ref disposed, 1) != 0)
      {
        return;
      }

      Kill();
      try
      {
        process.WaitForExit(2000);
      }
      catch (Exception ex) when (ex is InvalidOperationException or SystemException)
      {
      }

      outputLines.Dispose();
      process.Dispose();
    }

    private void TryAddOutputLine(string? line)
    {
      try
      {
        if (line is null)
        {
          outputLines.Add(null);
          outputLines.CompleteAdding();
          return;
        }

        outputLines.Add(line);
      }
      catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
      {
        // The consumer disposed the process while output was still draining.
      }
    }
  }
}
