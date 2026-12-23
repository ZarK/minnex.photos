using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Where the engine keeps its secrets: the OS credential store of the user, never a file in the library folder, which
/// the user backs up and may synchronize. Each secret is named <c>minnex-photos/&lt;8 hex of the library folder&gt;/&lt;name&gt;</c>,
/// so a test library never reads or replaces the secrets of the user's library.
/// </summary>
public interface ICredentialStore
{
  /// <summary>What the store is, for messages: "Windows Credential Manager", "macOS keychain", ...</summary>
  string Name { get; }

  void Set(string name, string secret);

  string? Get(string name);

  void Delete(string name);
}

public sealed class CredentialStoreException(string message) : Exception(message);

public static class CredentialStores
{
  /// <summary>The account the secrets of Minnex Photos are kept under.</summary>
  public const string Account = "minnex-photos";

  /// <summary>The store of this OS.</summary>
  public static ICredentialStore ForThisMachine() =>
      OperatingSystem.IsWindows() ? new WindowsCredentialStore()
      : OperatingSystem.IsMacOS() ? new MacKeychainStore()
      : new SecretToolStore();

  /// <summary>The name of a secret of the library in <paramref name="libraryFolder"/>.</summary>
  public static string KeyName(string libraryFolder, string secret)
  {
    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryFolder));
    var key = OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8];
    return $"{Account}/{hash}/{secret}";
  }
}

/// <summary>Secrets in memory only, for tests.</summary>
public sealed class MemoryCredentialStore : ICredentialStore
{
  private readonly Dictionary<string, string> secrets = new(StringComparer.Ordinal);

  public string Name => "memory";

  public void Set(string name, string secret)
  {
    lock (secrets)
    {
      secrets[name] = secret;
    }
  }

  public string? Get(string name)
  {
    lock (secrets)
    {
      return secrets.GetValueOrDefault(name);
    }
  }

  public void Delete(string name)
  {
    lock (secrets)
    {
      secrets.Remove(name);
    }
  }
}

/// <summary>The Windows Credential Manager: generic credentials of the current user (CredWriteW, CredReadW, CredDeleteW).</summary>
public sealed class WindowsCredentialStore : ICredentialStore
{
  private const int CredTypeGeneric = 1;
  private const int CredPersistLocalMachine = 2;
  private const int ErrorNotFound = 1168;

  public string Name => "Windows Credential Manager";

  public void Set(string name, string secret)
  {
    var blob = Encoding.UTF8.GetBytes(secret);
    var pinned = GCHandle.Alloc(blob, GCHandleType.Pinned);
    try
    {
      var credential = new Credential
      {
        Type = CredTypeGeneric,
        TargetName = name,
        CredentialBlobSize = blob.Length,
        CredentialBlob = pinned.AddrOfPinnedObject(),
        // Local machine: the secret stays on this computer and does not roam with the profile.
        Persist = CredPersistLocalMachine,
        UserName = CredentialStores.Account,
      };
      if (!CredWrite(ref credential, 0))
      {
        throw new CredentialStoreException($"The Windows Credential Manager did not store the key (error {Marshal.GetLastWin32Error()}).");
      }
    }
    finally
    {
      CryptographicOperations.ZeroMemory(blob);
      pinned.Free();
    }
  }

  public string? Get(string name)
  {
    if (!CredRead(name, CredTypeGeneric, 0, out var pointer))
    {
      var error = Marshal.GetLastWin32Error();
      return error == ErrorNotFound ? null : throw new CredentialStoreException($"The Windows Credential Manager did not read the key (error {error}).");
    }

    try
    {
      var credential = Marshal.PtrToStructure<Credential>(pointer);
      if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
      {
        return string.Empty;
      }

      var bytes = new byte[credential.CredentialBlobSize];
      Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
      var secret = Encoding.UTF8.GetString(bytes);
      CryptographicOperations.ZeroMemory(bytes);
      return secret;
    }
    finally
    {
      CredFree(pointer);
    }
  }

