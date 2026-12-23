// What one start of the engine offers to other programs on this computer (surfaces contract): the token of this
// launch, the app record that says where the engine listens, and the one-use codes that let a browser in.

using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Photos.Sidecar;

/// <summary>The token, the sign-in codes and the app record of this start of the engine.</summary>
internal sealed class EngineLaunch
{
  public const string AppName = "Minnex Photos";

  /// <summary>The address the engine listens on unless told otherwise: the OS gives the port.</summary>
  public const string DefaultUrl = "http://127.0.0.1:0";
  public const string TokenCookie = "minnex_photos_token";

  /// <summary>An engine that a client started stops by itself when nothing uses it.</summary>
  public const string StopWhenIdleOption = "--stop-when-idle";

  /// <summary>Environment variable that prevents the engine from writing or clearing <c>Apps/photos.json</c>.</summary>
  public const string DisableAppRecordVariable = "MINNEX_DISABLE_APP_RECORD";

  /// <summary>How long a code from POST /api/v1/auth/code opens /auth.</summary>
  public static readonly TimeSpan CodeLifetime = TimeSpan.FromSeconds(60);

  /// <summary>How long the link that an unpublished engine prints opens /auth.</summary>
  public static readonly TimeSpan StartLinkLifetime = TimeSpan.FromMinutes(10);

  /// <summary>How long an engine that a client started waits for work, as Minnex.Node does.</summary>
  public static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(10);

  private readonly ConcurrentDictionary<string, DateTimeOffset> codes = new(StringComparer.Ordinal);
  private readonly byte[] tokenBytes;
  private readonly byte[] cliTokenBytes;
  private readonly string? apps;
  private readonly bool publishes;
  private readonly bool printsLink;
  private long lastUse = DateTime.UtcNow.Ticks;
  private volatile bool pageOpened;

  private EngineLaunch(string token, string cliToken, string? tokenFile, string? apps, bool publishes = false, bool printsLink = false)
  {
    this.publishes = publishes;
    this.printsLink = printsLink;
    Token = token;
    CliToken = cliToken;
    TokenFile = tokenFile;
    this.apps = apps;
    tokenBytes = Encoding.UTF8.GetBytes(token);
    cliTokenBytes = Encoding.UTF8.GetBytes(cliToken);
  }

  /// <summary>The version of this copy of the engine.</summary>
  public static string Version { get; } =
      typeof(EngineLaunch).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.9.0";

  public string Token { get; }

  /// <summary>Local launch-scoped secret used only by the <c>minnex-photos</c> CLI and MCP process to authenticate surface overrides.</summary>
  public string CliToken { get; }

  /// <summary>The file with the token, or null when the request guard is off.</summary>
  public string? TokenFile { get; }

  /// <summary>The companion file beside <paramref name="tokenFile"/> holding the launch-scoped CLI token.</summary>
  public static string CliTokenFileOf(string tokenFile) => $"{tokenFile}.cli";

  /// <summary>The companion private file beside <paramref name="tokenFile"/> holding the loopback TLS endpoint and certificate pin.</summary>
  public static string TlsEndpointFileOf(string tokenFile) => $"{tokenFile}.tls";

  /// <summary>Returns the ready-to-run MCP server command and arguments for this installation.</summary>
  public static object PreferredMcpCommand()
  {
    var processPath = Environment.ProcessPath;
    var stem = string.IsNullOrWhiteSpace(processPath) ? string.Empty : Path.GetFileNameWithoutExtension(processPath);
    var command = string.Equals(stem, "minnex-photos", StringComparison.OrdinalIgnoreCase)
        ? processPath!
        : "minnex-photos";
    return new { command, args = new[] { McpServer.CommandName } };
  }

  /// <summary>The address on this computer, once the listener is ready.</summary>
  public Uri? Url { get; private set; }

  /// <summary>The ephemeral loopback HTTPS address for multiplexed HTTP/2 UI connections, when active.</summary>
  public Uri? TlsUrl { get; private set; }

  /// <summary>Lowercase hex SHA-256 fingerprint of the ephemeral loopback TLS certificate, when active.</summary>
  public string? CertSha256 { get; private set; }

  /// <summary>Makes the token of this launch and writes it first, as the contract asks: the record names the file.</summary>
  public static EngineLaunch Start(LibraryFolders library)
  {
    var token = Base64Url(RandomNumberGenerator.GetBytes(32));
    var cliToken = Base64Url(RandomNumberGenerator.GetBytes(32));
    var file = Path.Combine(library.Paths.State, library.Source == DataSource.Default ? "token" : $"token-{LibraryFolders.LibraryKey(library.Data)}");
    Directory.CreateDirectory(library.Paths.State);
    PrivateFile.Write(file, token);
    PrivateFile.Write(CliTokenFileOf(file), cliToken);
    // The app record names one engine. Isolated launches (explicit opt-out, --data, MINNEX_PHOTOS_HOME, or
    // MINNEX_HOME without a distinct MINNEX_APPS_DIR) must never clobber a running user's global Apps/photos.json.
    // They still write their own token file so a local desktop shell can sign in, and print a start link for browser use.
    if (!ShouldPublishAppRecord(library))
    {
      return new EngineLaunch(token, cliToken, file, apps: null, publishes: false, printsLink: true);
    }

    return new EngineLaunch(token, cliToken, file, library.Paths.Apps, publishes: true);
  }

