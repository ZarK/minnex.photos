using System.Diagnostics;

namespace Minnex.Photos.Sidecar;

internal interface IPerceptualToolProcessRunner
{
  (bool Success, string? Error) Run(
          string executable,
          IReadOnlyList<string> arguments,
          CancellationToken cancellationToken);

  /// <summary>
  /// Runs the tool and writes its standard output to <paramref name="outputPath"/>. The tool reads
  /// <paramref name="standardInput"/>, as UTF-8 text, when it is given.
  /// </summary>
  bool CaptureBinary(
          string executable,
          IReadOnlyList<string> arguments,
          string outputPath,
          long maximumBytes,
          CancellationToken cancellationToken,
          string? standardInput = null);
}

/// <summary>
/// Runs one visual decode tool process. Callers hold the shared tool slot around each run.
/// </summary>
internal sealed class PerceptualToolProcessRunner : IPerceptualToolProcessRunner
{
  private const int MaximumDiagnosticCharacters = 64 * 1024;
  private const int TerminationWaitMs = 5_000;

  // A byte order mark would become part of the first line the tool reads.
  private static readonly System.Text.Encoding Utf8WithoutBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
  private readonly int timeoutMs;

  public PerceptualToolProcessRunner(int timeoutMs)
  {
    if (timeoutMs <= 0)
    {
      throw new ArgumentOutOfRangeException(nameof(timeoutMs));
    }

    this.timeoutMs = timeoutMs;
  }

  public (bool Success, string? Error) Run(
          string executable,
          IReadOnlyList<string> arguments,
          CancellationToken cancellationToken)
  {
    using var process = Start(executable, arguments, redirectOutput: false);
    using var priority = ToolProcessPriority.Current?.Track(process);
    var stderrTask = ReadLimitedTextAsync(process.StandardError, MaximumDiagnosticCharacters);
    try
    {
      if (!Wait(process, cancellationToken))
      {
        KillAndWait(process);
        _ = ReadAfterTermination(stderrTask);
        return (false, $"'{Path.GetFileName(executable)}' exceeded the {timeoutMs} ms decode timeout.");
      }

      var stderr = stderrTask.GetAwaiter().GetResult().Trim();
      return process.ExitCode == 0
              ? (true, null)
              : (false, stderr.Length == 0 ? $"'{Path.GetFileName(executable)}' exited with code {process.ExitCode}." : stderr);
    }
    catch (OperationCanceledException cancellation)
    {
      var terminationFailure = TryKillAndWait(process);
      if (terminationFailure is not null)
      {
        cancellation.Data["minnex.process_termination_failure"] = terminationFailure.Message;
      }

      _ = ReadAfterTermination(stderrTask);
      System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancellation).Throw();
      throw;
    }
  }

  public bool CaptureBinary(
          string executable,
          IReadOnlyList<string> arguments,
          string outputPath,
          long maximumBytes,
          CancellationToken cancellationToken,
          string? standardInput = null)
  {
    using var process = Start(executable, arguments, redirectOutput: true, redirectInput: standardInput is not null);
    using var priority = ToolProcessPriority.Current?.Track(process);
    var stderrTask = ReadLimitedTextAsync(process.StandardError, MaximumDiagnosticCharacters);
    try
    {
      if (standardInput is not null)
      {
        process.StandardInput.Write(standardInput);
        process.StandardInput.Close();
      }

      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      timeout.CancelAfter(timeoutMs);
      var written = CaptureOutputAsync(process.StandardOutput.BaseStream, outputPath, maximumBytes, timeout.Token)
              .GetAwaiter().GetResult();
      if (!Wait(process, timeout.Token))
      {
        KillAndWait(process);
        _ = ReadAfterTermination(stderrTask);
        return false;
      }

      _ = stderrTask.GetAwaiter().GetResult();
      return process.ExitCode == 0 && written > 0;
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
      KillAndWait(process);
      _ = ReadAfterTermination(stderrTask);
      return false;
    }
    catch (OperationCanceledException cancellation)
    {
      var terminationFailure = TryKillAndWait(process);
      if (terminationFailure is not null)
      {
        cancellation.Data["minnex.process_termination_failure"] = terminationFailure.Message;
      }

      _ = ReadAfterTermination(stderrTask);
      throw;
    }
    catch (Exception ex) when (ex is InvalidOperationException or IOException)
    {
      KillAndWait(process);
      _ = ReadAfterTermination(stderrTask);
      return false;
    }
    catch
    {
      KillAndWait(process);
      throw;
    }
  }

  private static async Task<long> CaptureOutputAsync(
          Stream source,
          string outputPath,
          long maximumBytes,
          CancellationToken cancellationToken)
  {
    await using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
    var buffer = new byte[64 * 1024];
    long written = 0;
    while (true)
    {
      var read = await source.ReadAsync(buffer, cancellationToken);
      if (read == 0)
      {
        return written;
      }

      written = checked(written + read);
      if (written > maximumBytes)
      {
        throw new InvalidOperationException($"Embedded preview exceeds the configured {maximumBytes} byte limit.");
      }

      await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
    }
  }

  private static async Task<string> ReadLimitedTextAsync(StreamReader reader, int maximumCharacters)
  {
    var captured = new char[maximumCharacters];
    var buffer = new char[4_096];
    var capturedCount = 0;
    while (true)
    {
      var read = await reader.ReadAsync(buffer);
      if (read == 0)
      {
        return new string(captured, 0, capturedCount);
      }

      var copyLength = Math.Min(read, maximumCharacters - capturedCount);
      if (copyLength > 0)
      {
        Array.Copy(buffer, 0, captured, capturedCount, copyLength);
        capturedCount += copyLength;
      }
    }
  }

  private static Process Start(string executable, IReadOnlyList<string> arguments, bool redirectOutput, bool redirectInput = false)
  {
    var startInfo = new ProcessStartInfo
    {
      FileName = executable,
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = redirectOutput,
      RedirectStandardError = true,
      RedirectStandardInput = redirectInput,
    };
    if (redirectInput)
    {
      startInfo.StandardInputEncoding = Utf8WithoutBom;
    }

    foreach (var argument in arguments)
    {
      startInfo.ArgumentList.Add(argument);
    }

    var process = new Process { StartInfo = startInfo };
    try
    {
      if (!process.Start())
      {
        throw new InvalidOperationException($"Could not start '{Path.GetFileName(executable)}'.");
      }

      return process;
    }
    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
    {
      process.Dispose();
      throw new InvalidOperationException($"Could not start visual decode tool '{Path.GetFileName(executable)}': {ex.Message}", ex);
    }
  }

  private bool Wait(Process process, CancellationToken cancellationToken)
  {
    var elapsed = Stopwatch.StartNew();
    while (!process.WaitForExit(100))
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (elapsed.ElapsedMilliseconds >= timeoutMs)
      {
        return false;
      }
    }

    return true;
  }

  private static void KillAndWait(Process process)
  {
    var failure = TryKillAndWait(process);
    if (failure is not null)
    {
      throw failure;
    }
  }

  private static InvalidOperationException? TryKillAndWait(Process process)
  {
    Exception? terminationFailure = null;
    try
    {
      if (!process.HasExited)
      {
        process.Kill(entireProcessTree: true);
      }
    }
    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
    {
      terminationFailure = ex;
    }

    try
    {
      if (process.WaitForExit(TerminationWaitMs))
      {
        return null;
      }
    }
    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
    {
      terminationFailure ??= ex;
    }

    return new InvalidOperationException(
            $"Could not confirm termination of visual decode process '{Path.GetFileName(process.StartInfo.FileName)}' within {TerminationWaitMs} ms.",
            terminationFailure);
  }

  private static string ReadAfterTermination(Task<string> stderrTask)
  {
    try
    {
      return stderrTask.Wait(TerminationWaitMs) ? stderrTask.GetAwaiter().GetResult() : string.Empty;
    }
    catch (AggregateException)
    {
      return string.Empty;
    }
  }
}

