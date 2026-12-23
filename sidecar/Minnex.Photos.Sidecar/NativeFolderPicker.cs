using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The operating system's own folder chooser, opened by the engine on its own computer (<c>POST /api/app/host/pick-folder</c>):
/// with the places the user knows there (Quick access, OneDrive, Proton Drive, the Finder's sidebar), which the app's own
/// folder browser cannot list. Only a request from the engine's own computer opens it: the person choosing sits there.
/// Windows uses the system file dialog; macOS the Finder's choose folder; Linux zenity or kdialog when one is installed.
/// </summary>
internal static class NativeFolderPicker
{
  private const string Title = "Choose a folder";
  private static readonly SemaphoreSlim OneAtATime = new(1, 1);

  /// <summary>The outcome of one opening: the chosen folder, or none when the person cancelled.</summary>
  public sealed record Choice(string? Path, bool Canceled);

  /// <summary>Whether this computer has a folder chooser the engine can open.</summary>
  public static bool Available { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || LinuxTool() is not null;

  public static IEndpointRouteBuilder MapNativeFolderPicker(this IEndpointRouteBuilder app)
  {
    app.MapPost("/api/app/host/pick-folder", async (HttpContext context) =>
    {
      if (!AppHosting.IsLoopback(context))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status403Forbidden, "picker_not_here", "The folder chooser opens only on the engine's own computer.");
      }

      if (!Available)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status501NotImplemented, "picker_not_available", "This computer has no folder chooser the engine can open.");
      }

