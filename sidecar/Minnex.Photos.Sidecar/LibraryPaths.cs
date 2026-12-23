using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The path key of a relative path: its NFC form, upper-cased with invariant rules when the source
/// folder ignores letter case. Relative paths are stored as observed, with '/' separators, and are
/// compared only by their keys.
/// </summary>
public static class PathKeys
{
  /// <summary>The key of one relative path, file name or folder path.</summary>
  public static string Key(string relativePath, bool ignoresCase)
  {
    ArgumentNullException.ThrowIfNull(relativePath);
    var normalized = relativePath.IsNormalized(NormalizationForm.FormC) ? relativePath : relativePath.Normalize(NormalizationForm.FormC);
    return ignoresCase ? normalized.ToUpperInvariant() : normalized;
  }

  /// <summary>The folder part and the file name of a relative path with '/' separators; the folder is '' at the root.</summary>
  public static (string Folder, string Name) Split(string relativePath)
  {
    ArgumentNullException.ThrowIfNull(relativePath);
    var slash = relativePath.LastIndexOf('/');
    return slash < 0 ? (string.Empty, relativePath) : (relativePath[..slash], relativePath[(slash + 1)..]);
  }

  /// <summary>The folder key and name key of a relative path.</summary>
  public static (string FolderKey, string NameKey) Keys(string relativePath, bool ignoresCase)
  {
    var (folder, name) = Split(relativePath);
    return (Key(folder, ignoresCase), Key(name, ignoresCase));
  }

  /// <summary>A relative path with '/' separators, from a path relative to a root on this host.</summary>
  public static string ToRelative(string hostRelativePath)
  {
    ArgumentNullException.ThrowIfNull(hostRelativePath);
    var relative = Path.DirectorySeparatorChar == '/' ? hostRelativePath : hostRelativePath.Replace(Path.DirectorySeparatorChar, '/');
    return relative == "." ? string.Empty : relative.Trim('/');
  }

  /// <summary>The absolute path on this host of a relative path under a root.</summary>
  public static string ToAbsolute(string rootPath, string relativePath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
    ArgumentNullException.ThrowIfNull(relativePath);
    return relativePath.Length == 0
        ? rootPath
        : Path.Combine(rootPath, Path.DirectorySeparatorChar == '/' ? relativePath : relativePath.Replace('/', Path.DirectorySeparatorChar));
  }

  /// <summary>True when <paramref name="folderKey"/> is <paramref name="rootKey"/> or a folder below it.</summary>
  public static bool IsAtOrBelow(string folderKey, string rootKey) =>
      rootKey.Length == 0
      || string.Equals(folderKey, rootKey, StringComparison.Ordinal)
      || (folderKey.Length > rootKey.Length && folderKey[rootKey.Length] == '/' && folderKey.StartsWith(rootKey, StringComparison.Ordinal));

  /// <summary>
  /// The path the name and folder parsers read for a file copy, the same on every host: the names
  /// of the folders above the source folder's root (farthest first), the root's own name, and the
  /// relative path, under the file system root.
  /// </summary>
  public static string EvidencePath(IReadOnlyList<string> parentFolderNames, string rootName, string relativePath)
  {
    ArgumentNullException.ThrowIfNull(parentFolderNames);
    ArgumentNullException.ThrowIfNull(relativePath);
    var parts = new List<string>(parentFolderNames.Count + 2);
    for (var index = parentFolderNames.Count - 1; index >= 0; index--)
    {
      parts.Add(parentFolderNames[index]);
    }

    if (!string.IsNullOrEmpty(rootName))
    {
      parts.Add(rootName);
    }

    parts.AddRange(relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries));
    var root = Path.DirectorySeparatorChar == '/' ? "/" : Path.GetPathRoot(Path.GetTempPath()) ?? "C:\\";
    return Path.Combine(root, Path.Combine(parts.ToArray()));
  }
}