  /// <summary>
  /// Whether this launch should publish and clean up <c>Apps/photos.json</c>. Returns false when
  /// <see cref="DisableAppRecordVariable"/> is enabled, or when an isolated library path (<c>--data</c>,
  /// <c>MINNEX_PHOTOS_HOME</c>, or <c>MINNEX_HOME</c>) is active without an explicit non-default <c>MINNEX_APPS_DIR</c>.
  /// </summary>
  internal static bool ShouldPublishAppRecord(LibraryFolders library)
  {
    ArgumentNullException.ThrowIfNull(library);
    var env = MinnexStorage.CurrentEnvironment();
    var home = MinnexStorage.CurrentHome();
    var defaultApps = DefaultAppsDirectory(env, home, MinnexStorage.CurrentPlatform);
    return ShouldPublishAppRecord(library.Source, library.Paths.Apps, env, defaultApps, MinnexStorage.CurrentPlatform);
  }

  internal static bool ShouldPublishAppRecord(
      DataSource source,
      string appsDirectory,
      IReadOnlyDictionary<string, string?> env,
      string defaultAppsDirectory,
      string platform)
  {
    ArgumentNullException.ThrowIfNull(env);

    var disabled = GetEnv(env, DisableAppRecordVariable)?.Trim();
    if (string.Equals(disabled, "1", StringComparison.Ordinal)
        || string.Equals(disabled, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(disabled, "yes", StringComparison.OrdinalIgnoreCase)
        || string.Equals(disabled, "on", StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    var hasExplicitAppsDir = !string.IsNullOrWhiteSpace(GetEnv(env, "MINNEX_APPS_DIR"));
    var targetsDefaultApps = SameFolder(appsDirectory, defaultAppsDirectory, platform);

    if (source is DataSource.Flag or DataSource.Variable or DataSource.MinnexHome)
    {
      return hasExplicitAppsDir && !targetsDefaultApps;
    }

    return true;
  }

  internal static string DefaultAppsDirectory(IReadOnlyDictionary<string, string?> env, string home, string platform)
  {
    var stripped = new Dictionary<string, string?>(platform == "win32" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    foreach (var (key, value) in env)
    {
      if (string.Equals(key, "MINNEX_APPS_DIR", StringComparison.OrdinalIgnoreCase)
          || string.Equals(key, "MINNEX_HOME", StringComparison.OrdinalIgnoreCase)
          || string.Equals(key, "MINNEX_LOCAL_ROOT", StringComparison.OrdinalIgnoreCase)
          || string.Equals(key, LibraryLocation.HomeVariable, StringComparison.OrdinalIgnoreCase))
      {
        continue;
      }

      stripped[key] = value;
    }

    return MinnexStorage.Paths(new MinnexPathsInput
    {
      App = LibraryLocation.AppId,
      Platform = platform,
      Env = stripped,
      Home = home,
    }).Apps;
  }

  private static string? GetEnv(IReadOnlyDictionary<string, string?> env, string name)
  {
    if (env.TryGetValue(name, out var direct))
    {
      return direct;
    }

    foreach (var (key, value) in env)
    {
      if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
      {
        return value;
      }
    }

    return null;
  }

  private static bool SameFolder(string left, string right, string platform)
  {
    static string Normalize(string path, string p)
    {
      if (string.IsNullOrWhiteSpace(path))
      {
        return string.Empty;
      }

      var resolved = p == MinnexStorage.CurrentPlatform ? Path.GetFullPath(path) : path;
      return resolved.TrimEnd('/', '\\');
    }

    return string.Equals(
        Normalize(left, platform),
        Normalize(right, platform),
        platform == "win32" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
  }

  /// <summary>A launch that writes nothing: a test engine must not take the place of the user's app.</summary>
  public static EngineLaunch Unpublished() => new(Base64Url(RandomNumberGenerator.GetBytes(32)), Base64Url(RandomNumberGenerator.GetBytes(32)), null, null);

  /// <summary>
  /// The client the capabilities reach the engine's own routes with. They pass the guard as the app does; its address
  /// is set when the listener is ready.
  /// </summary>
  public HttpClient RouteClient()
  {
    var handler = new SocketsHttpHandler
    {
      UseCookies = false,
      EnableMultipleHttp2Connections = true,
    };
    var client = new HttpClient(handler)
    {
      Timeout = TimeSpan.FromSeconds(60),
      DefaultRequestVersion = HttpVersion.Version20,
      DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };
    client.DefaultRequestHeaders.Add("Cookie", $"{TokenCookie}={Token}");
    return client;
  }

  /// <summary>Writes the app record when published and announces where the engine listens.</summary>
  public void Listening(Uri url, Uri? tlsUrl = null, string? certSha256 = null)
  {
    Url = url;
    var hasTls = tlsUrl is not null && !string.IsNullOrWhiteSpace(certSha256);
    TlsUrl = hasTls ? tlsUrl : null;
    CertSha256 = hasTls ? certSha256 : null;
    if (TokenFile is null)
    {
      return;
    }

    var address = url.GetLeftPart(UriPartial.Authority);
    var tlsAddress = hasTls ? tlsUrl!.GetLeftPart(UriPartial.Authority) : null;
    var certPin = hasTls ? certSha256 : null;
    var tlsFile = TlsEndpointFileOf(TokenFile);
    if (tlsAddress is not null && certPin is not null)
    {
      PrivateFile.Write(tlsFile, new JsonObject
      {
        ["pid"] = Environment.ProcessId,
        ["tlsUrl"] = tlsAddress,
        ["certSha256"] = certPin,
      }.ToJsonString() + "\n");
    }
    else
    {
      TryDeleteFile(tlsFile);
    }

    if (publishes)
    {
      Write(new JsonObject
      {
        ["pid"] = Environment.ProcessId,
        ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
        ["url"] = address,
        ["tokenFile"] = TokenFile,
      });
      Console.WriteLine($"Minnex Photos listens at {address}. minnex-photos open opens it in the browser.");
    }
    else if (printsLink)
    {
      Console.WriteLine($"Minnex Photos listens at {address}. Open it once with {address}/auth?code={NewCode(StartLinkLifetime)}");
    }

    // The desktop shell waits for this line. The token is never on it.
    Console.WriteLine(ReadyLine(address, TokenFile, tlsAddress, certPin));
  }

  /// <summary>The ready line of the engine in the app record, when that engine is the one of this library.</summary>
  public static string? ReadyLineOfRunningEngine(LibraryFolders library)
  {
    if (library.Source is DataSource.Flag or DataSource.Variable || !ShouldPublishAppRecord(library))
    {
      return null;
    }

    if (AppRecord.Read(LibraryLocation.AppId, library.Paths.Apps)?.Running is not { Url: { } url, TokenFile: { } file } running)
    {
      return null;
    }

    var (tlsUrl, certSha256) = ReadTlsEndpoint(file, running.Pid);
    return ReadyLine(url, file, tlsUrl, certSha256);
  }

  private static (string? TlsUrl, string? CertSha256) ReadTlsEndpoint(string tokenFile, int expectedPid)
  {
    var path = TlsEndpointFileOf(tokenFile);
    try
    {
      if (!File.Exists(path))
      {
        return (null, null);
      }

      if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject obj)
      {
        return (null, null);
      }

      if (obj["pid"] is not JsonValue pidVal || !pidVal.TryGetValue<int>(out var pid) || pid != expectedPid)
      {
        return (null, null);
      }

      var tlsUrl = obj["tlsUrl"] is JsonValue urlVal && urlVal.GetValueKind() == System.Text.Json.JsonValueKind.String
          ? urlVal.GetValue<string>()
          : null;
      var certSha256 = obj["certSha256"] is JsonValue shaVal && shaVal.GetValueKind() == System.Text.Json.JsonValueKind.String
          ? shaVal.GetValue<string>()
          : null;
      if (tlsUrl is null || certSha256 is null)
      {
        return (null, null);
      }

      if (!Uri.TryCreate(tlsUrl, UriKind.Absolute, out var parsedTls)
          || !string.Equals(parsedTls.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
          || !string.Equals(parsedTls.Host, "127.0.0.1", StringComparison.Ordinal)
          || parsedTls.Port is < 1 or > 65535
          || certSha256.Length != 64
          || !certSha256.All(ch => ch is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
      {
        return (null, null);
      }

      return (parsedTls.GetLeftPart(UriPartial.Authority), certSha256);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    {
      return (null, null);
    }
  }

  private static string ReadyLine(string url, string tokenFile, string? tlsUrl = null, string? certSha256 = null)
  {
    var ready = new JsonObject
    {
      ["app"] = LibraryLocation.AppId,
      ["url"] = url,
      ["tokenFile"] = tokenFile,
    };
    if (!string.IsNullOrWhiteSpace(tlsUrl) && !string.IsNullOrWhiteSpace(certSha256))
    {
      ready["tlsUrl"] = tlsUrl;
      ready["certSha256"] = certSha256;
    }

    return "MINNEX_READY " + ready.ToJsonString();
  }

  /// <summary>Says that the engine stopped, unless a later start wrote the record.</summary>
  public void Stopped()
  {
    if (!publishes)
    {
      if (TokenFile is not null && ReadTlsEndpoint(TokenFile, Environment.ProcessId).TlsUrl is not null)
      {
        TryDeleteFile(TlsEndpointFileOf(TokenFile));
      }

      return;
    }

    try
    {
      if (AppRecord.Read(LibraryLocation.AppId, apps)?.Running?.Pid == Environment.ProcessId)
      {
        Write(null);
        if (TokenFile is not null)
        {
          TryDeleteFile(TlsEndpointFileOf(TokenFile));
        }
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SurfaceException)
    {
      Console.Error.WriteLine($"The app record could not be updated: {ex.Message}");
    }
  }

  private static void TryDeleteFile(string path)
  {
    try
    {
      File.Delete(path);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }
  }

  public bool IsToken(string? candidate) =>
      candidate is not null && CryptographicOperations.FixedTimeEquals(tokenBytes, Encoding.UTF8.GetBytes(candidate));

  public bool IsCliToken(string? candidate) =>
      candidate is not null && CryptographicOperations.FixedTimeEquals(cliTokenBytes, Encoding.UTF8.GetBytes(candidate));

  /// <summary>Says that a request came in; a page of the app keeps the engine running from then on.</summary>
  public void Used(bool page)
  {
    Interlocked.Exchange(ref lastUse, DateTime.UtcNow.Ticks);
    pageOpened |= page;
  }

  /// <summary>Stops the engine when no page was opened, no work runs and no request came for <see cref="IdleLifetime"/>.</summary>
  public async Task StopWhenIdleAsync(Func<bool> working, Action stop, CancellationToken stopping)
  {
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
    while (await timer.WaitForNextTickAsync(stopping).ConfigureAwait(false))
    {
      if (working())
      {
        Used(page: false);
      }
      else if (!pageOpened && DateTime.UtcNow.Ticks - Interlocked.Read(ref lastUse) > IdleLifetime.Ticks)
      {
        stop();
        return;
      }
    }
  }

  /// <summary>A code for one use of /auth.</summary>
  public string NewCode(TimeSpan? lifetime = null)
  {
    var now = DateTimeOffset.UtcNow;
    foreach (var (old, until) in codes)
    {
      if (until < now)
      {
        codes.TryRemove(old, out _);
      }
    }

    var code = Base64Url(RandomNumberGenerator.GetBytes(32));
    codes[code] = now + (lifetime ?? CodeLifetime);
    return code;
  }

  /// <summary>Whether the code is good; it works one time.</summary>
  public bool TakeCode(string? code) =>
      code is not null && codes.TryRemove(code, out var until) && until >= DateTimeOffset.UtcNow;

  private void Write(JsonObject? running)
  {
    var executable = Environment.ProcessPath ?? "minnex-photos";
    var record = new JsonObject
    {
      ["format"] = AppRecord.FormatName,
      ["app"] = LibraryLocation.AppId,
      ["name"] = AppName,
      ["kind"] = "app",
      ["version"] = Version,
      ["executable"] = executable,
      ["mcp"] = new JsonObject { ["command"] = executable, ["args"] = new JsonArray("mcp") },
      ["running"] = running,
    };
    var path = AppRecord.PathOf(LibraryLocation.AppId, apps);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var temporary = $"{path}.{Environment.ProcessId}.tmp";
    PrivateFile.Write(temporary, record.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
    // On Windows a reader can hold the record for a moment, so the rename is tried again.
    for (var attempt = 0; ; attempt++)
    {
      try
      {
        File.Move(temporary, path, overwrite: true);
        return;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 8)
      {
        Thread.Sleep(50 << Math.Min(attempt, 4));
      }
    }
  }

  private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Files that only this account can read.</summary>
internal static class PrivateFile
{
  /// <summary>
  /// Writes a new file: on Windows with an access list of one entry, this account, and nothing inherited; elsewhere
  /// mode 0600. A file already there is removed first, so it never keeps its own access list.
  /// </summary>
  public static void Write(string path, string text)
  {
    var bytes = Encoding.UTF8.GetBytes(text);
    File.Delete(path);
    if (OperatingSystem.IsWindows())
    {
      using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
      var user = identity.User ?? throw new InvalidOperationException("The current account has no SID.");
      var security = new System.Security.AccessControl.FileSecurity();
      security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
      security.SetOwner(user);
      security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(user, System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
      using var file = new FileInfo(path).Create(FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
      file.Write(bytes);
    }
    else
    {
      using var file = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
      file.Write(bytes);
    }
  }
}