      if (!await OneAtATime.WaitAsync(0))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status409Conflict, "picker_open", "The folder chooser is already open.");
      }

      try
      {
        var start = context.Request.Query["from"].ToString();
        var choice = await Pick(Directory.Exists(start) ? start : null);
        return Results.Json(new { path = choice.Path, canceled = choice.Canceled });
      }
      catch (Exception exception) when (exception is COMException or InvalidOperationException or System.ComponentModel.Win32Exception)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status500InternalServerError, "picker_failed", $"The folder chooser could not open: {exception.Message}");
      }
      finally
      {
        OneAtATime.Release();
      }
    });
    return app;
  }

  /// <summary>Opens the chooser and waits for the person's answer.</summary>
  public static Task<Choice> Pick(string? start)
  {
    if (OperatingSystem.IsWindows())
    {
      return WindowsDialog.Pick(start);
    }

    if (OperatingSystem.IsMacOS())
    {
      var script = start is null
          ? $"POSIX path of (choose folder with prompt \"{Title}\")"
          : $"POSIX path of (choose folder with prompt \"{Title}\" default location (POSIX file \"{start.Replace("\"", "\\\"")}\"))";
      return Run("osascript", "-e", script);
    }

    return LinuxTool() switch
    {
      "zenity" => Run("zenity", start is null
          ? new[] { "--file-selection", "--directory", $"--title={Title}" }
          : new[] { "--file-selection", "--directory", $"--title={Title}", $"--filename={start.TrimEnd('/')}/" }),
      "kdialog" => Run("kdialog", "--getexistingdirectory", start ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "--title", Title),
      _ => Task.FromResult(new Choice(null, true)),
    };
  }

  /// <summary>Runs a chooser program: what it prints is the folder; a non-zero exit is a cancel.</summary>
  private static async Task<Choice> Run(string program, params string[] arguments)
  {
    var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
    var output = await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync();
    var path = output.Trim();
    return process.ExitCode == 0 && path.Length > 0 ? new Choice(path.Length > 1 ? path.TrimEnd('/') : path, false) : new Choice(null, true);
  }

  private static string? LinuxTool()
  {
    if (!OperatingSystem.IsLinux() || (Environment.GetEnvironmentVariable("DISPLAY") is null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null))
    {
      return null;
    }

    var path = Environment.GetEnvironmentVariable("PATH")?.Split(':') ?? [];
    return new[] { "zenity", "kdialog" }.FirstOrDefault(tool => path.Any(folder => File.Exists(System.IO.Path.Combine(folder, tool))));
  }

  /// <summary>
  /// The Windows file dialog in folder mode, on a thread of its own. The engine is not the program in front, so the
  /// dialog is owned by a small topmost window in the middle of the screen: it opens above the browser, not behind it.
  /// </summary>
  [System.Runtime.Versioning.SupportedOSPlatform("windows")]
  private static class WindowsDialog
  {
    private const uint PickFolders = 0x20;
    private const uint ForceFileSystem = 0x40;
    private const uint PathMustExist = 0x800;
    private const int Canceled = unchecked((int)0x800704C7);
    private const uint FileSystemPath = 0x80058000;

    public static Task<Choice> Pick(string? start)
    {
      var answer = new TaskCompletionSource<Choice>(TaskCreationOptions.RunContinuationsAsynchronously);
      var thread = new Thread(() =>
      {
        try
        {
          answer.SetResult(Show(start));
        }
        catch (Exception exception)
        {
          answer.SetException(exception);
        }
      })
      { IsBackground = true, Name = "Folder chooser" };
      thread.SetApartmentState(ApartmentState.STA);
      thread.Start();
      return answer.Task;
    }

    private static Choice Show(string? start)
    {
      var owner = CreateWindowEx(0x8 | 0x80, "STATIC", Title, 0x80000000, GetSystemMetrics(0) / 2, GetSystemMetrics(1) / 3, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
      var dialog = (IFileOpenDialog)new FileOpenDialog();
      try
      {
        dialog.GetOptions(out var options);
        dialog.SetOptions(options | PickFolders | ForceFileSystem | PathMustExist);
        dialog.SetTitle(Title);
        dialog.SetOkButtonLabel("Choose this folder");
        if (start is not null && SHCreateItemFromParsingName(start, IntPtr.Zero, typeof(IShellItem).GUID, out var folder) == 0)
        {
          dialog.SetFolder(folder);
        }

        if (owner != IntPtr.Zero)
        {
          SetForegroundWindow(owner);
        }

        var shown = dialog.Show(owner);
        if (shown == Canceled)
        {
          return new Choice(null, true);
        }

        Marshal.ThrowExceptionForHR(shown);
        dialog.GetResult(out var item);
        item.GetDisplayName(FileSystemPath, out var name);
        try
        {
          return new Choice(Marshal.PtrToStringUni(name), false);
        }
        finally
        {
          Marshal.FreeCoTaskMem(name);
        }
      }
      finally
      {
        Marshal.ReleaseComObject(dialog);
        if (owner != IntPtr.Zero)
        {
          DestroyWindow(owner);
        }
      }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, [MarshalAs(UnmanagedType.LPStruct)] Guid iid, out IShellItem item);

    [ComImport]
    [Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialog
    {
    }

    [ComImport]
    [Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
      [PreserveSig]
      int Show(IntPtr owner);

      void SetFileTypes(uint count, IntPtr types);

      void SetFileTypeIndex(uint index);

      void GetFileTypeIndex(out uint index);

      void Advise(IntPtr events, out uint cookie);

      void Unadvise(uint cookie);

      void SetOptions(uint options);

      void GetOptions(out uint options);

      void SetDefaultFolder(IShellItem folder);

      void SetFolder(IShellItem folder);

      void GetFolder(out IShellItem folder);

      void GetCurrentSelection(out IShellItem item);

      void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);

      void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);

      void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);

      void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);

      void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);

      void GetResult(out IShellItem item);

      void AddPlace(IShellItem item, int place);

      void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);

      void Close(int result);

      void SetClientGuid(ref Guid guid);

      void ClearClientData();

      void SetFilter(IntPtr filter);

      void GetResults(out IntPtr items);

      void GetSelectedItems(out IntPtr items);
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
      void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);

      void GetParent(out IShellItem parent);

      void GetDisplayName(uint kind, out IntPtr name);

      void GetAttributes(uint mask, out uint attributes);

      void Compare(IShellItem other, uint hint, out int order);
    }
  }
}