/// <summary>
/// The process priority of the decode tools that one render starts on its thread. A render in the
/// background runs its tools below normal priority, so that they do not slow the tools of the
/// render the user waits on. <see cref="RaiseToNormal"/> raises the running tool and every later one.
/// </summary>
internal sealed class ToolProcessPriority
{
  private static readonly AsyncLocal<ToolProcessPriority?> CurrentPriority = new();
  private readonly object sync = new();
  private bool background;
  private Process? running;

  public ToolProcessPriority(bool background)
  {
    this.background = background;
  }

  /// <summary>The priority of the tools the current thread starts; null keeps normal priority.</summary>
  public static ToolProcessPriority? Current
  {
    get => CurrentPriority.Value;
    set => CurrentPriority.Value = value;
  }

  /// <summary>Applies the priority to a started tool until the returned scope is disposed.</summary>
  public IDisposable Track(Process process)
  {
    lock (sync)
    {
      running = process;
      if (background)
      {
        TrySetPriority(process, ProcessPriorityClass.BelowNormal);
      }
    }

    return new Scope(this, process);
  }

  public void RaiseToNormal()
  {
    lock (sync)
    {
      if (!background)
      {
        return;
      }

      background = false;
      if (running is { } process)
      {
        TrySetPriority(process, ProcessPriorityClass.Normal);
      }
    }
  }

  private void Untrack(Process process)
  {
    lock (sync)
    {
      if (ReferenceEquals(running, process))
      {
        running = null;
      }
    }
  }

  /// <summary>A tool that already exited keeps no priority; the priority is only a preference.</summary>
  private static void TrySetPriority(Process process, ProcessPriorityClass priority)
  {
    try
    {
      process.PriorityClass = priority;
    }
    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
    {
    }
  }

  private sealed class Scope(ToolProcessPriority owner, Process process) : IDisposable
  {
    public void Dispose() => owner.Untrack(process);
  }
}