/// <summary>
/// How this host compares whole paths: letter case is ignored on Windows, whose paths ignore it
/// everywhere, and kept elsewhere, where a volume may tell names apart by case. A check that a path
/// lies under a root is then never looser than the file system.
/// </summary>
public static class HostPaths
{
  public static StringComparison Comparison { get; } = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

  public static StringComparer Comparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

  /// <summary>
  /// Canonicalizes a full path for containment and dictionary-key comparisons. On macOS, SQLite's
  /// <c>sqlite3_db_filename</c> resolves <c>/var</c> and <c>/tmp</c> to <c>/private/var</c> and
  /// <c>/private/tmp</c>, whereas .NET temp paths keep the symlink prefix.
  /// </summary>
  public static string CanonicalFullPath(string path)
  {
    var full = Path.GetFullPath(path);
    if (OperatingSystem.IsMacOS())
    {
      if (full.StartsWith("/private/var/", StringComparison.Ordinal) || full == "/private/var"
          || full.StartsWith("/private/tmp/", StringComparison.Ordinal) || full == "/private/tmp")
      {
        return full["/private".Length..];
      }
    }

    return full;
  }
}

/// <summary>
/// This computer's host id: its machine identity hashed with a fixed application salt. Nothing is
/// stored, so a copied library never claims the host it came from.
/// </summary>
public static class LibraryHost
{
  private const string Salt = "minnex.photos/library-host/v1";
  private static readonly Lazy<string> Current = new(Compute);

  /// <summary>The host id of this computer, or of <c>MINNEX_HOST_ID</c> when a test sets it.</summary>
  public static string Id => Environment.GetEnvironmentVariable("MINNEX_HOST_ID") is { Length: > 0 } configured ? configured : Current.Value;

  private static string Compute()
  {
    var machineId = ReadMachineId() ?? Environment.MachineName;
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Salt + "\n" + machineId.Trim()));
    return "host_" + Convert.ToHexStringLower(hash.AsSpan(0, 16));
  }

  private static string? ReadMachineId()
  {
    try
    {
      if (OperatingSystem.IsWindows())
      {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return key?.GetValue("MachineGuid") as string;
      }

      if (OperatingSystem.IsLinux())
      {
        foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
          if (File.Exists(path))
          {
            return File.ReadAllText(path);
          }
        }
      }

      if (OperatingSystem.IsMacOS())
      {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/sbin/ioreg", "-rd1 -c IOPlatformExpertDevice")
        {
          RedirectStandardOutput = true,
          UseShellExecute = false,
        });
        var output = process?.StandardOutput.ReadToEnd() ?? string.Empty;
        process?.WaitForExit(5_000);
        var marker = output.IndexOf("IOPlatformUUID", StringComparison.Ordinal);
        if (marker >= 0)
        {
          var start = output.IndexOf('"', output.IndexOf('=', marker) + 1) + 1;
          var end = output.IndexOf('"', start);
          return end > start ? output[start..end] : null;
        }
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception)
    {
    }

    return null;
  }
}

/// <summary>File times as the identity records store them: UTC, in 100-nanosecond ticks.</summary>
public static class FileTimes
{
  private static readonly long TwoSeconds = TimeSpan.FromSeconds(2).Ticks;
  private static readonly long OneHour = TimeSpan.FromHours(1).Ticks;

  public static long ToTicks(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).Ticks;

  public static DateTimeOffset FromTicks(long ticks) => new(ticks, TimeSpan.Zero);

  public static string Format(long ticks) =>
      FromTicks(ticks).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  /// <summary>
  /// Whether two modification times are equal. On FAT32 and exFAT, which store local time with a
  /// two-second step, a difference of 2 seconds is equal, and so is one of exactly one hour (within
  /// 2 seconds), the shift of a daylight-saving change.
  /// </summary>
  public static bool Equal(long left, long right, string fileSystem)
  {
    if (left == right)
    {
      return true;
    }

    if (fileSystem is not ("fat32" or "exfat"))
    {
      return false;
    }

    var difference = Math.Abs(left - right);
    return difference <= TwoSeconds || Math.Abs(difference - OneHour) <= TwoSeconds;
  }
}