  public void Delete(string name)
  {
    if (!CredDelete(name, CredTypeGeneric, 0) && Marshal.GetLastWin32Error() is var error && error != ErrorNotFound)
    {
      throw new CredentialStoreException($"The Windows Credential Manager did not remove the key (error {error}).");
    }
  }

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  private struct Credential
  {
    public int Flags;
    public int Type;
    public string TargetName;
    public string? Comment;
    public long LastWritten;
    public int CredentialBlobSize;
    public IntPtr CredentialBlob;
    public int Persist;
    public int AttributeCount;
    public IntPtr Attributes;
    public string? TargetAlias;
    public string? UserName;
  }

  [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern bool CredWrite(ref Credential credential, int flags);

  [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

  [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern bool CredDelete(string target, int type, int flags);

  [DllImport("advapi32.dll", EntryPoint = "CredFree")]
  private static extern void CredFree(IntPtr buffer);
}

/// <summary>
/// The macOS login keychain through <c>security</c>. The secret goes to <c>security -i</c> on its standard input, never
/// on a command line, so other processes cannot read it from the process list.
/// </summary>
public sealed class MacKeychainStore : ICredentialStore
{
  public string Name => "macOS keychain";

  public void Set(string name, string secret)
  {
    // A failed command prints to standard error; security -i itself still exits 0.
    var (code, _, error) = Exec("/usr/bin/security", ["-i"], $"add-generic-password -U -a {CredentialStores.Account} -s {Quote(name)} -w {Quote(secret)}\n");
    if (code != 0 || error.Trim().Length > 0)
    {
      throw new CredentialStoreException($"The macOS keychain did not store the key: {error.Trim()}");
    }
  }

  public string? Get(string name)
  {
    var (code, output, _) = Exec("/usr/bin/security", ["find-generic-password", "-a", CredentialStores.Account, "-s", name, "-w"], null);
    return code == 0 ? output.TrimEnd('\n') : code == 44 ? null : throw new CredentialStoreException($"The macOS keychain did not read the key (security exit {code}).");
  }

  public void Delete(string name)
  {
    var (code, _, _) = Exec("/usr/bin/security", ["delete-generic-password", "-a", CredentialStores.Account, "-s", name], null);
    if (code is not (0 or 44))
    {
      throw new CredentialStoreException($"The macOS keychain did not remove the key (security exit {code}).");
    }
  }

  private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

  internal static (int Code, string Output, string Error) Exec(string program, string[] args, string? input)
  {
    var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var arg in args)
    {
      start.ArgumentList.Add(arg);
    }

    using var process = Process.Start(start) ?? throw new CredentialStoreException($"{program} did not start.");
    if (input is not null)
    {
      process.StandardInput.Write(input);
    }

    process.StandardInput.Close();
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    process.WaitForExit();
    return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
  }
}

/// <summary>The Secret Service of the Linux desktop (GNOME Keyring, KWallet) through <c>secret-tool</c>; the secret goes on standard input.</summary>
public sealed class SecretToolStore : ICredentialStore
{
  public string Name => "Secret Service (secret-tool)";

  public void Set(string name, string secret)
  {
    var (code, _, _) = Exec(["store", "--label", name, "service", CredentialStores.Account, "key", name], secret);
    if (code != 0)
    {
      throw new CredentialStoreException($"secret-tool did not store the key (exit {code}). Install libsecret-tools and a Secret Service.");
    }
  }

  public string? Get(string name)
  {
    // secret-tool exits 1 with no output when nothing is stored; any other failure (a locked keyring, no D-Bus) is an
    // error, so the engine never makes a new key over one it could not read.
    var (code, output, error) = Exec(["lookup", "service", CredentialStores.Account, "key", name], null);
    return code == 0 ? output.TrimEnd('\n')
        : code == 1 && output.Length == 0 && error.Trim().Length == 0 ? null
        : throw new CredentialStoreException($"secret-tool did not read the key (exit {code}): {error.Trim()}");
  }

  public void Delete(string name) => Exec(["clear", "service", CredentialStores.Account, "key", name], null);

  private static (int Code, string Output, string Error) Exec(string[] args, string? input)
  {
    try
    {
      return MacKeychainStore.Exec("secret-tool", args, input);
    }
    catch (System.ComponentModel.Win32Exception)
    {
      throw new CredentialStoreException("secret-tool is not installed, so Minnex Photos cannot keep its access key. Install libsecret-tools.");
    }
  }
}
